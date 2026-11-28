using System.Windows;
using System.Windows.Controls;

namespace DiskPulse;

public partial class SettingsPage : UserControl
{
    private readonly Settings _settings;
    private readonly Action<string> _changed;
    private bool _ready;
    private bool _syncingDrive;

    public SettingsPage(Settings settings, Action<string> changed)
    {
        InitializeComponent();
        _settings = settings;
        _changed = changed;

        IntervalBox.Minimum = 0.3;
        IntervalBox.Maximum = 10;
        IntervalBox.Step = 0.5;
        IntervalBox.Format = "0.0";
        IntervalBox.Suffix = " сек";

        FilesIntervalBox.Minimum = 0.5;
        FilesIntervalBox.Maximum = 60;
        FilesIntervalBox.Step = 0.5;
        FilesIntervalBox.Format = "0.0";
        FilesIntervalBox.Suffix = " сек";

        EconomyBox.Minimum = 2;
        EconomyBox.Maximum = 30;
        EconomyBox.Step = 1;
        EconomyBox.Format = "0";
        EconomyBox.Suffix = " ×";

        AutosaveBox.Minimum = 0;
        AutosaveBox.Maximum = 240;
        AutosaveBox.Step = 5;
        AutosaveBox.Format = "0";
        AutosaveBox.Suffix = " мин";
        AutosaveBox.SpecialZero = "только при выходе";

        LoadDrives();
        Apply();

        IntervalBox.ValueChanged += v => Set("update_interval", v);
        FilesIntervalBox.ValueChanged += v => Set("files_update_interval", v);
        EconomyBox.ValueChanged += v => Set("economy_multiplier", (int)Math.Round(v));
        AutosaveBox.ValueChanged += v => Set("autosave_minutes", (int)Math.Round(v));

        TrayCheck.Checked += (_, _) => Set("close_to_tray", true);
        TrayCheck.Unchecked += (_, _) => Set("close_to_tray", false);
        MinimizedCheck.Checked += (_, _) => Set("start_minimized", true);
        MinimizedCheck.Unchecked += (_, _) => Set("start_minimized", false);
        EconomyCheck.Checked += (_, _) => Set("economy_mode", true);
        EconomyCheck.Unchecked += (_, _) => Set("economy_mode", false);

        AutostartCheck.Checked += (_, _) => ToggleAutostart(true);
        AutostartCheck.Unchecked += (_, _) => ToggleAutostart(false);
        WatchCheck.Checked += (_, _) => Set("watch_enabled", true);
        WatchCheck.Unchecked += (_, _) => Set("watch_enabled", false);

        _ready = true;
    }

    private void LoadDrives()
    {
        _syncingDrive = true;
        try
        {
            DriveCombo.Items.Clear();
            foreach (string drive in DiskInfo.ListDrives()) DriveCombo.Items.Add(drive);
            if (!DriveCombo.Items.Contains(_settings.WatchDrive))
                DriveCombo.Items.Add(_settings.WatchDrive);
            DriveCombo.SelectedItem = _settings.WatchDrive;
        }
        finally { _syncingDrive = false; }
    }

    private void Apply()
    {
        IntervalBox.SetSilent(_settings.UpdateInterval);
        FilesIntervalBox.SetSilent(_settings.FilesUpdateInterval);
        EconomyBox.SetSilent(_settings.EconomyMultiplier);
        AutosaveBox.SetSilent(_settings.AutosaveMinutes);
        TrayCheck.IsChecked = _settings.CloseToTray;
        MinimizedCheck.IsChecked = _settings.StartMinimized;
        AutostartCheck.IsChecked = _settings.Autostart;
        EconomyCheck.IsChecked = _settings.EconomyMode;
        WatchCheck.IsChecked = _settings.WatchEnabled;
    }

    public void SetDrive(string drive)
    {
        _syncingDrive = true;
        try
        {
            if (!DriveCombo.Items.Contains(drive)) DriveCombo.Items.Add(drive);
            DriveCombo.SelectedItem = drive;
        }
        finally { _syncingDrive = false; }
    }

    private void DriveCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _syncingDrive) return;
        if (DriveCombo.SelectedItem is not string drive) return;
        drive = DiskInfo.NormalizeDrive(drive);
        if (_settings.WatchDrive == drive) return;
        _settings.WatchDrive = drive;
        SettingsStore.Save(_settings);
        _changed?.Invoke("watch_drive");
    }

    private void Set(string key, object value)
    {
        if (!_ready) return;
        switch (key)
        {
            case "update_interval": _settings.UpdateInterval = (double)value; break;
            case "files_update_interval": _settings.FilesUpdateInterval = (double)value; break;
            case "economy_multiplier": _settings.EconomyMultiplier = (int)value; break;
            case "autosave_minutes": _settings.AutosaveMinutes = (int)value; break;
            case "close_to_tray": _settings.CloseToTray = (bool)value; break;
            case "start_minimized": _settings.StartMinimized = (bool)value; break;
            case "economy_mode": _settings.EconomyMode = (bool)value; break;
            case "watch_enabled": _settings.WatchEnabled = (bool)value; break;
            case "autostart": _settings.Autostart = (bool)value; break;
        }
        SettingsStore.Save(_settings);
        // «Стартовать свёрнутым» влияет на запись автозапуска — обновляем её сразу.
        if (key == "start_minimized" && _settings.Autostart)
            DiskInfo.SetAutostart(true, _settings.StartMinimized);
        _changed?.Invoke(key);
    }

    private void ToggleAutostart(bool enabled)
    {
        if (!_ready) return;
        if (DiskInfo.SetAutostart(enabled, _settings.StartMinimized))
        {
            Set("autostart", enabled);
            return;
        }

        MessageBox.Show("Не удалось изменить настройку автозапуска.",
            "DiskPulse", MessageBoxButton.OK, MessageBoxImage.Warning);
        _ready = false;
        AutostartCheck.IsChecked = !enabled;
        _ready = true;
    }
}
