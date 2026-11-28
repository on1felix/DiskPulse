using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DiskPulse;

public partial class StatsPage : UserControl
{
    private readonly Action _save;
    private readonly ObservableCollection<AppRow> _apps = new();
    private readonly Dictionary<string, AppRow> _appMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<PlaceRow> _places = new();
    private readonly ObservableCollection<SessionRow> _sessions = new();
    private readonly ObservableCollection<DetailRow> _details = new();

    private Dictionary<string, List<PlaceRow>> _placesMap = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _order = new();
    private HashSet<string> _alive = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _sessionStart = DateTime.Now;
    private long _totalWritten;
    private (DateTime Stamp, long Size)? _historySignature;

    // Сортировка таблицы программ: 0 — имя, 1 — записано, 2 — прочитано,
    // 3 — путь. Сравниваем настоящие байты, а не отформатированные строки,
    // поэтому «1,2 ГБ» больше «900 МБ», как и должно быть.
    private int _sortColumn = 1;
    private bool _sortDesc = true;

    public StatsPage(Action save)
    {
        InitializeComponent();
        _save = save;
        AppsTable.ItemsSource = _apps;
        PlacesTable.ItemsSource = _places;
        SessionsTable.ItemsSource = _sessions;
        DetailTable.ItemsSource = _details;
        UpdateSortGlyphs();
    }

    public void UpdateData(Dictionary<string, SessionStat> stats, DateTime sessionStart,
                           Dictionary<string, List<PlaceRow>> places)
    {
        _sessionStart = sessionStart;
        if (places != null) _placesMap = places;

        double minutes = Math.Max(0, (DateTime.Now - sessionStart).TotalMinutes);
        _totalWritten = stats.Values.Sum(s => s.Written);
        SessionText.Prefix = $"Сессия: {minutes:0} мин · всего записано ";
        SessionText.Mode = NumberMode.Bytes;
        SessionText.Value = _totalWritten;

        List<string> desired = OrderNames(stats);

        // Обычный тик без изменения порядка: не двигаем коллекцию и не
        // запускаем FLIP-анимацию — только обновляем числа в строках.
        bool reorder = NeedsReorder(desired);
        DataGridMotion.Snapshot snapshot = reorder ? DataGridMotion.Capture(AppsTable) : null;

        var keep = new HashSet<string>(desired, StringComparer.OrdinalIgnoreCase);
        for (int i = _apps.Count - 1; i >= 0; i--)
        {
            if (keep.Contains(_apps[i].Name)) continue;
            _appMap.Remove(_apps[i].Name);
            _apps.RemoveAt(i);
        }

        foreach (string name in desired)
        {
            SessionStat stat = stats[name];
            if (!_appMap.TryGetValue(name, out AppRow row))
            {
                row = new AppRow(name, stat.Exe);
                _appMap[name] = row;
                _apps.Add(row);
            }
            row.Exe = stat.Exe;
            row.Written = stat.Written;
            row.Read = stat.Read;
            row.Dim = IsDimmed(name);
        }

        _order = desired;

        if (reorder)
        {
            var ordered = new List<AppRow>(desired.Count);
            foreach (string name in desired)
                if (_appMap.TryGetValue(name, out AppRow row)) ordered.Add(row);
            ReorderRows(ordered);
            DataGridMotion.Play(AppsTable, snapshot, Motion.RowMs);
        }

        RefreshPlaces();
    }

    /// <summary>Нужно ли переставлять строки: новый состав или другой порядок.</summary>
    private bool NeedsReorder(List<string> desired)
    {
        if (_apps.Count != desired.Count) return true;
        for (int i = 0; i < desired.Count; i++)
        {
            if (!_appMap.TryGetValue(desired[i], out AppRow row)) return true;
            if (!ReferenceEquals(_apps[i], row)) return true;
        }
        return false;
    }

    /// <summary>Перестановка через карту позиций — без IndexOf в цикле.</summary>
    private void ReorderRows(List<AppRow> order)
    {
        var positions = new Dictionary<AppRow, int>(_apps.Count);
        for (int i = 0; i < _apps.Count; i++) positions[_apps[i]] = i;

        for (int i = 0; i < order.Count; i++)
        {
            AppRow row = order[i];
            if (!positions.TryGetValue(row, out int current) || current == i) continue;

            _apps.Move(current, i);
            if (current > i)
            {
                for (int j = current; j > i; j--) positions[_apps[j]] = j;
            }
            else
            {
                for (int j = current; j < i; j++) positions[_apps[j]] = j;
            }
            positions[row] = i;
        }
    }

    public void SetDim(HashSet<string> alive)
    {
        if (alive == null) return;
        if (_alive.SetEquals(alive)) return;
        _alive = new HashSet<string>(alive, StringComparer.OrdinalIgnoreCase);
        foreach (var row in _apps) row.Dim = IsDimmed(row.Name);
    }

    private bool IsDimmed(string name)
    {
        if (string.IsNullOrEmpty(name) || _alive.Count == 0) return false;
        if (name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase)) return false;
        return !_alive.Contains(name);
    }

    private void AppsTable_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshPlaces();

    // ------------------------------------------------------------ сортировка
    private void AppsTable_Sorting(object sender, DataGridSortingEventArgs e)
    {
        // Своя сортировка: стандартная сравнивает WrittenText/ReadText как
        // текст, из-за чего «9,9 МБ» оказывается выше «1,2 ГБ».
        e.Handled = true;

        int column = AppsTable.Columns.IndexOf(e.Column);
        if (column < 0) return;

        if (_sortColumn == column)
        {
            _sortDesc = !_sortDesc;
        }
        else
        {
            _sortColumn = column;
            // Числа удобнее сразу по убыванию, текст — по возрастанию.
            _sortDesc = column is 1 or 2;
        }

        ApplySort();
        UpdateSortGlyphs();
    }

    private void ApplySort()
    {
        var sorted = _apps.ToList();
        Comparison<AppRow> compare = _sortColumn switch
        {
            0 => (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase),
            2 => (a, b) => a.Read.CompareTo(b.Read),
            3 => (a, b) => string.Compare(a.Exe, b.Exe, StringComparison.CurrentCultureIgnoreCase),
            _ => (a, b) => a.Written.CompareTo(b.Written),
        };
        sorted.Sort((a, b) => _sortDesc ? compare(b, a) : compare(a, b));
        ReorderRows(sorted);

        // Видимый порядок — он же порядок для выбора первой программы.
        _order = sorted.Select(r => r.Name).ToList();
    }

    private List<string> OrderNames(Dictionary<string, SessionStat> stats)
    {
        var items = stats.ToList();
        Comparison<KeyValuePair<string, SessionStat>> compare = _sortColumn switch
        {
            0 => (a, b) => string.Compare(a.Key, b.Key, StringComparison.CurrentCultureIgnoreCase),
            2 => (a, b) => a.Value.Read.CompareTo(b.Value.Read),
            3 => (a, b) => string.Compare(a.Value.Exe, b.Value.Exe, StringComparison.CurrentCultureIgnoreCase),
            _ => (a, b) => a.Value.Written.CompareTo(b.Value.Written),
        };
        items.Sort((a, b) => _sortDesc ? compare(b, a) : compare(a, b));
        return items.Select(kv => kv.Key).ToList();
    }

    private void UpdateSortGlyphs()
    {
        for (int i = 0; i < AppsTable.Columns.Count; i++)
        {
            AppsTable.Columns[i].SortDirection = i == _sortColumn
                ? (_sortDesc ? ListSortDirection.Descending : ListSortDirection.Ascending)
                : null;
        }
    }

    private void RefreshPlaces()
    {
        string name = null;
        if (AppsTable.SelectedItem is AppRow selected) name = selected.Name;
        if (name == null && _order.Count > 0) name = _order[0];

        _places.Clear();
        if (name == null) return;
        if (_placesMap.TryGetValue(name, out var rows))
            foreach (var row in rows) _places.Add(row);
    }

    // ------------------------------------------------------------- история
    public void RefreshHistory(bool force = false)
    {
        var signature = ReadSignature();
        if (!force && signature == _historySignature) return;
        _historySignature = signature;

        var records = StatsStore.LoadSessions();
        _sessions.Clear();
        foreach (var record in records) _sessions.Add(new SessionRow(record));

        if (_sessions.Count > 0 && SessionsTable.SelectedIndex < 0)
            SessionsTable.SelectedIndex = 0;
        ShowSelectedDetail();
    }

    private static (DateTime Stamp, long Size)? ReadSignature()
    {
        try
        {
            var info = new FileInfo(SettingsStore.SessionsFile);
            if (!info.Exists) return null;
            return (info.LastWriteTimeUtc, info.Length);
        }
        catch { return null; }
    }

    private void SessionsTable_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ShowSelectedDetail();

    private void ShowSelectedDetail()
    {
        List<SessionApp> apps = null;
        if (SessionsTable.SelectedItem is SessionRow row)
            apps = row.Record.Apps;
        else if (_sessions.Count > 0)
            apps = _sessions[0].Record.Apps;

        _details.Clear();
        if (apps == null) return;
        foreach (var app in apps) _details.Add(new DetailRow(app));
    }

    private void DetailTable_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DetailTable.SelectedItem is not DetailRow row) return;
        int column = DetailTable.CurrentColumn?.DisplayIndex ?? 3;
        WriteLogPage.Reveal(column == 4 ? row.FirstPlace : row.Exe);
    }

    private void AppsTable_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (AppsTable.SelectedItem is AppRow row) WriteLogPage.Reveal(row.Exe);
    }

    private void PlacesTable_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (PlacesTable.SelectedItem is PlaceRow row) WriteLogPage.Reveal(row.Folder);
    }

    private void Save_Click(object sender, RoutedEventArgs e) => _save?.Invoke();

    private void RefreshHistory_Click(object sender, RoutedEventArgs e) => RefreshHistory(true);

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(
            "Удалить всю историю предыдущих сессий?",
            "DiskPulse", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (result != MessageBoxResult.Yes) return;

        try
        {
            if (File.Exists(SettingsStore.SessionsFile)) File.Delete(SettingsStore.SessionsFile);
        }
        catch { }
        RefreshHistory(true);
    }

    private void OpenDocument_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string target = File.Exists(SettingsStore.StatsFile)
                ? SettingsStore.StatsFile : SettingsStore.DataDir;
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch { }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(SettingsStore.DataDir) { UseShellExecute = true });
        }
        catch { }
    }
}
