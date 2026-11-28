using System.Collections.ObjectModel;
using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DiskPulse;

public partial class WriteLogPage : UserControl
{
    private sealed class Agg
    {
        public string Name = "";
        public string Folder = "";
        public string Exe = "";
        public long Written;
        public long Read;
        public long Count;
        public double WriteSpeed;
        public double ReadSpeed;
        public DateTime Last;
        public string TopPath = "";
        public long TopWritten = -1;
    }

    /// <summary>
    /// Ключ группировки «программа + папка» без склейки строк: при тысячах
    /// файлов конкатенация на каждую строку каждый тик давала заметный мусор.
    /// </summary>
    private sealed class GroupKeyComparer : IEqualityComparer<(string Name, string Folder)>
    {
        public static readonly GroupKeyComparer Instance = new();

        public bool Equals((string Name, string Folder) x, (string Name, string Folder) y) =>
            string.Equals(x.Name ?? "", y.Name ?? "", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Folder ?? "", y.Folder ?? "", StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Name, string Folder) key) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(key.Name ?? ""),
                StringComparer.OrdinalIgnoreCase.GetHashCode(key.Folder ?? ""));
    }

    private readonly Settings _settings;
    private readonly Action<string> _onDriveChanged;
    private readonly Action _save;
    private readonly ObservableCollection<WriteRow> _items = new();
    private readonly Dictionary<string, WriteRow> _map = new(StringComparer.Ordinal);
    private readonly Dictionary<FileKey, WriteRow> _fileMap = new();
    private readonly HashSet<WriteRow> _live = new();
    private readonly HashSet<string> _alive = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<WriteRow> _entering = new();
    private readonly DispatcherTimer _searchTimer = new();

    private List<FileRow> _rows = new();
    private List<FolderReadStat> _folderReads = new();
    private SessionTotals _totals;
    private List<WriteRow> _visible = new();
    private List<WriteRow> _lastOrder;
    private bool _exact;
    private bool _folderMode = true;
    private int _sortColumn = 3;
    private bool _sortDesc = true;
    private bool _syncingCombo;
    private bool _ready;
    private double _diskWriteSpeed;
    private double _diskReadSpeed;
    private bool _hasDiskSummary;

    public WriteLogPage(Settings settings, Action<string> onDriveChanged, Action save)
    {
        InitializeComponent();
        _settings = settings;
        _onDriveChanged = onDriveChanged;
        _save = save;

        Table.ItemsSource = _items;
        Table.LoadingRow += Table_LoadingRow;

        // Поиск пересчитывает таблицу после паузы, а не на каждую букву:
        // при тысячах строк мгновенный пересчёт «заикается».
        _searchTimer.Interval = TimeSpan.FromMilliseconds(150);
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            Apply(false);
        };

        RefreshDrives();
        SetDrive(settings.WatchDrive);
        UpdateHeaders();
        Table.Columns[3].SortDirection = ListSortDirection.Descending;
        _ready = true;
        UpdateCards();
        UpdateStatus();
    }

    public void RefreshDrives()
    {
        object selected = DriveCombo.SelectedItem;
        _syncingCombo = true;
        try
        {
            DriveCombo.Items.Clear();
            foreach (string drive in DiskInfo.ListDrives()) DriveCombo.Items.Add(drive);
            if (selected is string text && DriveCombo.Items.Contains(text))
                DriveCombo.SelectedItem = text;
        }
        finally { _syncingCombo = false; }
    }

    public void SetDrive(string drive)
    {
        _syncingCombo = true;
        try
        {
            if (!DriveCombo.Items.Contains(drive)) DriveCombo.Items.Add(drive);
            DriveCombo.SelectedItem = drive;
        }
        finally { _syncingCombo = false; }
    }

    private void DriveCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _syncingCombo) return;
        if (DriveCombo.SelectedItem is string drive) _onDriveChanged?.Invoke(drive);
    }

    private void GroupCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        _folderMode = GroupCombo.SelectedIndex == 0;
        _map.Clear();
        _fileMap.Clear();
        _live.Clear();
        _items.Clear();
        _lastOrder = null;
        UpdateHeaders();
        Apply(false);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void UpdateHeaders()
    {
        if (Table.Columns.Count > 1)
            Table.Columns[1].Header = _folderMode ? "ФАЙЛОВ" : "ФАЙЛ";
    }

    public void UpdateData(List<FileRow> rows, bool exact,
                           List<FolderReadStat> folderReads = null,
                           SessionTotals totals = null)
    {
        _rows = rows ?? new List<FileRow>();
        _folderReads = folderReads ?? new List<FolderReadStat>();
        _totals = totals;
        _exact = exact;
        Apply();
    }

    /// <summary>Сводка «сейчас» — тот же источник, что и верхняя строка.</summary>
    public void SetDiskSummary(DiskSummary summary)
    {
        if (summary == null) return;
        _diskWriteSpeed = summary.WriteSpeed;
        _diskReadSpeed = summary.ReadSpeed;
        _hasDiskSummary = true;
        UpdateCards();
    }

    public void SetDim(HashSet<string> alive)
    {
        alive ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_alive.SetEquals(alive)) return;
        _alive.Clear();
        foreach (string name in alive) _alive.Add(name);
        foreach (var row in _items)
            row.Dim = row.IsSynthetic ? false : IsDimmed(row.Name);
    }

    private bool IsDimmed(string name) =>
        _alive.Count > 0 && !string.IsNullOrEmpty(name) &&
        !name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) &&
        !_alive.Contains(name);

    private void Apply(bool animate = true)
    {
        string query = (SearchBox.Text ?? "").Trim();
        IEnumerable<FileRow> filtered = _rows;
        if (query.Length > 0)
        {
            filtered = filtered.Where(r =>
                MatchesQuery(r.Name, r.Path, r.Folder, query));
        }

        List<WriteRow> rows = _folderMode
            ? Aggregate(filtered, query)
            : filtered.Select(ToFileRow).ToList();

        // Подгонять видимую сумму к общему итогу можно только когда таблица
        // не отфильтрована поиском — иначе самая крупная строка раздуется
        // до всего потока диска.
        bool global = query.Length == 0;
        AlignTotal(rows, global);
        rows.Sort(CompareRows);

        // Если состав и порядок строк не изменились (обычный тик), двигать
        // коллекцию и запускать FLIP-анимацию не нужно вообще.
        bool reorder = !SameOrder(_lastOrder, rows);
        DataGridMotion.Snapshot snapshot =
            animate && reorder ? DataGridMotion.Capture(Table) : null;

        Sync(rows, reorder);
        _lastOrder = rows;

        _visible = rows;
        UpdateCards();
        UpdateStatus();
        if (reorder) DataGridMotion.Play(Table, snapshot, Motion.RowMs);
    }

    private static bool SameOrder(List<WriteRow> previous, List<WriteRow> current)
    {
        if (previous == null || previous.Count != current.Count) return false;
        for (int i = 0; i < current.Count; i++)
            if (!ReferenceEquals(previous[i], current[i])) return false;
        return true;
    }

    /// <summary>
    /// Округление каждой строки до одного знака может дать сумму на 0,1
    /// меньше/больше верхней цифры. Подгоняем самую крупную строку, чтобы
    /// сложение видимых чисел совпадало с верхней строкой и карточкой.
    /// </summary>
    private void AlignTotal(List<WriteRow> rows, bool global)
    {
        if (!global || !_exact || !_hasDiskSummary || rows.Count == 0) return;

        double target = _diskWriteSpeed;
        double scale = DisplayScale(target);
        int digits = scale >= 1024 ? 1 : 0;

        double sum = 0;
        WriteRow biggest = null;
        foreach (var row in rows)
        {
            if (biggest == null || row.WriteSpeed > biggest.WriteSpeed) biggest = row;
            sum += Math.Round(row.WriteSpeed / scale, digits) * scale;
        }
        if (biggest == null) return;

        double want = Math.Round(target / scale, digits) * scale;
        double diff = want - sum;
        if (Math.Abs(diff) < scale * (digits == 0 ? 0.5 : 0.05)) return;
        biggest.WriteSpeed = Math.Max(0, biggest.WriteSpeed + diff);
    }

    private static bool MatchesQuery(string name, string path, string folder, string query)
    {
        if (string.IsNullOrEmpty(query)) return true;
        return (name ?? "").Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (path ?? "").Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (folder ?? "").Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static string GroupKey(string name, string folder) =>
        (name ?? "").ToLowerInvariant() + "\u0002" + (folder ?? "").ToLowerInvariant();

    /// <summary>Ключ файловой строки без склейки строк: (программа, файл).</summary>
    private readonly struct FileKey : IEquatable<FileKey>
    {
        public FileKey(string name, string path)
        {
            Name = name ?? "";
            Path = path ?? "";
        }

        public string Name { get; }
        public string Path { get; }

        public bool Equals(FileKey other) =>
            string.Equals(Name, other.Name, StringComparison.Ordinal) &&
            string.Equals(Path, other.Path, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is FileKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(StringComparer.Ordinal.GetHashCode(Name),
                             StringComparer.Ordinal.GetHashCode(Path));
    }

    /// <summary>Масштаб единицы, в которой Format.Bytes покажет это число.</summary>
    private static double DisplayScale(double value)
    {
        double n = Math.Abs(value);
        double scale = 1;
        for (int unit = 0; unit < 5 && n >= 1024.0; unit++)
        {
            n /= 1024.0;
            scale *= 1024.0;
        }
        return scale;
    }

    private WriteRow ToFileRow(FileRow source)
    {
        var key = new FileKey(source.Name, source.Path);
        if (!_fileMap.TryGetValue(key, out WriteRow row))
            row = new WriteRow(source.Name, source.Path, source.Folder, source.Exe);
        else if (!string.IsNullOrEmpty(source.Exe) &&
                 !string.Equals(row.Exe, source.Exe, StringComparison.Ordinal))
            row.Exe = source.Exe;

        row.Update(source.Written, source.Read, 0, source.WriteSpeed, source.ReadSpeed,
                   source.LastSeen, source.Path);
        row.Second = source.Path;
        row.Dim = IsDimmed(source.Name);
        return row;
    }

    private List<WriteRow> Aggregate(IEnumerable<FileRow> source, string query)
    {
        var groups = new Dictionary<(string Name, string Folder), Agg>(GroupKeyComparer.Instance);
        foreach (var row in source)
        {
            string folder = row.Folder ?? "";
            if (folder.Length == 0) continue;
            var key = (row.Name ?? "", folder);
            if (!groups.TryGetValue(key, out Agg group))
            {
                group = new Agg
                {
                    Name = row.Name ?? "",
                    Folder = folder,
                    Exe = row.Exe ?? "",
                };
                groups[key] = group;
            }
            group.Written += row.Written;
            group.Read += row.Read;
            group.WriteSpeed += row.WriteSpeed;
            group.ReadSpeed += row.ReadSpeed;
            if (row.LastSeen > group.Last) group.Last = row.LastSeen;
            group.Count++;
            if (row.Written > group.TopWritten)
            {
                group.TopWritten = row.Written;
                group.TopPath = row.Path ?? "";
            }
            if (string.IsNullOrEmpty(group.Exe)) group.Exe = row.Exe ?? "";
        }

        // Точное чтение по папкам: включает и файлы, в которые запись не шла.
        // Именно поэтому колонка «ПРОЧИТАНО» сходится с карточкой «ЧТЕНИЕ».
        foreach (var stat in _folderReads)
        {
            string folder = stat.Folder ?? "";
            if (folder.Length == 0) continue;
            var key = (stat.Name ?? "", folder);
            if (groups.TryGetValue(key, out Agg group))
            {
                group.Read = stat.Read;
                if (stat.LastSeen > group.Last) group.Last = stat.LastSeen;
                if (string.IsNullOrEmpty(group.Exe)) group.Exe = stat.Exe ?? "";
            }
            else if (MatchesQuery(stat.Name, "", folder, query))
            {
                // Папка, где была только читаемая активность: показываем её
                // отдельной строкой с нулевой записью.
                groups[key] = new Agg
                {
                    Name = stat.Name ?? "",
                    Folder = folder,
                    Exe = stat.Exe ?? "",
                    Read = stat.Read,
                    Last = stat.LastSeen,
                };
            }
        }

        var result = new List<WriteRow>(groups.Count);
        foreach (var group in groups.Values)
        {
            string key = GroupKey(group.Name, group.Folder);
            if (!_map.TryGetValue(key, out WriteRow row))
                row = new WriteRow(group.Name, "", group.Folder, group.Exe, key);
            else if (!string.IsNullOrEmpty(group.Exe) &&
                     !string.Equals(row.Exe, group.Exe, StringComparison.Ordinal))
                row.Exe = group.Exe;

            row.Update(group.Written, group.Read, group.Count, group.WriteSpeed,
                       group.ReadSpeed, group.Last, group.TopPath);
            row.Second = group.Count > 0 ? Format.Count(group.Count) : "—";
            row.Dim = row.IsSynthetic ? false : IsDimmed(row.Name);
            result.Add(row);
        }
        return result;
    }

    private int CompareRows(WriteRow a, WriteRow b)
    {
        // Служебная строка всегда последняя, независимо от направления сортировки.
        if (a.IsSynthetic != b.IsSynthetic) return a.IsSynthetic ? 1 : -1;

        int sign = _sortColumn switch
        {
            0 => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase),
            1 => _folderMode
                ? a.Count.CompareTo(b.Count)
                : string.Compare(a.Second, b.Second, StringComparison.CurrentCultureIgnoreCase),
            2 => string.Compare(a.Folder, b.Folder, StringComparison.CurrentCultureIgnoreCase),
            4 => a.Read.CompareTo(b.Read),
            5 => a.WriteSpeed.CompareTo(b.WriteSpeed),
            6 => a.LastSeen.CompareTo(b.LastSeen),
            _ => CompareByActivity(a, b),
        };
        return _sortDesc ? -sign : sign;
    }

    /// <summary>
    /// При равной записи (например, у строк «только чтение») порядок задаёт
    /// чтение — так строки не перемешиваются каждый тик и крупное чтение выше.
    /// </summary>
    private static int CompareByActivity(WriteRow a, WriteRow b)
    {
        int byWritten = a.Written.CompareTo(b.Written);
        return byWritten != 0 ? byWritten : a.Read.CompareTo(b.Read);
    }

    private void Sync(List<WriteRow> rows, bool reorder)
    {
        // Порядок и состав не менялись — строки уже обновлены на месте
        // (Aggregate/ToFileRow), двигать коллекцию не нужно.
        if (!reorder) return;

        _entering.Clear();
        var keep = new HashSet<WriteRow>(rows);

        // Убираем строки, которых больше нет в текущем срезе.
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            WriteRow item = _items[i];
            if (keep.Contains(item)) continue;
            Forget(item);
            _items.RemoveAt(i);
        }

        // Добавляем действительно новые строки; существующие уже в _items.
        foreach (var row in rows)
        {
            if (!_live.Add(row)) continue;
            _items.Add(row);
            _entering.Add(row);
            Remember(row);
        }

        // Перестановка через карту «строка → индекс»: без IndexOf в цикле,
        // поэтому тик с неизменным порядком не превращается в O(n²).
        var positions = new Dictionary<WriteRow, int>(_items.Count);
        for (int i = 0; i < _items.Count; i++) positions[_items[i]] = i;

        for (int i = 0; i < rows.Count; i++)
        {
            WriteRow row = rows[i];
            if (!positions.TryGetValue(row, out int current) || current == i) continue;

            _items.Move(current, i);

            // Обновляем сдвинувшиеся индексы — ровно те элементы, которые
            // ObservableCollection переставила вместе с Move.
            if (current > i)
            {
                for (int j = current; j > i; j--) positions[_items[j]] = j;
            }
            else
            {
                for (int j = current; j < i; j++) positions[_items[j]] = j;
            }
            positions[row] = i;
        }
    }

    private void Remember(WriteRow row)
    {
        if (_folderMode) _map[row.Key] = row;
        else _fileMap[new FileKey(row.Name, row.Path)] = row;
    }

    private void Forget(WriteRow row)
    {
        _live.Remove(row);
        if (_folderMode) _map.Remove(row.Key);
        else _fileMap.Remove(new FileKey(row.Name, row.Path));
    }

    private void UpdateCards()
    {
        // Верхняя строка и карточки берут одну и ту же сумму байтов ETW.
        double write = _hasDiskSummary ? _diskWriteSpeed : _rows.Sum(r => r.WriteSpeed);
        double read = _hasDiskSummary ? _diskReadSpeed : _rows.Sum(r => r.ReadSpeed);
        CardWrite.ShowSpeed(write);
        CardRead.ShowSpeed(read);
        CardFiles.ShowCount(_totals?.Files ?? _rows.Count);

        // Итоги берём по всему журналу: таблица показывает только топ файлов,
        // поэтому сумма её строк может быть меньше реальной. Подкачка входит
        // в те же суммы, что и в «Статистике».
        long totalWritten = _totals?.Written ?? _rows.Sum(r => r.Written);
        long totalRead = _totals?.Read ?? (_folderReads.Count > 0
            ? _folderReads.Sum(s => s.Read)
            : _rows.Sum(r => r.Read));
        CardTotals.ShowBytes(totalWritten);
        CardTotals.ShowSubBytes(totalRead, "прочитано ");
    }

    private const string FolderHint =
        "Одна строка — одна программа + одна папка: сумма по всем её файлам там " +
        "(сколько файлов — в колонке «Файлов»). Колонка «Прочитано» учитывает всё " +
        "чтение папки, включая файлы без записи, поэтому сходится с карточкой " +
        "«Чтение». Подкачка идёт отдельной строкой pagefile.sys — её пишет ядро, " +
        "без процесса.";

    private const string FileHint =
        "Каждая строка — сколько конкретная программа записала в конкретный файл " +
        "на выбранном диске. Показаны пишущие файлы и крупное чистое чтение; " +
        "полное чтение по папкам — в режиме «По папкам».";

    private const string InexactHint =
        "Без прав администратора ядро не отдаёт разбивку «процесс → файл», поэтому " +
        "побайтовый учёт недоступен. Запустите DiskPulse от имени администратора " +
        "для точного режима (ETW).";

    private int _statusCount = -1;
    private bool _statusFolderMode;
    private string _statusHint;

    private void UpdateStatus()
    {
        // Итог — сумма того же журнала, который виден в таблице.
        long total = _totals?.Written ?? _rows.Sum(r => r.Written);
        if (_exact)
        {
            StatusText.StaticText = null;
            StatusText.Mode = NumberMode.Bytes;

            int count = _folderMode ? _visible.Count : _rows.Count;
            if (_statusCount != count || _statusFolderMode != _folderMode)
            {
                _statusCount = count;
                _statusFolderMode = _folderMode;
                StatusText.Prefix = _folderMode
                    ? $"Точный учёт (ETW): {count} папок · всего записано "
                    : $"Точный учёт (ETW): {count} файлов · всего записано ";
            }

            string hint = _folderMode ? FolderHint : FileHint;
            if (!ReferenceEquals(_statusHint, hint))
            {
                _statusHint = hint;
                HintText.Text = hint;
            }
            StatusText.Value = total;
        }
        else
        {
            StatusText.StaticText = "Неточный режим: запустите от имени администратора";
            if (!ReferenceEquals(_statusHint, InexactHint))
            {
                _statusHint = InexactHint;
                HintText.Text = InexactHint;
            }
        }
    }

    /// <summary>Новая строка мягко проявляется; переиспользованные — сразу полностью видимы.</summary>
    private void Table_LoadingRow(object sender, DataGridRowEventArgs e)
    {
        if (e.Row.Item is WriteRow row && _entering.Remove(row))
        {
            e.Row.BeginAnimation(OpacityProperty, null);
            e.Row.Opacity = 0;
            var fade = new DoubleAnimation
            {
                To = 1,
                Duration = TimeSpan.FromMilliseconds(Motion.FadeMs),
                EasingFunction = Motion.EaseOut,
                FillBehavior = FillBehavior.HoldEnd,
            };
            e.Row.BeginAnimation(OpacityProperty, fade);
        }
        else
        {
            e.Row.BeginAnimation(OpacityProperty, null);
            e.Row.Opacity = 1;
        }
    }

    private void Table_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        int column = e.Column.DisplayIndex;
        if (_sortColumn == column)
        {
            _sortDesc = !_sortDesc;
        }
        else
        {
            _sortColumn = column;
            _sortDesc = column is not (0 or 1 or 2);
            if (column == 1 && _folderMode) _sortDesc = true;
        }
        foreach (var gridColumn in Table.Columns) gridColumn.SortDirection = null;
        e.Column.SortDirection = _sortDesc
            ? ListSortDirection.Descending : ListSortDirection.Ascending;
        Apply();
    }

    private WriteRow SelectedRow()
    {
        if (Table.SelectedItem is WriteRow row) return row;
        return null;
    }

    private string SelectedPath()
    {
        WriteRow row = SelectedRow();
        if (row == null || row.IsSynthetic) return "";
        return _folderMode ? row.Folder : row.Path;
    }

    private void Table_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        WriteRow row = SelectedRow();
        if (row == null) return;
        if (row.IsSynthetic)
        {
            PathText.Text = "Система и кэш: служебный обмен диска, который нельзя привязать " +
                            "к конкретному процессу или файлу — кэш, метаданные, подкачка, " +
                            "файлы без известного пути.";
            return;
        }
        if (_folderMode)
        {
            string files = row.Count > 0 ? $"файлов: {row.Count}" : "только чтение";
            string top = string.IsNullOrEmpty(row.TopPath) ? "—" : row.TopPath;
            PathText.Text = $"Папка: {row.Folder}  ({files})\n" +
                            $"Крупнейший файл: {top}";
        }
        else
        {
            PathText.Text = $"Файл: {row.Path}\nПапка: {row.Folder}";
        }
    }

    private void Table_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        OpenSelected();
    }

    private void OpenSelected_Click(object sender, RoutedEventArgs e) => OpenSelected();

    private void OpenSelected()
    {
        WriteRow row = SelectedRow();
        if (row == null || row.IsSynthetic) return;
        if (_folderMode) Reveal(row.Folder);
        else Reveal(row.Path);
    }

    public static void Reveal(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "—") return;
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true,
                });
            }
            else if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            else
            {
                string parent = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                    Process.Start(new ProcessStartInfo(parent) { UseShellExecute = true });
            }
        }
        catch { }
    }

    private void ShowFolderFiles_Click(object sender, RoutedEventArgs e)
    {
        WriteRow row = SelectedRow();
        if (row == null || row.IsSynthetic || !_folderMode) return;
        SearchBox.Text = row.Folder;
        GroupCombo.SelectedIndex = 1;
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        string path = SelectedPath();
        if (string.IsNullOrEmpty(path)) return;
        try { Clipboard.SetText(path); } catch { }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => _save?.Invoke();

    private void OpenDocument_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string target = File.Exists(SettingsStore.StatsFile)
                ? SettingsStore.StatsFile : SettingsStore.DataDir;
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch { }
    }
}
