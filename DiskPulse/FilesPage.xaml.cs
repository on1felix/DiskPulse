using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;

namespace DiskPulse;

public partial class FilesPage : UserControl
{
    private readonly Settings _settings;
    private readonly FileActivityMonitor _monitor;
    private readonly Action<string> _onDriveChanged;
    private readonly ObservableCollection<EventRow> _folders = new();
    private readonly ObservableCollection<EventRow> _files = new();
    private bool _syncing;
    private bool _ready;

    public FilesPage(Settings settings, FileActivityMonitor monitor, Action<string> onDriveChanged)
    {
        InitializeComponent();
        _settings = settings;
        _monitor = monitor;
        _onDriveChanged = onDriveChanged;

        FoldersTable.ItemsSource = _folders;
        FilesTable.ItemsSource = _files;

        RefreshDrives();
        SetDrive(settings.WatchDrive);
        _ready = true;
        Refresh();
    }

    public event Action TabChanged;

    public void RefreshDrives()
    {
        object selected = DriveCombo.SelectedItem;
        _syncing = true;
        try
        {
            DriveCombo.Items.Clear();
            foreach (string drive in DiskInfo.ListDrives()) DriveCombo.Items.Add(drive);
            if (selected is string text && DriveCombo.Items.Contains(text))
                DriveCombo.SelectedItem = text;
        }
        finally { _syncing = false; }
    }

    public void SetDrive(string drive)
    {
        _syncing = true;
        try
        {
            if (!DriveCombo.Items.Contains(drive)) DriveCombo.Items.Add(drive);
            DriveCombo.SelectedItem = drive;
        }
        finally { _syncing = false; }
    }

    private void DriveCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _syncing) return;
        if (DriveCombo.SelectedItem is string drive) _onDriveChanged?.Invoke(drive);
    }

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, Tabs)) TabChanged?.Invoke();
    }

    public void Refresh()
    {
        if (!_settings.WatchEnabled)
        {
            StatusText.Text = "Наблюдение отключено в настройках";
            CardWatch.ShowText("ВЫКЛЮЧЕНО");
            return;
        }

        if (!string.IsNullOrEmpty(_monitor.Error))
        {
            StatusText.Text = _monitor.Error;
            CardWatch.ShowText("ОШИБКА");
        }
        else
        {
            StatusText.Text = $"Наблюдение активно: {_monitor.CurrentPath ?? "—"}";
            CardWatch.ShowText("АКТИВНО");
        }

        var (files, folders, total) = _monitor.Snapshot();
        CardEvents.ShowCount(total);
        CardPaths.ShowCount(_monitor.PathCount);
        Sync(_folders, folders);
        Sync(_files, files);
    }

    private static void Sync(ObservableCollection<EventRow> target, List<EventRow> fresh)
    {
        target.Clear();
        foreach (var row in fresh) target.Add(row);
    }

    private void FoldersTable_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (FoldersTable.SelectedItem is EventRow row) WriteLogPage.Reveal(row.Path);
    }

    private void FilesTable_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (FilesTable.SelectedItem is EventRow row) WriteLogPage.Reveal(row.Path);
    }
}
