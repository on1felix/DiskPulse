using System.IO;

namespace DiskPulse;

public sealed class FsEntry
{
    public long Count;
    public DateTime Last;
}

/// <summary>
/// Наблюдение за выбранным диском через FileSystemWatcher: видит и скрытые
/// файлы, считает интенсивность изменений по файлам и папкам.
/// </summary>
public sealed class FileActivityMonitor : IDisposable
{
    private const int TrimAt = 6000;
    private const int Keep = 600;

    private readonly object _lock = new();
    private readonly Dictionary<string, FsEntry> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FsEntry> _folders = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher _watcher;
    private long _eventNumber;

    public string CurrentPath { get; private set; }
    public string Error { get; private set; }
    public bool Available => true;

    public bool Start(string path)
    {
        Stop();
        try
        {
            Reset();
            _watcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName |
                               NotifyFilters.DirectoryName | NotifyFilters.Size |
                               NotifyFilters.CreationTime,
                InternalBufferSize = 64 * 1024,
            };
            _watcher.Changed += (_, e) => Record(e.FullPath, false);
            _watcher.Created += (_, e) => Record(e.FullPath, Directory.Exists(e.FullPath));
            _watcher.Deleted += (_, e) => Record(e.FullPath, false);
            _watcher.Renamed += (_, e) => Record(e.FullPath, Directory.Exists(e.FullPath));
            _watcher.Error += (_, e) =>
            {
                Error = e.GetException() is InternalBufferOverflowException
                    ? "Буфер наблюдения переполнен: часть событий пропущена (диск очень активен)."
                    : "Ошибка наблюдения: " + e.GetException().Message;
            };
            _watcher.EnableRaisingEvents = true;
            CurrentPath = path;
            Error = null;
            return true;
        }
        catch (Exception ex)
        {
            Error = $"Не удалось начать наблюдение за {path}: {ex.Message}";
            _watcher = null;
            CurrentPath = null;
            return false;
        }
    }

    public void Stop()
    {
        try
        {
            if (_watcher != null)
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
            }
        }
        catch { }
        _watcher = null;
        CurrentPath = null;
    }

    private void Record(string path, bool isDirectory)
    {
        if (string.IsNullOrEmpty(path)) return;
        if (SettingsStore.IsOwnFile(path) || EtwMonitor.IsExcluded(path)) return;

        DateTime now = DateTime.Now;
        lock (_lock)
        {
            if (!isDirectory)
            {
                FsEntry entry = GetOrAdd(_files, path);
                entry.Count++;
                entry.Last = now;
            }
            string folder = isDirectory ? path : Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder))
            {
                FsEntry entry = GetOrAdd(_folders, folder);
                entry.Count++;
                entry.Last = now;
            }

            _eventNumber++;
            if (_eventNumber % Keep == 0) Trim();
        }
    }

    private static FsEntry GetOrAdd(Dictionary<string, FsEntry> map, string key)
    {
        if (!map.TryGetValue(key, out FsEntry entry))
        {
            entry = new FsEntry();
            map[key] = entry;
        }
        return entry;
    }

    private void Trim()
    {
        foreach (var map in new[] { _files, _folders })
        {
            if (map.Count <= TrimAt) continue;
            var top = map.OrderByDescending(kv => kv.Value.Count).Take(Keep).ToList();
            map.Clear();
            foreach (var kv in top) map[kv.Key] = kv.Value;
        }
    }

    public (List<EventRow> Files, List<EventRow> Folders, long TotalEvents) Snapshot()
    {
        List<KeyValuePair<string, FsEntry>> files, folders;
        lock (_lock)
        {
            files = _files.ToList();
            folders = _folders.ToList();
        }
        var fileRows = files.OrderByDescending(kv => kv.Value.Count).Take(100)
            .Select(kv => new EventRow(kv.Key, kv.Value.Count, kv.Value.Last)).ToList();
        var folderRows = folders.OrderByDescending(kv => kv.Value.Count).Take(100)
            .Select(kv => new EventRow(kv.Key, kv.Value.Count, kv.Value.Last)).ToList();
        long total = files.Sum(kv => kv.Value.Count) + folders.Sum(kv => kv.Value.Count);
        return (fileRows, folderRows, total);
    }

    public int PathCount
    {
        get { lock (_lock) return _files.Count + _folders.Count; }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _files.Clear();
            _folders.Clear();
            _eventNumber = 0;
        }
    }

    public void Dispose() => Stop();
}
