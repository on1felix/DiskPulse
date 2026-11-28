using System.Collections.Concurrent;
using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace DiskPulse;

public sealed class DiskCounters
{
    public long BytesRead;
    public long BytesWritten;
    public long ReadTime;
    public long WriteTime;
}

public static class DiskInfo
{
    public static string SystemDrive
    {
        get
        {
            string root = Environment.GetEnvironmentVariable("SystemDrive");
            if (string.IsNullOrWhiteSpace(root)) root = "C:";
            return char.ToUpperInvariant(root[0]) + ":\\";
        }
    }

    /// <summary>'d:' / 'D:/' / 'D:\' → 'D:\'; пустое значение → системный диск.</summary>
    public static string NormalizeDrive(string drive)
    {
        string text = (drive ?? "").Trim().Replace('/', '\\');
        if (text.Length >= 2 && text[1] == ':' && char.IsLetter(text[0]))
            return char.ToUpperInvariant(text[0]) + ":\\";
        return SystemDrive;
    }

    public static char? Letter(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length < 2 || path[1] != ':') return null;
        char c = char.ToUpperInvariant(path[0]);
        return char.IsLetter(c) ? c : null;
    }

    public static List<string> ListDrives()
    {
        var result = new List<string>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                string name = drive.Name;
                if (name.Length < 2 || name[1] != ':') continue;
                try
                {
                    if (!Directory.Exists(name)) continue;
                }
                catch { continue; }
                string normalized = char.ToUpperInvariant(name[0]) + ":\\";
                if (!result.Contains(normalized)) result.Add(normalized);
            }
        }
        catch { }
        result.Sort(StringComparer.OrdinalIgnoreCase);
        if (result.Count == 0) result.Add(SystemDrive);
        return result;
    }

    // ------------------------------------------------ буква → физический диск
    private static readonly ConcurrentDictionary<char, (string Value, DateTime Stamp)> PhysicalCache = new();
    private static readonly TimeSpan NoneTtl = TimeSpan.FromMinutes(2);

    public static string DriveToPhysical(string drive)
    {
        char? letter = Letter(NormalizeDrive(drive));
        if (letter == null) return null;
        char key = letter.Value;
        if (PhysicalCache.TryGetValue(key, out var hit))
        {
            if (hit.Value != null || DateTime.UtcNow - hit.Stamp < NoneTtl) return hit.Value;
        }

        string result = null;
        IntPtr handle = Native.CreateFileW($@"\\.\{key}:", 0,
            Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero,
            Native.OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle != IntPtr.Zero && handle != new IntPtr(-1))
        {
            try
            {
                int size = Marshal.SizeOf<Native.STORAGE_DEVICE_NUMBER>();
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (Native.DeviceIoControl(handle, Native.IOCTL_STORAGE_GET_DEVICE_NUMBER,
                            IntPtr.Zero, 0, buffer, (uint)size, out _, IntPtr.Zero))
                    {
                        var number = Marshal.PtrToStructure<Native.STORAGE_DEVICE_NUMBER>(buffer);
                        result = "PhysicalDrive" + number.DeviceNumber;
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { Native.CloseHandle(handle); }
        }

        PhysicalCache[key] = (result, DateTime.UtcNow);
        return result;
    }

    public static void ClearPhysicalCache() => PhysicalCache.Clear();

    // ------------------------------------------------------------ счётчики
    public static DiskCounters ReadCounters(string drive)
    {
        string letter = NormalizeDrive(drive).Substring(0, 2);
        var counters = ReadPerformance($@"\\.\{letter}");
        if (counters != null) return counters;

        string physical = DriveToPhysical(drive);
        if (!string.IsNullOrEmpty(physical))
            return ReadPerformance($@"\\.\{physical}");
        return null;
    }

    private static DiskCounters ReadPerformance(string device)
    {
        IntPtr handle = Native.CreateFileW(device, 0,
            Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero,
            Native.OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return null;

        try
        {
            const int size = 88;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                for (int i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
                if (!Native.DeviceIoControl(handle, Native.IOCTL_DISK_PERFORMANCE,
                        IntPtr.Zero, 0, buffer, size, out _, IntPtr.Zero))
                    return null;
                return new DiskCounters
                {
                    BytesRead = Marshal.ReadInt64(buffer, 0),
                    BytesWritten = Marshal.ReadInt64(buffer, 8),
                    ReadTime = Marshal.ReadInt64(buffer, 16),
                    WriteTime = Marshal.ReadInt64(buffer, 24),
                };
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { Native.CloseHandle(handle); }
    }

    // --------------------------------------------------------- автозапуск
    public static bool SetAutostart(bool enabled, bool minimized = true)
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (key == null) return false;
            if (enabled)
            {
                string exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return false;
                key.SetValue("DiskPulse", minimized ? $"\"{exe}\" --minimized" : $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue("DiskPulse", false);
            }
            return true;
        }
        catch { return false; }
    }

    // -------------------------------------------------------------- живость
    public static HashSet<string> AliveNames()
    {
        var alive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                string name = process.ProcessName;
                if (!string.IsNullOrEmpty(name))
                {
                    alive.Add(name);
                    alive.Add(name + ".exe");
                }
            }
            catch { }
            finally { process.Dispose(); }
        }
        return alive;
    }
}

/// <summary>Обмен с файлом подкачки через счётчики PDH (запись делает ядро, не процесс).</summary>
public sealed class PagefileCounters : IDisposable
{
    private const int PageSize = 4096;
    private IntPtr _query;
    private IntPtr _in;
    private IntPtr _out;
    private bool _available;

    public bool Available => _available;

    public PagefileCounters()
    {
        try
        {
            if (Native.PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0) return;
            bool okIn = Native.PdhAddEnglishCounterW(_query, @"\Memory\Pages Input/sec", IntPtr.Zero, out _in) == 0;
            bool okOut = Native.PdhAddEnglishCounterW(_query, @"\Memory\Pages Output/sec", IntPtr.Zero, out _out) == 0;
            if (okIn && okOut)
            {
                Native.PdhCollectQueryData(_query);
                _available = true;
            }
        }
        catch { _available = false; }
    }

    public (double Read, double Write) Sample()
    {
        if (!_available) return (0, 0);
        try
        {
            if (Native.PdhCollectQueryData(_query) != 0) return (0, 0);
            return (Read(_in), Read(_out));
        }
        catch { return (0, 0); }
    }

    private static double Read(IntPtr counter)
    {
        if (Native.PdhGetFormattedCounterValue(counter, Native.PDH_FMT_DOUBLE,
                IntPtr.Zero, out var value) != 0) return 0;
        return Math.Max(0, value.DoubleValue) * PageSize;
    }

    public void Dispose()
    {
        try
        {
            if (_query != IntPtr.Zero)
            {
                Native.PdhCloseQuery(_query);
                _query = IntPtr.Zero;
            }
        }
        catch { }
        _available = false;
    }
}
