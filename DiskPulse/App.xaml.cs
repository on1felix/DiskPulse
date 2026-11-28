using System.Threading;
using System.Windows;

namespace DiskPulse;

public partial class App : Application
{
    private Mutex _mutex;
    private MainWindow _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        bool created;
        _mutex = new Mutex(true, @"Local\DiskPulseSingleInstance", out created);
        if (!created)
        {
            MessageBox.Show(
                "DiskPulse уже запущен (второй экземпляр закрыт).\n" +
                "Две копии портят ETW-сессию DiskPulse-Kernel и растят RtBackup.",
                "DiskPulse", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        base.OnStartup(e);

        Settings settings = SettingsStore.Load();
        Theme.Init(settings.Theme);
        Theme.Apply(Resources);
        SettingsStore.Save(settings);

        DispatcherUnhandledException += (_, args) =>
        {
            try { _window?.SaveSnapshot("crash"); } catch { }
            // Дальше — стандартная обработка: приложение завершится, запись уже сохранена.
            args.Handled = false;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, _) =>
        {
            try { _window?.SaveSnapshot("crash"); } catch { }
        };

        _window = new MainWindow(settings);
        MainWindow = _window;

        bool minimized = false;
        foreach (string arg in e.Args)
            if (arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase)) minimized = true;

        if (minimized) _window.Hide();
        else _window.Show();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Пользователь может отменить выход — сохраняем снимок, но не останавливаем мониторинг.
        try { _window?.SaveSnapshot("shutdown"); } catch { }
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _window?.Shutdown(); } catch { }
        try
        {
            if (_mutex != null)
            {
                _mutex.ReleaseMutex();
                _mutex.Dispose();
            }
        }
        catch { }
        base.OnExit(e);
    }
}
