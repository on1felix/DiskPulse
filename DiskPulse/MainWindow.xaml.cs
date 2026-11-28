using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace DiskPulse;

public partial class MainWindow : Window
{
    private readonly Settings _settings;
    private readonly ProcessMonitor _monitor;
    private readonly FileActivityMonitor _fs;
    private readonly WriteLogPage _writePage;
    private readonly FilesPage _filesPage;
    private readonly StatsPage _statsPage;
    private readonly SettingsPage _settingsPage;
    private readonly DispatcherTimer _slowTimer = new();
    private readonly DispatcherTimer _autosaveTimer = new();
    private readonly DispatcherTimer _clockTimer = new();
    private readonly Forms.NotifyIcon _tray;

    /// <summary>Нужны ли строки журнала прямо сейчас: вкладка «Запись» видима и окно не свёрнуто.</summary>
    private bool WantsWriteRows =>
        IsVisible && WindowState != WindowState.Minimized && _pageIndex == 0;

    private bool _statsSaved;
    private bool _shuttingDown;
    private bool _trayMessageShown;
    private bool _aliveBusy;
    private WriteSnapshot _pendingWrite;
    private int _writeScheduled;
    private DateTime _lastSaveAt = DateTime.MinValue;
    private (long Written, long Read) _lastSaveTotals;
    private HashSet<string> _alive = new(StringComparer.OrdinalIgnoreCase);
    private int _pageIndex;

    // Скругление окна: нативная настройка DWM (Windows 11) + клип содержимого.
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmcpRound = 2;
    private const double FrameRadius = 8;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute,
                                                    ref int value, int size);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int preference = DwmcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference,
                                  ref preference, sizeof(int));
        }
        catch { }
        UpdateFrameShape();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateFrameShape();
    }

    /// <summary>Скругляет рамку и содержимое; в развёрнутом окне углы прямые.</summary>
    private void UpdateFrameShape()
    {
        if (WindowFrame == null || RootGrid == null) return;
        bool maximized = WindowState == WindowState.Maximized;
        WindowFrame.CornerRadius = new CornerRadius(maximized ? 0 : FrameRadius);
        WindowFrame.BorderThickness = new Thickness(maximized ? 0 : 1);

        if (maximized || RootGrid.ActualWidth <= 0 || RootGrid.ActualHeight <= 0)
        {
            RootGrid.Clip = null;
            return;
        }
        double radius = Math.Max(0, FrameRadius - 1);
        RootGrid.Clip = new RectangleGeometry(
            new Rect(0, 0, RootGrid.ActualWidth, RootGrid.ActualHeight),
            radius, radius);
    }

    public MainWindow(Settings settings)
    {
        InitializeComponent();
        _settings = settings;
        Motion.Configure(settings.UpdateInterval);
        Motion.Visible = true;

        int[] size = settings.WindowSize;
        if (size != null && size.Length >= 2)
        {
            Width = Math.Max(MinWidth, size[0]);
            Height = Math.Max(MinHeight, size[1]);
        }

        _monitor = new ProcessMonitor(settings);
        _fs = new FileActivityMonitor();

        _writePage = new WriteLogPage(settings, OnDriveChanged, SaveStatsClicked);
        _filesPage = new FilesPage(settings, _fs, OnDriveChanged);
        _statsPage = new StatsPage(SaveStatsClicked);
        _settingsPage = new SettingsPage(settings, OnSettingsChanged);

        PageHost.Children.Add(_writePage);
        PageHost.Children.Add(_filesPage);
        PageHost.Children.Add(_statsPage);
        PageHost.Children.Add(_settingsPage);

        _monitor.SummaryUpdated += OnSummary;
        _monitor.WriteLogUpdated += OnWriteLog;

        if (settings.WatchEnabled)
            _fs.Start(settings.WatchDrive);

        _monitor.Start();

        _slowTimer.Interval = TimeSpan.FromSeconds(Math.Max(0.5, settings.FilesUpdateInterval));
        _slowTimer.Tick += (_, _) => SlowRefresh();
        _slowTimer.Start();

        RestartAutosave();

        _clockTimer.Interval = TimeSpan.FromSeconds(1);
        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();
        UpdateClock();

        _tray = BuildTray();
        ShowPage(0);
        EtwState.Text = _monitor.Etw.IsAdmin ? "ETW: ТОЧНЫЙ" : "ETW: ОБЗОР";
        ModeText.Text = _monitor.Etw.IsAdmin ? "РЕЖИМ: ETW · ТОЧНЫЙ" : "РЕЖИМ: ОБЗОР";

        Loaded += (_, _) => MoveTabIndicator(false);
        IsVisibleChanged += (_, _) =>
        {
            Motion.Visible = IsVisible;
            _monitor.NeedWriteRows = WantsWriteRows;
            if (IsVisible) MoveTabIndicator(false);
        };
    }

    // ------------------------------------------------------------------ трей
    private Forms.NotifyIcon BuildTray()
    {
        var tray = new Forms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "DiskPulse",
            Visible = true,
        };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Показать окно", null, (_, _) => ShowFromTray());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitFromTray());
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => ShowFromTray();
        return tray;
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var stream = Application.GetResourceStream(
                new Uri("pack://application:,,,/app.ico"))?.Stream;
            if (stream != null) return new System.Drawing.Icon(stream);
        }
        catch { }
        try
        {
            string exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe)) return System.Drawing.Icon.ExtractAssociatedIcon(exe);
        }
        catch { }
        return System.Drawing.SystemIcons.Application;
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private void ExitFromTray()
    {
        _shuttingDown = true;
        Shutdown();
        Close();
        Application.Current.Shutdown();
    }

    // ------------------------------------------------------------- обработчики
    private void OnSummary(DiskSummary summary)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_shuttingDown) return;
            _writePage.SetDiskSummary(summary);
            LiveWrite.Value = summary.WriteSpeed;
            LiveRead.Value = summary.ReadSpeed;

            string mode = summary.Exact ? "РЕЖИМ: ETW · ТОЧНЫЙ" : "РЕЖИМ: ОБЗОР";
            if (ModeText.Text != mode) ModeText.Text = mode;
            string etw = summary.Exact ? "ETW: ТОЧНЫЙ" : "ETW: ОБЗОР";
            if (EtwState.Text != etw) EtwState.Text = etw;
            try
            {
                _tray.Text = $"DiskPulse\nЗапись: {Format.Speed(summary.WriteSpeed)}\n" +
                             $"Чтение: {Format.Speed(summary.ReadSpeed)}";
            }
            catch { }

            double ratio = summary.WriteSpeed <= 0
                ? 0
                : Math.Clamp(Math.Log10(1 + summary.WriteSpeed / (1024.0 * 1024.0)) /
                             Math.Log10(1025), 0, 1);
            if (Motion.Active)
                Motion.Animate(ActivityScale, ScaleTransform.ScaleXProperty, ratio, Motion.ActivityMs);
            else
            {
                ActivityScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                ActivityScale.ScaleX = ratio;
            }
        });
    }

    private void OnWriteLog(WriteSnapshot snapshot)
    {
        if (snapshot == null) return;

        // Держим только последний снимок: если UI не успевает, старые кадры
        // не копятся в очереди диспетчера, а просто заменяются новым.
        Interlocked.Exchange(ref _pendingWrite, snapshot);
        if (Interlocked.Exchange(ref _writeScheduled, 1) == 1) return;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(FlushWriteLog));
    }

    private void FlushWriteLog()
    {
        Interlocked.Exchange(ref _writeScheduled, 0);
        WriteSnapshot snapshot = Interlocked.Exchange(ref _pendingWrite, null);
        if (snapshot == null || _shuttingDown) return;
        if (!IsVisible || _pageIndex != 0) return;

        _writePage.UpdateData(snapshot.Rows, snapshot.Exact,
                              snapshot.FolderReads, snapshot.Totals);
    }

    private async void SlowRefresh()
    {
        _slowTimer.Interval = TimeSpan.FromSeconds(Math.Max(0.5, _settings.FilesUpdateInterval));

        _monitor.Hidden = !IsVisible;
        _monitor.NeedWriteRows = WantsWriteRows;
        Motion.Visible = IsVisible;

        if (!IsVisible) return;

        if (!_aliveBusy)
        {
            _aliveBusy = true;
            try
            {
                _alive = await Task.Run(DiskInfo.AliveNames);
            }
            catch { }
            finally { _aliveBusy = false; }
        }

        try
        {
            switch (_pageIndex)
            {
                case 0:
                    _writePage.SetDim(_alive);
                    break;
                case 1:
                    _filesPage.Refresh();
                    break;
                case 2:
                    _statsPage.UpdateData(_monitor.GetStatsSnapshot(_settings.WatchDrive),
                                          _monitor.SessionStart, _monitor.GetAppPlaces());
                    _statsPage.SetDim(_alive);
                    _statsPage.RefreshHistory();
                    break;
            }
        }
        catch { }
    }

    private void OnDriveChanged(string drive)
    {
        drive = DiskInfo.NormalizeDrive(drive);
        if (string.IsNullOrEmpty(drive)) return;

        bool changed = _settings.WatchDrive != drive;
        _settings.WatchDrive = drive;
        SettingsStore.Save(_settings);

        if (_settings.WatchEnabled) _fs.Start(drive);

        _writePage.SetDrive(drive);
        _filesPage.SetDrive(drive);
        _settingsPage.SetDrive(drive);

        if (changed)
        {
            RefreshWritePage(drive);
            _filesPage.Refresh();
        }
    }

    private void OnSettingsChanged(string key)
    {
        switch (key)
        {
            case "autosave_minutes":
                RestartAutosave();
                break;
            case "files_update_interval":
                _slowTimer.Interval = TimeSpan.FromSeconds(
                    Math.Max(0.5, _settings.FilesUpdateInterval));
                break;
            case "update_interval":
                Motion.Configure(_settings.UpdateInterval);
                break;
            case "watch_enabled":
                if (_settings.WatchEnabled) _fs.Start(_settings.WatchDrive);
                else _fs.Stop();
                _filesPage.Refresh();
                break;
            case "watch_drive":
                OnDriveChanged(_settings.WatchDrive);
                break;
        }
    }

    private void RestartAutosave()
    {
        _autosaveTimer.Stop();
        int minutes = Math.Max(0, _settings.AutosaveMinutes);
        if (minutes <= 0) return;
        _autosaveTimer.Interval = TimeSpan.FromMinutes(minutes);
        _autosaveTimer.Tick -= AutosaveTick;
        _autosaveTimer.Tick += AutosaveTick;
        _autosaveTimer.Start();
    }

    private void AutosaveTick(object sender, EventArgs e)
    {
        RestartAutosave();
        SaveStats("autosave", false);
    }

    /// <summary>
    /// Обновляет журнал «Запись» вместе с полными итогами по диску.
    /// Таблица показывает только топ файлов, а карточки — всю сумму.
    /// </summary>
    private void RefreshWritePage(string drive)
    {
        WriteSnapshot snapshot = _monitor.GetWriteSnapshot(drive, 5000);
        _writePage.UpdateData(snapshot.Rows, snapshot.Exact,
                              snapshot.FolderReads, snapshot.Totals);
    }

    private void SaveStatsClicked()
    {
        string path = SaveStats("manual", true);
        if (path != null)
            MessageBox.Show($"Статистика сохранена:\n{path}", "DiskPulse",
                MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private string SaveStats(string reason, bool refreshUi)
    {
        // Тот же источник, что и страница «Запись»: журнал выбранного диска
        // вместе с подкачкой. Итоги в сохранённой сессии сходятся с карточкой.
        var stats = _monitor.GetStatsSnapshot(_settings.WatchDrive);
        var snapshot = _monitor.GetWriteSnapshot(_settings.WatchDrive, 5000);
        var totals = snapshot.Totals;
        long totalWritten = totals.Written;
        long totalRead = totals.Read;

        var places = _monitor.GetAppPlaces();
        string path = StatsStore.Save(reason, _monitor.SessionStart, stats, snapshot.Rows, places,
                                      _settings.WatchDrive, totals);
        if (path != null)
        {
            _lastSaveAt = DateTime.UtcNow;
            _lastSaveTotals = (totalWritten, totalRead);
            if (refreshUi)
            {
                try { _statsPage.RefreshHistory(true); } catch { }
            }
        }
        return path;
    }

    private void UpdateClock()
    {
        SessionClock.Text = "СЕССИЯ " +
            Format.Duration((DateTime.Now - _monitor.SessionStart).TotalSeconds);
    }

    /// <summary>Аварийный сейв без остановки мониторинга (завершение Windows, краш).</summary>
    public void SaveSnapshot(string reason)
    {
        try { SaveStats(reason, false); } catch { }
    }

    // ------------------------------------------------------------- навигация
    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (_writePage == null) return;
        int index = ReferenceEquals(sender, TabFiles) ? 1
            : ReferenceEquals(sender, TabStats) ? 2
            : ReferenceEquals(sender, TabSettings) ? 3
            : 0;
        ShowPage(index);
        MoveTabIndicator();
    }

    private void ShowPage(int index)
    {
        _pageIndex = index;
        _monitor.NeedWriteRows = WantsWriteRows;
        _writePage.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        _filesPage.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        _statsPage.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        _settingsPage.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;

        if (IsLoaded && Motion.Active)
        {
            FrameworkElement page = index switch
            {
                1 => _filesPage,
                2 => _statsPage,
                3 => _settingsPage,
                _ => _writePage,
            };
            AnimatePage(page);
        }

        if (index == 0)
        {
            RefreshWritePage(_settings.WatchDrive);
            _writePage.SetDim(_alive);
        }
        else if (index == 1)
        {
            _filesPage.Refresh();
        }
        else if (index == 2)
        {
            _statsPage.UpdateData(_monitor.GetStatsSnapshot(_settings.WatchDrive),
                                  _monitor.SessionStart,
                                  _monitor.GetAppPlaces());
            _statsPage.SetDim(_alive);
            _statsPage.RefreshHistory(true);
        }
    }

    /// <summary>Лёгкий fade + сдвиг при смене страницы.</summary>
    private static void AnimatePage(FrameworkElement page)
    {
        if (page == null) return;
        page.BeginAnimation(OpacityProperty, null);
        page.Opacity = 0;

        if (page.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            page.RenderTransform = transform;
        }
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        transform.X = 10;

        var fade = new DoubleAnimation(1, TimeSpan.FromMilliseconds(Motion.PageMs))
        {
            EasingFunction = Motion.EaseOut,
            FillBehavior = FillBehavior.HoldEnd,
        };
        var slide = new DoubleAnimation(0, TimeSpan.FromMilliseconds(Motion.PageMs))
        {
            EasingFunction = Motion.EaseOut,
            FillBehavior = FillBehavior.HoldEnd,
        };
        page.BeginAnimation(OpacityProperty, fade);
        transform.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    /// <summary>Подчёркивание плавно переезжает под выбранную вкладку.</summary>
    private void MoveTabIndicator(bool animate = true)
    {
        RadioButton tab = _pageIndex switch
        {
            1 => TabFiles,
            2 => TabStats,
            3 => TabSettings,
            _ => TabWrite,
        };
        if (tab == null || TabBar == null || TabIndicator == null) return;

        try
        {
            Point point = tab.TransformToAncestor(TabBar).Transform(new Point(0, 0));
            double width = tab.ActualWidth;
            double left = point.X;

            double fromWidth = TabIndicator.Width;
            double fromLeft = Canvas.GetLeft(TabIndicator);
            if (double.IsNaN(fromLeft)) fromLeft = 0;

            TabIndicator.BeginAnimation(FrameworkElement.WidthProperty, null);
            TabIndicator.BeginAnimation(Canvas.LeftProperty, null);
            TabIndicator.Width = fromWidth;
            Canvas.SetLeft(TabIndicator, fromLeft);

            if (!animate || !Motion.Active)
            {
                TabIndicator.Width = width;
                Canvas.SetLeft(TabIndicator, left);
                return;
            }

            var widthAnimation = new DoubleAnimation(width,
                TimeSpan.FromMilliseconds(Motion.PageMs))
            {
                EasingFunction = Motion.EaseOut,
                FillBehavior = FillBehavior.HoldEnd,
            };
            var leftAnimation = new DoubleAnimation(left,
                TimeSpan.FromMilliseconds(Motion.PageMs))
            {
                EasingFunction = Motion.EaseOut,
                FillBehavior = FillBehavior.HoldEnd,
            };
            TabIndicator.BeginAnimation(FrameworkElement.WidthProperty, widthAnimation);
            TabIndicator.BeginAnimation(Canvas.LeftProperty, leftAnimation);
        }
        catch { }
    }

    // ------------------------------------------------------------- заголовок
    private void MinButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaxButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal : WindowState.Maximized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        UpdateFrameShape();
        if (_monitor != null) _monitor.NeedWriteRows = WantsWriteRows;
        if (MaxButton == null) return;
        bool maximized = WindowState == WindowState.Maximized;
        MaxButton.Content = maximized ? "\uE923" : "\uE922";
        MaxButton.ToolTip = maximized ? "Восстановить" : "Развернуть";
    }

    // --------------------------------------------------------- жизненный цикл
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_shuttingDown && _settings.CloseToTray && _tray != null && _tray.Visible)
        {
            e.Cancel = true;
            Hide();
            if (!_trayMessageShown)
            {
                _trayMessageShown = true;
                try
                {
                    _tray.ShowBalloonTip(4000, "DiskPulse",
                        "Приложение продолжает мониторинг в фоне. Выход — через меню трея.",
                        Forms.ToolTipIcon.Info);
                }
                catch { }
            }
            return;
        }

        if (WindowState == WindowState.Normal)
        {
            _settings.WindowSize = new[] { (int)Width, (int)Height };
            SettingsStore.Save(_settings);
        }

        Shutdown();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _slowTimer.Stop();
        _autosaveTimer.Stop();
        _clockTimer.Stop();
        base.OnClosed(e);
    }

    public void Shutdown()
    {
        if (_statsSaved) return;
        _statsSaved = true;
        _shuttingDown = true;

        try
        {
            var totals = _monitor.GetTotals(_settings.WatchDrive);
            long tw = totals.Written;
            long tr = totals.Read;
            bool fresh = (DateTime.UtcNow - _lastSaveAt).TotalSeconds < 120;
            if (!(fresh && _lastSaveTotals == (tw, tr) && (tw != 0 || tr != 0)))
                SaveStats("exit", false);
        }
        catch
        {
            try { SaveStats("exit", false); } catch { }
        }

        _fs.Stop();
        _monitor.Stop();

        try
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        catch { }

        _slowTimer.Stop();
        _autosaveTimer.Stop();
        _clockTimer.Stop();
    }
}
