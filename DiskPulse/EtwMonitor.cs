using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DiskPulse;

/// <summary>
/// Реальный файловый ввод-вывод процессов через ETW (приватная системная сессия).
/// Даёт точную разбивку «процесс → файл → байты» и «процесс → диск».
/// Требует прав администратора; без них Available остаётся false.
/// </summary>
public sealed class EtwMonitor : IDisposable
{
    private const string SessionName = "DiskPulse-Kernel";
    private const int MaxObjects = 200_000;

    // Реальный единичный файловый ввод-вывод не бывает больше сотен мегабайт.
    // Всё, что крупнее, — почти наверняка мусор от неверно разобранного события.
    private const uint MaxIoSize = 1024u * 1024 * 1024;

    // Через сколько миллисекунд сопоставление «объект → путь» перепроверяется
    // на существование файла. Ядро переиспользует и указатели FileObject,
    // и идентификаторы FileKey, поэтому старый путь может «прилипнуть»
    // к чужому файлу и собрать чужие байты.
    private const int MappingTtlMs = 30_000;

    private readonly object _lock = new();
    private readonly Dictionary<string, char> _volumeLetter = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, char> _objectLetter = new();
    private readonly Dictionary<long, string> _objectPath = new();
    private readonly Dictionary<long, long> _objectChecked = new();
    private readonly Dictionary<int, Dictionary<char, long[]>> _acc = new();
    private readonly Dictionary<(int Pid, string Path), long[]> _accFile = new();

    private readonly Native.EventRecordCallback _callback;
    private readonly IntPtr _loggerName;
    private IntPtr _properties;
    private ulong _consumer;
    private ulong _session;
    private Thread _processThread;
    private volatile bool _available;

    private static readonly string[] ExcludedPrefixes =
    {
        SettingsStore.DataDir,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                     "System32", "LogFiles", "WMI", "RtBackup"),
    };

    public EtwMonitor()
    {
        _callback = OnEvent;
        _loggerName = Marshal.StringToHGlobalUni(SessionName);
    }

    public bool Available => _available;
    public bool IsAdmin => Native.IsUserAnAdmin();

    // ------------------------------------------------------------------ старт
    public bool Start()
    {
        if (!Native.IsUserAnAdmin()) return false;
        try
        {
            BuildVolumeMap();

            int rc = StartSession(true);
            if (rc != 0 && rc != 183) rc = StartSession(false);
            if (rc == 183)
            {
                ControlStop();
                rc = StartSession(true);
                if (rc != 0 && rc != 183) rc = StartSession(false);
            }
            if (rc != 0) return false;

            var logfile = new Native.EVENT_TRACE_LOGFILEW
            {
                LoggerName = _loggerName,
                ProcessTraceMode = Native.ETW_REAL_TIME | Native.ETW_MODE_EVENT_RECORD,
                EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_callback),
            };
            _consumer = Native.OpenTraceW(ref logfile);
            if (_consumer == 0 || _consumer == ulong.MaxValue)
            {
                ControlStop();
                return false;
            }

            _available = true;
            _processThread = new Thread(ProcessLoop)
            {
                IsBackground = true,
                Name = "etw-consumer",
                Priority = ThreadPriority.BelowNormal,
            };
            _processThread.Start();

            AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private int StartSession(bool buffering)
    {
        int structSize = Marshal.SizeOf<Native.EVENT_TRACE_PROPERTIES>();
        int total = structSize + 2 * 128 * 2;
        if (_properties != IntPtr.Zero) Marshal.FreeHGlobal(_properties);
        _properties = Marshal.AllocHGlobal(total);
        for (int i = 0; i < total; i++) Marshal.WriteByte(_properties, i, 0);

        var properties = new Native.EVENT_TRACE_PROPERTIES
        {
            Wnode = new Native.WNODE_HEADER
            {
                BufferSize = (uint)total,
                ClientContext = 1,
                Flags = 0x00020000,
            },
            BufferSize = 64,
            MinimumBuffers = 64,
            MaximumBuffers = 512,
            MaximumFileSize = 100,
            LogFileMode = Native.ETW_REAL_TIME | Native.ETW_SYSTEM_LOGGER |
                          (buffering ? Native.ETW_BUFFERING_MODE : 0),
            FlushTimer = 1,
            EnableFlags = Native.ETW_FLAG_FILE_IO | Native.ETW_FLAG_FILE_IO_INIT |
                          Native.ETW_FLAG_DISK_FILE_IO,
            LoggerNameOffset = (uint)structSize,
            LogFileNameOffset = 0,
        };
        Marshal.StructureToPtr(properties, _properties, false);

        byte[] name = Encoding.Unicode.GetBytes(SessionName + "\0");
        Marshal.Copy(name, 0, _properties + structSize, name.Length);

        return Native.StartTraceW(out _session, SessionName, _properties);
    }

    private void ControlStop()
    {
        try
        {
            if (_properties != IntPtr.Zero)
                Native.ControlTraceW(0, SessionName, _properties, Native.ETW_CONTROL_STOP);
        }
        catch { }
    }

    private void ProcessLoop()
    {
        try
        {
            Native.ProcessTrace(new[] { _consumer }, 1, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
    }

    private void BuildVolumeMap()
    {
        var buffer = new StringBuilder(512);
        foreach (string drive in DiskInfo.ListDrives())
        {
            buffer.Clear();
            if (Native.QueryDosDeviceW(drive.Substring(0, 2), buffer, (uint)buffer.Capacity))
            {
                string target = buffer.ToString();
                int nul = target.IndexOf('\0');
                if (nul >= 0) target = target.Substring(0, nul);
                if (target.Length > 0)
                    _volumeLetter[target] = char.ToUpperInvariant(drive[0]);
            }
        }
    }

    // -------------------------------------------------------------- события
    private void OnEvent(IntPtr pointer)
    {
        try
        {
            var record = Marshal.PtrToStructure<Native.EVENT_RECORD>(pointer);
            Native.EVENT_HEADER header = record.EventHeader;
            Guid provider = header.ProviderId;
            byte[] providerBytes = provider.ToByteArray();
            if (providerBytes[0] != 0x39 || providerBytes[1] != 0xDC ||
                providerBytes[2] != 0xCB || providerBytes[3] != 0x90 ||
                providerBytes[4] != 0x3E || providerBytes[5] != 0x4A) return;

            byte opcode = header.Descriptor.Opcode;
            byte version = header.Descriptor.Version;
            int length = record.UserDataLength;
            IntPtr data = record.UserData;

            switch (opcode)
            {
                case 67:
                case 68:
                    OnReadWrite(header.ProcessId, opcode, version, data, length);
                    break;
                case 64:
                    OnCreate(version, data, length);
                    break;
                case 66:
                    OnClose(version, data, length);
                    break;
                case 0:
                case 32:
                case 36:
                    OnFileName(data, length);
                    break;
                case 35:
                    OnFileDelete(data, length);
                    break;
            }
        }
        catch
        {
            // Ошибка в обратном вызове не должна ронять поток трассировки.
        }
    }

    private void OnReadWrite(uint pid, byte opcode, byte version, IntPtr data, int length)
    {
        // Раскладка полей зависит от версии события: у V2 и V3 она сдвинута
        // на один указатель. Если читать V2 по смещениям V3, IoSize попадёт
        // в верхнюю половину FileKey и даст мусорные гигабайты.
        int objectOffset = version <= 2 ? HostOffset(16, 2) : HostOffset(12, 1);
        int keyOffset = version <= 2 ? HostOffset(20, 3) : HostOffset(16, 2);
        int sizeOffset = version <= 2 ? HostOffset(24, 4) : HostOffset(24, 3);
        if (length < sizeOffset + 4) return;
        if (pid == 0xFFFFFFFF || pid == 0) return;

        long fileObject = Marshal.ReadIntPtr(data, objectOffset).ToInt64();
        long fileKey = Marshal.ReadIntPtr(data, keyOffset).ToInt64();
        uint size = (uint)Marshal.ReadInt32(data, sizeOffset);
        if (size == 0 || size > MaxIoSize) return;

        char? letter;
        string path;
        lock (_lock)
        {
            path = ResolvePath(fileObject, fileKey);
            letter = LookupLetter(fileObject) ?? LookupLetter(fileKey);
        }
        if (path != null && IsExcluded(path)) return;

        // Имя файла берётся только из событий ETW (Create/FileName). Если его
        // ещё не было — байты некуда отнести. Чужие процессы не открываем.
        if (letter == null) return;

        lock (_lock)
        {
            AddAccumulated((int)pid, letter.Value, opcode == 67 ? size : 0,
                           opcode == 68 ? size : 0, path);
        }
    }

    private void OnCreate(byte version, IntPtr data, int length)
    {
        int objectOffset = version <= 2 ? HostOffset(8, 2) : HostOffset(4, 1);
        int nameOffset = version <= 2 ? HostOffset(24, 3) : HostOffset(24, 2);
        if (length <= nameOffset) return;
        if (length < objectOffset + IntPtr.Size) return;

        long fileObject = Marshal.ReadIntPtr(data, objectOffset).ToInt64();
        var (letter, path) = ParsePath(data + nameOffset, length - nameOffset);
        if (letter == null) return;
        if (path != null && IsExcluded(path)) return;

        lock (_lock)
        {
            if (_objectLetter.Count < MaxObjects)
            {
                _objectLetter[fileObject] = letter.Value;
                if (!string.IsNullOrEmpty(path))
                {
                    _objectPath[fileObject] = path;
                    _objectChecked[fileObject] = Environment.TickCount64;
                }
            }
        }
    }

    private void OnFileName(IntPtr data, int length)
    {
        int nameOffset = HostOffset(4, 1);
        if (length <= nameOffset) return;
        long fileKey = Marshal.ReadIntPtr(data, 0).ToInt64();
        var (letter, path) = ParsePath(data + nameOffset, length - nameOffset);
        if (letter == null) return;
        if (path != null && IsExcluded(path)) return;

        lock (_lock)
        {
            if (_objectLetter.Count < MaxObjects)
            {
                _objectLetter[fileKey] = letter.Value;
                if (!string.IsNullOrEmpty(path))
                {
                    _objectPath[fileKey] = path;
                    _objectChecked[fileKey] = Environment.TickCount64;
                }
            }
        }
    }

    /// <summary>
    /// Файл удалён: путь больше никому не принадлежит. Если оставить
    /// сопоставление, ядро переиспользует тот же идентификатор, и чужие
    /// байты (например, запись System в подкачку) уедут в удалённый файл.
    /// </summary>
    private void OnFileDelete(IntPtr data, int length)
    {
        int nameOffset = HostOffset(4, 1);
        if (length <= nameOffset) return;
        long fileKey = Marshal.ReadIntPtr(data, 0).ToInt64();

        lock (_lock)
        {
            Forget(fileKey);
        }
    }

    private void OnClose(byte version, IntPtr data, int length)
    {
        int objectOffset = version <= 2 ? HostOffset(8, 2) : HostOffset(4, 1);
        int keyOffset = version <= 2 ? HostOffset(12, 3) : HostOffset(8, 2);
        if (length < keyOffset + IntPtr.Size) return;

        long fileObject = Marshal.ReadIntPtr(data, objectOffset).ToInt64();
        long fileKey = Marshal.ReadIntPtr(data, keyOffset).ToInt64();

        lock (_lock)
        {
            Forget(fileObject);
            Forget(fileKey);
        }
    }

    /// <summary>
    /// Путь для файлового объекта с проверкой актуальности сопоставления.
    /// Ядро переиспользует и указатели FileObject, и идентификаторы FileKey,
    /// поэтому давно не подтверждённый путь перепроверяем по файловой системе:
    /// если файла больше нет — сопоставление забываем.
    /// </summary>
    private string ResolvePath(long fileObject, long fileKey)
    {
        long id;
        string path;
        if (_objectPath.TryGetValue(fileObject, out path)) id = fileObject;
        else if (_objectPath.TryGetValue(fileKey, out path)) id = fileKey;
        else return null;

        long now = Environment.TickCount64;
        if (_objectChecked.TryGetValue(id, out long checkedAt) &&
            now - checkedAt <= MappingTtlMs) return path;

        if (PathStillExists(path))
        {
            _objectChecked[id] = now;
            return path;
        }

        Forget(id);
        return null;
    }

    private void Forget(long id)
    {
        _objectLetter.Remove(id);
        _objectPath.Remove(id);
        _objectChecked.Remove(id);
    }

    private static bool PathStillExists(string path)
    {
        try { return File.Exists(path) || Directory.Exists(path); }
        catch { return false; }
    }

    private char? LookupLetter(long key) =>
        _objectLetter.TryGetValue(key, out char letter) ? letter : null;

    private string LookupPath(long key) =>
        _objectPath.TryGetValue(key, out string path) ? path : null;

    private void AddAccumulated(int pid, char letter, long read, long write, string path)
    {
        if (!_acc.TryGetValue(pid, out var disks))
        {
            disks = new Dictionary<char, long[]>();
            _acc[pid] = disks;
        }
        if (!disks.TryGetValue(letter, out var totals))
        {
            totals = new long[2];
            disks[letter] = totals;
        }
        totals[0] += read;
        totals[1] += write;

        if (string.IsNullOrEmpty(path) || _accFile.Count >= 200_000) return;
        var key = (pid, path);
        if (!_accFile.TryGetValue(key, out var fileTotals))
        {
            fileTotals = new long[2];
            _accFile[key] = fileTotals;
        }
        fileTotals[0] += read;
        fileTotals[1] += write;
    }

    /// <summary>
    /// Смещение поля в 32-битной раскладке с поправкой на размер указателя.
    /// На x64 каждый указатель добавляет 4 байта.
    /// </summary>
    private static int HostOffset(int offset32, int pointers) =>
        offset32 + (IntPtr.Size - 4) * pointers;

    private (char? Letter, string Path) ParsePath(IntPtr address, int maxBytes)
    {
        try
        {
            string text = Marshal.PtrToStringUni(address, Math.Max(0, maxBytes / 2)) ?? "";
            int nul = text.IndexOf('\0');
            if (nul >= 0) text = text.Substring(0, nul);
            if (text.Length == 0) return (null, null);

            int slash = text.IndexOf('\\', 8);
            string prefix = slash > 0 ? text.Substring(0, slash) : text;
            if (!_volumeLetter.TryGetValue(prefix, out char letter)) return (null, null);

            string rest = text.Length > prefix.Length ? text.Substring(prefix.Length) : "\\";
            if (!rest.StartsWith("\\", StringComparison.Ordinal)) rest = "\\" + rest;
            return (letter, letter + ":" + rest);
        }
        catch
        {
            return (null, null);
        }
    }

    public static bool IsExcluded(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (string prefix in ExcludedPrefixes)
        {
            if (string.IsNullOrEmpty(prefix)) continue;
            if (path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        string name = System.IO.Path.GetFileName(path);
        return name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- съём
    public Dictionary<int, Dictionary<char, long[]>> Take()
    {
        lock (_lock)
        {
            var copy = new Dictionary<int, Dictionary<char, long[]>>(_acc.Count);
            foreach (var kv in _acc)
            {
                var disks = new Dictionary<char, long[]>(kv.Value.Count);
                foreach (var disk in kv.Value)
                    disks[disk.Key] = new[] { disk.Value[0], disk.Value[1] };
                copy[kv.Key] = disks;
            }
            _acc.Clear();

            if (_objectLetter.Count > MaxObjects)
            {
                _objectLetter.Clear();
                _objectPath.Clear();
                _objectChecked.Clear();
            }
            return copy;
        }
    }

    public Dictionary<(int Pid, string Path), long[]> TakeFiles()
    {
        lock (_lock)
        {
            var copy = new Dictionary<(int Pid, string Path), long[]>(_accFile.Count);
            foreach (var kv in _accFile)
                copy[kv.Key] = new[] { kv.Value[0], kv.Value[1] };
            _accFile.Clear();
            return copy;
        }
    }


    // ------------------------------------------------------------------ стоп
    public void Stop()
    {
        if (!_available && _consumer == 0) return;
        _available = false;
        ControlStop();
        try
        {
            if (_consumer != 0)
            {
                Native.CloseTrace(_consumer);
                _consumer = 0;
            }
        }
        catch { }
        try { _processThread?.Join(1500); } catch { }
        _processThread = null;
    }

    public void Dispose()
    {
        Stop();
        if (_properties != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_properties);
            _properties = IntPtr.Zero;
        }
        if (_loggerName != IntPtr.Zero) Marshal.FreeHGlobal(_loggerName);
    }
}
