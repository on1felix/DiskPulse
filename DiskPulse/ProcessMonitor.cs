using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DiskPulse;

internal sealed class WriteEntry
{
    public long Written;
    public long Read;
    public string Exe = "";
    public string Folder = "";
    public double WriteSpeed;
    public double ReadSpeed;
    public DateTime LastSeen;
}

internal sealed class GroupRow
{
    public int Pid;
    public string Name = "";
    public string Exe = "";
    public double WriteSpeed;
    public double ReadSpeed;
    public int Count = 1;
}

/// <summary>
/// Фоновый монитор: опрашивает счётчики ввода-вывода процессов, забирает
/// данные ETW, накапливает статистику сессии и журнал «программа → файл».
/// </summary>
public sealed class ProcessMonitor : IDisposable
{
    private readonly Settings _settings;
    private readonly object _lock = new();
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly Dictionary<int, (long Created, ulong Write, ulong Read)> _prevIo = new();
    private readonly Dictionary<string, SessionStat> _sessionStats =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Name, string Path), WriteEntry> _writeLog = new();
    private readonly Dictionary<(string Name, string Folder), FolderReadStat> _folderRead = new();
    private readonly Dictionary<int, (string Name, string Exe)> _pidCache = new();

    // Чисто читаемые файлы добавляем в журнал только крупными порциями:
    // мелочь (шрифты, конфиги) в таблице не нужна, а чтение по папкам
    // учитывается полностью отдельным словарём.
    private const long ReadOnlyFileThreshold = 1024 * 1024;
    private const int MaxWriteLogEntries = 50_000;
    private readonly PagefileCounters _pagefile = new();
    private readonly EtwMonitor _etw = new();

    private Thread _thread;
    private Dictionary<string, List<PlaceRow>> _places = new();
    private DateTime _placesStamp = DateTime.MinValue;
    private string _diskDrive = "";

    public ProcessMonitor(Settings settings)
    {
        _settings = settings;
        SessionStart = DateTime.Now;
    }

    public DateTime SessionStart { get; }
    public EtwMonitor Etw => _etw;
    public volatile bool Hidden;
    public volatile bool Paused;

    /// <summary>
    /// Строить ли список строк журнала. Если страница «Запись» скрыта,
    /// не тратим время на копирование и сортировку тысяч строк — данные
    /// всё равно копятся в журнале и будут прочитаны при открытии вкладки.
    /// </summary>
    public volatile bool NeedWriteRows;

    public event Action<DiskSummary> SummaryUpdated;
    public event Action<WriteSnapshot> WriteLogUpdated;

    public void Start()
    {
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "disk-monitor",
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.Start();
    }

    private double EffectiveInterval()
    {
        double interval = Math.Max(0.3, _settings.UpdateInterval);
        if (Hidden && _settings.EconomyMode)
            interval *= Math.Max(1, _settings.EconomyMultiplier);
        return interval;
    }

    private void Run()
    {
        foreach (string drive in DiskInfo.ListDrives()) DiskInfo.DriveToPhysical(drive);
        _etw.Start();

        DiskCounters previousDisk = DiskInfo.ReadCounters(_settings.WatchDrive);
        long previousTime = Stopwatch.GetTimestamp();
        long cycles = 0;

        while (!_stop.IsSet)
        {
            if (_stop.Wait(TimeSpan.FromMilliseconds(EffectiveInterval() * 1000))) break;

            long now = Stopwatch.GetTimestamp();
            double dt = Math.Max(0.001, (now - previousTime) / (double)Stopwatch.Frequency);
            previousTime = now;

            if (Paused)
            {
                try
                {
                    if (_etw.Available) { _etw.Take(); _etw.TakeFiles(); }
                    previousDisk = DiskInfo.ReadCounters(_settings.WatchDrive);
                    ResetIoBaseline();
                }
                catch { }
                continue;
            }

            cycles++;
            try
            {
                Tick(dt, cycles, ref previousDisk);
            }
            catch
            {
                // Один неудачный цикл не должен останавливать мониторинг.
            }
        }
    }

    private static IntPtr OpenForQuery(int pid)
    {
        // Только минимальное право, с которым работает Диспетчер задач.
        // Никаких PROCESS_QUERY_INFORMATION, VM_READ и прочего.
        return Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
    }

    private void ResetIoBaseline()
    {
        _prevIo.Clear();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                IntPtr handle = OpenForQuery(process.Id);
                if (handle == IntPtr.Zero) continue;
                try
                {
                    if (Native.GetProcessIoCounters(handle, out var io))
                    {
                        Native.GetProcessTimes(handle, out long created, out _, out _, out _);
                        _prevIo[process.Id] = (created, io.WriteTransferCount, io.ReadTransferCount);
                    }
                }
                finally { Native.CloseHandle(handle); }
            }
            catch { }
            finally { process.Dispose(); }
        }
    }

    private void Tick(double dt, long cycles, ref DiskCounters previousDisk)
    {
        var etwIo = _etw.Available ? _etw.Take() : null;
        var etwFiles = _etw.Available ? _etw.TakeFiles() : null;
        char? selected = etwIo != null ? DiskInfo.Letter(_settings.WatchDrive) : null;

        var grouped = new Dictionary<string, GroupRow>(StringComparer.OrdinalIgnoreCase);
        var newIo = new Dictionary<int, (long Created, ulong Write, ulong Read)>();
        var pidToName = new Dictionary<int, (string Name, string Exe)>();

        foreach (var process in Process.GetProcesses())
        {
            int pid;
            string processName;
            try
            {
                pid = process.Id;
                processName = process.ProcessName;
            }
            catch
            {
                process.Dispose();
                continue;
            }

            string exe = "";
            bool haveIo = false;
            Native.IO_COUNTERS io = default;
            long created = 0;

            IntPtr handle = OpenForQuery(pid);
            if (handle != IntPtr.Zero)
            {
                try
                {
                    haveIo = Native.GetProcessIoCounters(handle, out io);
                    Native.GetProcessTimes(handle, out created, out _, out _, out _);
                    var buffer = new StringBuilder(1024);
                    uint size = (uint)buffer.Capacity;
                    if (Native.QueryFullProcessImageNameW(handle, 0, buffer, ref size))
                        exe = buffer.ToString();
                }
                finally { Native.CloseHandle(handle); }
            }
            process.Dispose();

            string name = CleanName(processName, exe);
            if (etwIo == null && !haveIo) continue;

            long deltaRead = 0, deltaWrite = 0;
            if (etwIo != null)
            {
                if (etwIo.TryGetValue(pid, out var disks))
                {
                    foreach (var perDisk in disks)
                    {
                        if (selected != null && perDisk.Key != selected) continue;
                        deltaRead += perDisk.Value[0];
                        deltaWrite += perDisk.Value[1];
                    }
                }
            }
            else
            {
                if (!_prevIo.TryGetValue(pid, out var previous)) continue;
                if (created != 0 && previous.Created != created) continue;
                deltaWrite = io.WriteTransferCount >= previous.Write
                    ? (long)(io.WriteTransferCount - previous.Write) : 0;
                deltaRead = io.ReadTransferCount >= previous.Read
                    ? (long)(io.ReadTransferCount - previous.Read) : 0;
            }

            if (deltaWrite != 0 || deltaRead != 0)
            {
                lock (_lock)
                {
                    if (!_sessionStats.TryGetValue(name, out var stat))
                    {
                        stat = new SessionStat();
                        _sessionStats[name] = stat;
                    }
                    stat.Written += deltaWrite;
                    stat.Read += deltaRead;
                    if (!string.IsNullOrEmpty(exe)) stat.Exe = exe;
                }
            }

            if (haveIo)
                newIo[pid] = (created, io.WriteTransferCount, io.ReadTransferCount);
            pidToName[pid] = (name, exe);

            if (!grouped.TryGetValue(name, out var group))
            {
                group = new GroupRow
                {
                    Pid = pid, Name = name, Exe = exe,
                    WriteSpeed = deltaWrite / dt, ReadSpeed = deltaRead / dt,
                };
                grouped[name] = group;
            }
            else
            {
                group.WriteSpeed += deltaWrite / dt;
                group.ReadSpeed += deltaRead / dt;
                group.Count++;
                if (string.IsNullOrEmpty(group.Exe)) group.Exe = exe;
            }
        }

        _prevIo.Clear();
        foreach (var kv in newIo) _prevIo[kv.Key] = kv.Value;
        foreach (var kv in pidToName) _pidCache[kv.Key] = kv.Value;

        // Завершённые/защищённые/короткие процессы: их байты — тоже реальная запись.
        if (etwIo != null)
        {
            foreach (var kv in etwIo)
            {
                if (pidToName.ContainsKey(kv.Key)) continue;
                long deltaRead = 0, deltaWrite = 0;
                foreach (var perDisk in kv.Value)
                {
                    if (selected != null && perDisk.Key != selected) continue;
                    deltaRead += perDisk.Value[0];
                    deltaWrite += perDisk.Value[1];
                }
                if (deltaRead == 0 && deltaWrite == 0) continue;

                var (name, exe) = ResolveName(kv.Key, pidToName);
                lock (_lock)
                {
                    if (!_sessionStats.TryGetValue(name, out var stat))
                    {
                        stat = new SessionStat();
                        _sessionStats[name] = stat;
                    }
                    stat.Written += deltaWrite;
                    stat.Read += deltaRead;
                    if (!string.IsNullOrEmpty(exe)) stat.Exe = exe;
                }

                if (!grouped.TryGetValue(name, out var group))
                {
                    grouped[name] = new GroupRow
                    {
                        Pid = kv.Key, Name = name, Exe = exe,
                        WriteSpeed = deltaWrite / dt, ReadSpeed = deltaRead / dt,
                    };
                }
                else
                {
                    group.WriteSpeed += deltaWrite / dt;
                    group.ReadSpeed += deltaRead / dt;
                    group.Count++;
                    if (string.IsNullOrEmpty(group.Exe)) group.Exe = exe;
                }
            }
            if (_pidCache.Count > 20000)
            {
                var stale = _pidCache.Keys.Where(k => !pidToName.ContainsKey(k)).Take(10000).ToList();
                foreach (int key in stale) _pidCache.Remove(key);
            }
        }

        // Детализация «что куда записало» — только выбранный диск.
        // Собственный процесс исключаем: его служебные записи (кэш шейдеров
        // драйвера, файлы статистики) — не то, что пользователь хочет видеть.
        var fileEvents = new List<(string Name, string Exe, string Path, long Read, long Write)>();
        if (etwFiles != null)
        {
            int ownPid = Environment.ProcessId;
            foreach (var kv in etwFiles)
            {
                if (kv.Key.Pid == ownPid) continue;
                string path = kv.Key.Path;
                if (selected != null && DiskInfo.Letter(path) != selected) continue;
                var (name, exe) = ResolveName(kv.Key.Pid, pidToName);
                fileEvents.Add((name, exe, path, kv.Value[0], kv.Value[1]));
            }
        }

        // Сумма по файлам — ровно тот поток байтов, который увидит журнал.
        // Верхняя строка, карточки и колонки считают именно её, поэтому
        // сходятся между собой без остатка.
        long fileWriteBytes = 0, fileReadBytes = 0;
        foreach (var item in fileEvents)
        {
            fileWriteBytes += item.Write;
            fileReadBytes += item.Read;
        }

        DateTime nowTime = DateTime.Now;
        lock (_lock)
        {
            foreach (var item in fileEvents)
            {
                string folder = Path.GetDirectoryName(item.Path) ?? "";

                // Полный учёт чтения по папкам: сюда попадают и файлы,
                // в которые запись не шла. Это тот же поток байтов, что
                // показывает карточка «ЧТЕНИЕ СЕЙЧАС».
                var folderKey = ((item.Name ?? "").ToLowerInvariant(),
                                 folder.ToLowerInvariant());
                if (!_folderRead.TryGetValue(folderKey, out var folderStat))
                {
                    folderStat = new FolderReadStat
                    {
                        Name = item.Name,
                        Folder = folder,
                        Exe = item.Exe,
                    };
                    _folderRead[folderKey] = folderStat;
                }
                folderStat.Read += item.Read;
                folderStat.LastSeen = nowTime;
                if (string.IsNullOrEmpty(folderStat.Exe)) folderStat.Exe = item.Exe;

                var key = (item.Name, item.Path);
                if (!_writeLog.TryGetValue(key, out var entry))
                {
                    // В журнал попадают все пишущие файлы и крупное чистое
                    // чтение. Мелкое чтение остаётся только в суммах по папкам,
                    // чтобы таблица не забивалась служебными файлами.
                    if (item.Write <= 0 && item.Read < ReadOnlyFileThreshold) continue;
                    entry = new WriteEntry
                    {
                        Exe = item.Exe,
                        Folder = folder,
                    };
                    _writeLog[key] = entry;
                }
                entry.Written += item.Write;
                entry.Read += item.Read;
                entry.WriteSpeed = item.Write / dt;
                entry.ReadSpeed = item.Read / dt;
                entry.LastSeen = nowTime;
                if (string.IsNullOrEmpty(entry.Exe)) entry.Exe = item.Exe;
            }

            // Журнал не должен расти бесконечно: при переполнении убираем
            // самые мелкие чисто читаемые записи, пишущие не трогаем.
            if (_writeLog.Count > MaxWriteLogEntries)
            {
                // Освобождаем сразу с запасом, чтобы не сортировать журнал
                // на каждом тике, пока он едва перевалил за предел.
                int excess = _writeLog.Count - MaxWriteLogEntries + 2000;
                var drop = _writeLog
                    .Where(kv => kv.Value.Written == 0)
                    .OrderBy(kv => kv.Value.Read)
                    .Take(excess)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var key in drop) _writeLog.Remove(key);
            }
            if (etwFiles != null)
            {
                foreach (var entry in _writeLog.Values)
                {
                    if (entry.LastSeen == nowTime) continue;
                    entry.WriteSpeed = 0;
                    entry.ReadSpeed = 0;
                }
            }
        }

        // Сводка по выбранному диску.
        DiskCounters disk = DiskInfo.ReadCounters(_settings.WatchDrive);
        string drive = DiskInfo.NormalizeDrive(_settings.WatchDrive);
        if (disk != null &&
            !string.Equals(drive, _diskDrive, StringComparison.OrdinalIgnoreCase))
        {
            // Сменился диск — сбрасываем точку отсчёта, иначе первый замер
            // физического счётчика даст скачок.
            _diskDrive = drive;
            previousDisk = disk;
        }

        double writeSpeed = 0, readSpeed = 0, busy = 0;
        if (disk != null && previousDisk != null)
        {
            writeSpeed = Math.Max(0, disk.BytesWritten - previousDisk.BytesWritten) / dt;
            readSpeed = Math.Max(0, disk.BytesRead - previousDisk.BytesRead) / dt;
            long readDelta = disk.ReadTime - previousDisk.ReadTime;
            long writeDelta = disk.WriteTime - previousDisk.WriteTime;
            double busyMs = Math.Max(0, readDelta + writeDelta) / 10_000.0;
            busy = Math.Clamp(busyMs / (dt * 10), 0, 100);
        }
        previousDisk = disk;

        // Подкачка: в pagefile.sys пишет ядро, у неё нет «процесса-писателя»,
        // поэтому ETW её не видит. Добавляем её в журнал отдельной строкой —
        // тогда «Запись» и «Статистика» считают одни и те же байты.
        var (pageIn, pageOut) = _pagefile.Sample();
        bool onSystem = selected == null || selected == DiskInfo.Letter(DiskInfo.SystemDrive);
        if (!_pagefile.Available || !onSystem)
        {
            pageIn = 0;
            pageOut = 0;
        }
        else
        {
            long pageWritten = (long)(pageOut * dt);
            long pageRead = (long)(pageIn * dt);
            string pagePath = Path.Combine(DiskInfo.SystemDrive, "pagefile.sys");
            string pageFolder = DiskInfo.SystemDrive;
            lock (_lock)
            {
                if (!_sessionStats.TryGetValue("pagefile.sys", out var stat))
                {
                    stat = new SessionStat();
                    _sessionStats["pagefile.sys"] = stat;
                }
                stat.Written += pageWritten;
                stat.Read += pageRead;
                stat.Exe = pagePath;

                var key = ("pagefile.sys", pagePath);
                if (!_writeLog.TryGetValue(key, out var entry))
                {
                    entry = new WriteEntry { Exe = pagePath, Folder = pageFolder };
                    _writeLog[key] = entry;
                }
                entry.Written += pageWritten;
                entry.Read += pageRead;
                entry.WriteSpeed = pageOut;
                entry.ReadSpeed = pageIn;
                entry.LastSeen = nowTime;

                var folderKey = ("pagefile.sys", pageFolder.ToLowerInvariant());
                if (!_folderRead.TryGetValue(folderKey, out var folderStat))
                {
                    folderStat = new FolderReadStat
                    {
                        Name = "pagefile.sys",
                        Folder = pageFolder,
                        Exe = pagePath,
                    };
                    _folderRead[folderKey] = folderStat;
                }
                folderStat.Read += pageRead;
                folderStat.LastSeen = nowTime;
            }
        }

        if (etwFiles != null)
        {
            // Точный режим: верхняя строка, карточки и колонки считают
            // один и тот же поток байтов ETW по файлам выбранного диска
            // плюс подкачку, у которой нет файлового события.
            writeSpeed = (fileWriteBytes + (long)(pageOut * dt)) / dt;
            readSpeed = (fileReadBytes + (long)(pageIn * dt)) / dt;
        }

        var summary = new DiskSummary
        {
            WriteSpeed = writeSpeed,
            ReadSpeed = readSpeed,
            Busy = busy,
            PagefileWrite = pageOut,
            PagefileRead = pageIn,
            Exact = etwIo != null,
        };
        SummaryUpdated?.Invoke(summary);

        if (NeedWriteRows)
            WriteLogUpdated?.Invoke(GetWriteSnapshot(_settings.WatchDrive, 5000));
    }

    private (string Name, string Exe) ResolveName(int pid,
        Dictionary<int, (string Name, string Exe)> live)
    {
        if (live.TryGetValue(pid, out var hit)) return hit;
        if (_pidCache.TryGetValue(pid, out hit))
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                string name = CleanName(process.ProcessName, hit.Exe);
                var fresh = (name, hit.Exe);
                _pidCache[pid] = fresh;
                return fresh;
            }
            catch { return hit; }
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            string exe = "";
            IntPtr handle = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (handle != IntPtr.Zero)
            {
                try
                {
                    var buffer = new StringBuilder(1024);
                    uint size = (uint)buffer.Capacity;
                    if (Native.QueryFullProcessImageNameW(handle, 0, buffer, ref size))
                        exe = buffer.ToString();
                }
                finally { Native.CloseHandle(handle); }
            }
            var fresh = (CleanName(process.ProcessName, exe), exe);
            _pidCache[pid] = fresh;
            return fresh;
        }
        catch
        {
            var fallback = ("PID " + pid, "");
            _pidCache[pid] = fallback;
            return fallback;
        }
    }

    private static string CleanName(string processName, string exe)
    {
        if (!string.IsNullOrEmpty(exe)) return Path.GetFileName(exe);
        if (string.IsNullOrEmpty(processName)) return "?";
        if (processName.Equals("System", StringComparison.OrdinalIgnoreCase) ||
            processName.Equals("Idle", StringComparison.OrdinalIgnoreCase) ||
            processName.Equals("Registry", StringComparison.OrdinalIgnoreCase) ||
            processName.Equals("Memory Compression", StringComparison.OrdinalIgnoreCase) ||
            processName.Equals("Secure System", StringComparison.OrdinalIgnoreCase))
            return processName;
        return processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName : processName + ".exe";
    }

    // --------------------------------------------------------------- снимки
    /// <summary>
    /// Статистика сессии по выбранному диску. В точном режиме считается по
    /// тому же журналу, что и таблица «Запись» (включая подкачку), поэтому
    /// итоги на двух страницах совпадают. Без ETW остаются счётчики процессов.
    /// </summary>
    public Dictionary<string, SessionStat> GetStatsSnapshot(string drive = null)
    {
        if (!_etw.Available) return LegacyStatsSnapshot();

        string watch = string.IsNullOrEmpty(drive) ? _settings.WatchDrive : drive;
        char? letter = string.IsNullOrEmpty(watch) ? null : DiskInfo.Letter(watch);

        var result = new Dictionary<string, SessionStat>(StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            foreach (var kv in _writeLog)
            {
                if (letter != null && DiskInfo.Letter(kv.Key.Path) != letter) continue;
                if (!result.TryGetValue(kv.Key.Name, out var stat))
                {
                    stat = new SessionStat();
                    result[kv.Key.Name] = stat;
                }
                stat.Written += kv.Value.Written;
                stat.Read += kv.Value.Read;
                if (!string.IsNullOrEmpty(kv.Value.Exe)) stat.Exe = kv.Value.Exe;
            }

            // Чтение берём из полных сумм по папкам: там есть и файлы,
            // в которые запись не шла.
            var readByApp = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var exeByApp = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var stat in _folderRead.Values)
            {
                if (letter != null && DiskInfo.Letter(stat.Folder) != letter) continue;
                readByApp.TryGetValue(stat.Name, out long sum);
                readByApp[stat.Name] = sum + stat.Read;
                if (!string.IsNullOrEmpty(stat.Exe)) exeByApp[stat.Name] = stat.Exe;
            }
            foreach (var kv in readByApp)
            {
                if (!result.TryGetValue(kv.Key, out var stat))
                {
                    stat = new SessionStat();
                    result[kv.Key] = stat;
                }
                stat.Read = kv.Value;
                if (string.IsNullOrEmpty(stat.Exe) &&
                    exeByApp.TryGetValue(kv.Key, out string exe))
                    stat.Exe = exe;
            }
        }
        return result;
    }

    private Dictionary<string, SessionStat> LegacyStatsSnapshot()
    {
        lock (_lock)
        {
            var copy = new Dictionary<string, SessionStat>(_sessionStats.Count,
                StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _sessionStats)
                copy[kv.Key] = new SessionStat
                {
                    Written = kv.Value.Written,
                    Read = kv.Value.Read,
                    Exe = kv.Value.Exe,
                };
            return copy;
        }
    }

    /// <summary>
    /// Полные итоги по диску: сумма по всему журналу, а не по видимым строкам.
    /// Нужна карточкам, потому что таблица показывает только топ файлов.
    /// </summary>
    public SessionTotals GetTotals(string drive)
    {
        char? letter = string.IsNullOrEmpty(drive) ? null : DiskInfo.Letter(drive);
        lock (_lock)
        {
            long written = 0, read = 0, files = 0;
            foreach (var kv in _writeLog)
            {
                if (letter != null && DiskInfo.Letter(kv.Key.Path) != letter) continue;
                written += kv.Value.Written;
                read += kv.Value.Read;
                files++;
            }

            long fullRead = 0;
            bool hasFolderReads = false;
            foreach (var stat in _folderRead.Values)
            {
                if (letter != null && DiskInfo.Letter(stat.Folder) != letter) continue;
                fullRead += stat.Read;
                hasFolderReads = true;
            }
            if (hasFolderReads) read = fullRead;

            return new SessionTotals { Written = written, Read = read, Files = files };
        }
    }

    public List<FileRow> GetFileRows(string drive, int limit = 5000)
    {
        char? letter = string.IsNullOrEmpty(drive) ? null : DiskInfo.Letter(drive);
        var items = new List<KeyValuePair<(string Name, string Path), WriteEntry>>();
        lock (_lock)
        {
            items.Capacity = _writeLog.Count;
            foreach (var kv in _writeLog)
            {
                if (letter != null && DiskInfo.Letter(kv.Key.Path) != letter) continue;
                items.Add(kv);
            }
        }
        return BuildFileRows(items, limit);
    }

    /// <summary>
    /// Один проход по журналу: видимые строки, полные итоги и чтение по
    /// папкам. Страница «Запись» получает всё сразу, без трёх блокировок.
    /// </summary>
    public WriteSnapshot GetWriteSnapshot(string drive, int limit = 5000)
    {
        char? letter = string.IsNullOrEmpty(drive) ? null : DiskInfo.Letter(drive);
        var items = new List<KeyValuePair<(string Name, string Path), WriteEntry>>();
        var folderReads = new List<FolderReadStat>();
        long written = 0, read = 0, files = 0;

        lock (_lock)
        {
            items.Capacity = _writeLog.Count;
            foreach (var kv in _writeLog)
            {
                if (letter != null && DiskInfo.Letter(kv.Key.Path) != letter) continue;
                items.Add(kv);
                written += kv.Value.Written;
                read += kv.Value.Read;
                files++;
            }

            long fullRead = 0;
            bool hasFolderReads = false;
            folderReads.Capacity = _folderRead.Count;
            foreach (var stat in _folderRead.Values)
            {
                if (letter != null && DiskInfo.Letter(stat.Folder) != letter) continue;
                fullRead += stat.Read;
                hasFolderReads = true;
                folderReads.Add(new FolderReadStat
                {
                    Name = stat.Name,
                    Folder = stat.Folder,
                    Exe = stat.Exe,
                    Read = stat.Read,
                    LastSeen = stat.LastSeen,
                });
            }
            if (hasFolderReads) read = fullRead;
        }

        return new WriteSnapshot
        {
            Rows = BuildFileRows(items, limit),
            FolderReads = folderReads,
            Totals = new SessionTotals { Written = written, Read = read, Files = files },
            Exact = _etw.Available,
        };
    }

    private static List<FileRow> BuildFileRows(
        List<KeyValuePair<(string Name, string Path), WriteEntry>> items, int limit)
    {
        var writers = items
            .Where(kv => kv.Value.Written > 0)
            .OrderByDescending(kv => kv.Value.Written)
            .Take(limit);

        // Чисто читаемые файлы — отдельным списком: иначе крупное чтение
        // вытеснило бы из топа мелкие, но реально пишущие файлы.
        var readers = items
            .Where(kv => kv.Value.Written == 0)
            .OrderByDescending(kv => kv.Value.Read)
            .Take(Math.Min(2000, Math.Max(200, limit / 2)));

        return writers.Concat(readers)
            .Select(kv => new FileRow
            {
                Name = kv.Key.Name,
                Path = kv.Key.Path,
                Folder = kv.Value.Folder,
                Exe = kv.Value.Exe,
                Written = kv.Value.Written,
                Read = kv.Value.Read,
                WriteSpeed = kv.Value.WriteSpeed,
                ReadSpeed = kv.Value.ReadSpeed,
                LastSeen = kv.Value.LastSeen,
            })
            .ToList();
    }

    /// <summary>
    /// Суммы чтения по парам «программа + папка» для выбранного диска.
    /// Учитывается всё чтение, а не только файлы, в которые шла запись.
    /// </summary>
    public List<FolderReadStat> GetFolderReads(string drive)
    {
        char? letter = string.IsNullOrEmpty(drive) ? null : DiskInfo.Letter(drive);
        lock (_lock)
        {
            var result = new List<FolderReadStat>(_folderRead.Count);
            foreach (var stat in _folderRead.Values)
            {
                if (letter != null && DiskInfo.Letter(stat.Folder) != letter) continue;
                result.Add(new FolderReadStat
                {
                    Name = stat.Name,
                    Folder = stat.Folder,
                    Exe = stat.Exe,
                    Read = stat.Read,
                    LastSeen = stat.LastSeen,
                });
            }
            return result;
        }
    }

    public Dictionary<string, List<PlaceRow>> GetAppPlaces(int perApp = 8)
    {
        if (DateTime.UtcNow - _placesStamp < TimeSpan.FromSeconds(5)) return _places;

        List<KeyValuePair<(string Name, string Path), WriteEntry>> items;
        lock (_lock) items = _writeLog.ToList();

        var byApp = new Dictionary<string, Dictionary<string, (string Folder, long Written, long Files)>>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var kv in items)
        {
            string folder = kv.Value.Folder;
            if (string.IsNullOrEmpty(folder)) continue;
            if (!byApp.TryGetValue(kv.Key.Name, out var per))
            {
                per = new Dictionary<string, (string, long, long)>(StringComparer.OrdinalIgnoreCase);
                byApp[kv.Key.Name] = per;
            }
            string key = folder.ToLowerInvariant();
            per.TryGetValue(key, out var entry);
            per[key] = (entry.Folder ?? folder, entry.Written + kv.Value.Written, entry.Files + 1);
        }

        var result = new Dictionary<string, List<PlaceRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in byApp)
        {
            result[kv.Key] = kv.Value.Values
                .OrderByDescending(v => v.Written)
                .Take(Math.Max(1, perApp))
                .Select(v => new PlaceRow(v.Folder, v.Files, v.Written))
                .ToList();
        }
        _places = result;
        _placesStamp = DateTime.UtcNow;
        return result;
    }

    public void Stop()
    {
        _stop.Set();
        _etw.Stop();
        try { _thread?.Join(3000); } catch { }
        _thread = null;
        _pagefile.Dispose();
    }

    public void Dispose()
    {
        Stop();
        _etw.Dispose();
        _stop.Dispose();
    }
}
