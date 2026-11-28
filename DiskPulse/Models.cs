using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DiskPulse;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise([CallerMemberName] string name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Строка таблицы «Запись на диск».</summary>
public sealed class WriteRow : Observable
{
    private long _written, _read, _count;
    private double _writeSpeed, _readSpeed;
    private DateTime _lastSeen;
    private bool _dim;
    private string _topPath = "";
    private string _second = "";
    private string _exe = "";
    private int _writtenTier;
    private int _speedTier;

    public WriteRow(string name, string path, string folder, string exe, string key = null)
    {
        Name = name ?? "";
        Path = path ?? "";
        Folder = folder ?? "";
        _exe = exe ?? "";
        Key = key ?? Name + "\u0001" + Path;
    }

    public string Key { get; }
    public string Name { get; }
    public string Path { get; }
    public string Folder { get; }

    /// <summary>Путь к exe; может уточниться позже — тогда обновляется иконка.</summary>
    public string Exe
    {
        get => _exe;
        set
        {
            if (!Set(ref _exe, value ?? "")) return;
            Raise(nameof(Icon));
        }
    }

    /// <summary>Служебная строка «Система и кэш»: не файл и не процесс.</summary>
    public bool IsSynthetic { get; init; }

    public long Written
    {
        get => _written;
        set
        {
            if (!Set(ref _written, value)) return;
            Raise(nameof(WrittenText));
            int tier = value >= 1024L * 1024 * 1024 ? 2
                     : value >= 100L * 1024 * 1024 ? 1 : 0;
            if (tier == _writtenTier) return;
            _writtenTier = tier;
            Raise(nameof(WrittenBrush));
        }
    }

    public long Read
    {
        get => _read;
        set { if (Set(ref _read, value)) Raise(nameof(ReadText)); }
    }

    public long Count { get => _count; set { if (Set(ref _count, value)) Raise(nameof(CountText)); } }
    public double WriteSpeed
    {
        get => _writeSpeed;
        set
        {
            if (!Set(ref _writeSpeed, value)) return;
            Raise(nameof(WriteSpeedText));
            int tier = value > 10 * 1024 * 1024 ? 2
                     : value > 1024 * 1024 ? 1 : 0;
            if (tier == _speedTier) return;
            _speedTier = tier;
            Raise(nameof(SpeedBrush));
        }
    }
    public double ReadSpeed { get => _readSpeed; set => Set(ref _readSpeed, value); }
    public DateTime LastSeen
    {
        get => _lastSeen;
        set { if (Set(ref _lastSeen, value)) Raise(nameof(LastSeenText)); }
    }
    public bool Dim
    {
        get => _dim;
        set
        {
            if (!Set(ref _dim, value)) return;
            Raise(nameof(RowBrush));
            Raise(nameof(WrittenBrush));
            Raise(nameof(SpeedBrush));
        }
    }
    public string TopPath { get => _topPath; set => Set(ref _topPath, value); }

    /// <summary>Вторая колонка: путь в режиме файлов, число файлов в режиме папок.</summary>
    public string Second { get => _second; set => Set(ref _second, value); }

    public string WrittenText => IsSynthetic ? "—" : Format.Bytes(_written);
    public string ReadText => IsSynthetic ? "—" : Format.Bytes(_read);
    public string CountText => Format.Count(_count);
    public string WriteSpeedText => Format.Speed(_writeSpeed);
    public string LastSeenText => _lastSeen == default ? "—" : Format.Clock(_lastSeen);

    public System.Windows.Media.ImageSource Icon => IconCache.Get(Exe);

    public System.Windows.Media.Brush RowBrush =>
        IsSynthetic ? Theme.Brush("Ink2")
                    : _dim ? Theme.Brush("Ink4") : Theme.Brush("Ink1");

    public System.Windows.Media.Brush WrittenBrush =>
        IsSynthetic ? Theme.Brush("Ink2")
                    : _dim ? Theme.Brush("Ink4")
                    : _written >= 1024L * 1024 * 1024 ? Theme.Brush("Accent")
                    : _written >= 100L * 1024 * 1024 ? Theme.Brush("Warn")
                    : Theme.Brush("Ink1");

    public System.Windows.Media.Brush SpeedBrush =>
        IsSynthetic ? Theme.Brush("Ink2")
                    : _dim ? Theme.Brush("Ink4")
                    : _writeSpeed > 10 * 1024 * 1024 ? Theme.Brush("Accent")
                    : _writeSpeed > 1024 * 1024 ? Theme.Brush("Warn")
                    : Theme.Brush("Ink1");

    public void Update(long written, long read, long count, double writeSpeed,
                       double readSpeed, DateTime lastSeen, string topPath)
    {
        Written = written;
        Read = read;
        Count = count;
        WriteSpeed = writeSpeed;
        ReadSpeed = readSpeed;
        LastSeen = lastSeen;
        TopPath = topPath ?? "";
    }
}

/// <summary>Строка «Статистика → текущая сессия».</summary>
public sealed class AppRow : Observable
{
    private long _written, _read;
    private bool _dim;
    private string _exe = "";

    public AppRow(string name, string exe)
    {
        Name = name ?? "";
        _exe = exe ?? "";
    }

    public string Name { get; }

    public string Exe
    {
        get => _exe;
        set
        {
            if (!Set(ref _exe, value ?? "")) return;
            Raise(nameof(Icon));
        }
    }

    public long Written { get => _written; set { if (Set(ref _written, value)) Raise(nameof(WrittenText)); } }
    public long Read { get => _read; set { if (Set(ref _read, value)) Raise(nameof(ReadText)); } }

    public bool Dim
    {
        get => _dim;
        set
        {
            if (!Set(ref _dim, value)) return;
            Raise(nameof(RowBrush));
        }
    }

    public string WrittenText => Format.Bytes(_written);
    public string ReadText => Format.Bytes(_read);
    public System.Windows.Media.ImageSource Icon => IconCache.Get(Exe);
    public System.Windows.Media.Brush RowBrush =>
        _dim ? Theme.Brush("Ink4") : Theme.Brush("Ink1");
}

/// <summary>Куда писало выбранное приложение.</summary>
public sealed class PlaceRow : Observable
{
    public PlaceRow(string folder, long files, long written)
    {
        Folder = folder ?? "";
        Files = files;
        Written = written;
    }

    public string Folder { get; }
    public long Files { get; }
    public long Written { get; }
    public string FilesText => Format.Count(Files);
    public string WrittenText => Format.Bytes(Written);
}

/// <summary>Событие файловой системы (страница «Файлы и папки»).</summary>
public sealed class EventRow
{
    public EventRow(string path, long count, DateTime last)
    {
        Path = path ?? "";
        Count = count;
        Last = last;
    }

    public string Path { get; }
    public long Count { get; }
    public DateTime Last { get; }
    public string CountText => Format.Count(Count);
    public string LastText => Last == default ? "—" : Format.Clock(Last);
}

/// <summary>Сводка по выбранному диску за последний интервал.</summary>
public sealed class DiskSummary
{
    public double WriteSpeed { get; init; }
    public double ReadSpeed { get; init; }
    public double Busy { get; init; }
    public double PagefileWrite { get; init; }
    public double PagefileRead { get; init; }
    public bool Exact { get; init; }
}

/// <summary>Снимок строки журнала записи, который отдаёт монитор.</summary>
public sealed class FileRow
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public string Folder { get; init; } = "";
    public string Exe { get; init; } = "";
    public long Written { get; init; }
    public long Read { get; init; }
    public double WriteSpeed { get; init; }
    public double ReadSpeed { get; init; }
    public DateTime LastSeen { get; init; }
    public long Count { get; init; }
    public string TopPath { get; init; } = "";
}

/// <summary>
/// Один снимок для страницы «Запись»: видимые строки, суммы чтения по папкам
/// и полные итоги. Собирается за один проход по журналу, чтобы UI не делал
/// три отдельных обхода словарей на 50 000 записей.
/// </summary>
public sealed class WriteSnapshot
{
    public List<FileRow> Rows { get; init; } = new();
    public List<FolderReadStat> FolderReads { get; init; } = new();
    public SessionTotals Totals { get; init; }
    public bool Exact { get; init; }
}

/// <summary>
/// Суммарное чтение по паре «программа + папка» для всех файлов выбранного
/// диска, включая те, в которые никогда не было записи. Именно эти суммы
/// показывают в таблице, поэтому «ЧТЕНИЕ» и колонка «ПРОЧИТАНО» сходятся.
/// </summary>
public sealed class FolderReadStat
{
    public string Name { get; init; } = "";
    public string Folder { get; init; } = "";
    public string Exe { get; set; } = "";
    public long Read { get; set; }
    public DateTime LastSeen { get; set; }
}

public sealed class SessionStat
{
    public long Written;
    public long Read;
    public string Exe = "";
}

/// <summary>
/// Полные итоги по выбранному диску. Считаются по всему журналу, а не по
/// видимым строкам таблицы: таблица показывает только топ файлов, поэтому
/// её сумма может быть меньше реальной.
/// </summary>
public sealed class SessionTotals
{
    public long Written { get; init; }
    public long Read { get; init; }
    public long Files { get; init; }
}

/// <summary>Запись истории сессий (совместима с disk_monitor_sessions.json).</summary>
public sealed class SessionRecord
{
    [System.Text.Json.Serialization.JsonPropertyName("start_iso")]
    public string StartIso { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("end_iso")]
    public string EndIso { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("duration_sec")]
    public long DurationSec { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("reason")]
    public string Reason { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("drive")]
    public string Drive { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("total_written")]
    public long TotalWritten { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("total_read")]
    public long TotalRead { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("apps")]
    public List<SessionApp> Apps { get; set; } = new();
}

/// <summary>Строка списка предыдущих сессий.</summary>
public sealed class SessionRow
{
    public SessionRow(SessionRecord record)
    {
        Record = record;
        DateTime.TryParse(record.StartIso, out DateTime start);
        DateTime.TryParse(record.EndIso, out DateTime end);
        StartText = start == default ? (record.StartIso ?? "—") : start.ToString("dd.MM HH:mm");
        EndText = end == default ? (record.EndIso ?? "—") : end.ToString("dd.MM HH:mm");
        DurationText = Format.Duration(record.DurationSec);
        WrittenText = Format.Bytes(record.TotalWritten);
        ReadText = Format.Bytes(record.TotalRead);
        ReasonText = record.Reason ?? "";
    }

    public SessionRecord Record { get; }
    public string StartText { get; }
    public string EndText { get; }
    public string DurationText { get; }
    public string WrittenText { get; }
    public string ReadText { get; }
    public string ReasonText { get; }
}

/// <summary>Состав выбранной прошлой сессии.</summary>
public sealed class DetailRow
{
    public DetailRow(SessionApp app)
    {
        Name = app.Name ?? "";
        WrittenText = Format.Bytes(app.Written);
        ReadText = Format.Bytes(app.Read);
        Exe = app.Exe ?? "";
        PlacesText = string.Join("  ·  ", (app.Places ?? new List<SessionPlace>())
            .Take(4).Select(p => p.Folder));
        FirstPlace = (app.Places ?? new List<SessionPlace>()).FirstOrDefault()?.Folder ?? "";
    }

    public string Name { get; }
    public string WrittenText { get; }
    public string ReadText { get; }
    public string Exe { get; }
    public string PlacesText { get; }
    public string FirstPlace { get; }
    public System.Windows.Media.ImageSource Icon => IconCache.Get(Exe);
}

public sealed class SessionApp
{
    [System.Text.Json.Serialization.JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("written")]
    public long Written { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("read")]
    public long Read { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("exe")]
    public string Exe { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("places")]
    public List<SessionPlace> Places { get; set; } = new();
}

public sealed class SessionPlace
{
    [System.Text.Json.Serialization.JsonPropertyName("folder")]
    public string Folder { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("written")]
    public long Written { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("files")]
    public long Files { get; set; }
}
