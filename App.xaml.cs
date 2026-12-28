using System.Windows;
using WinForms = System.Windows.Forms;

namespace GmailCalendarNotifier;

public partial class App : System.Windows.Application
{
    private System.Threading.Mutex? _singleInstance;
    private WinForms.NotifyIcon? _tray;
    private TrayMenu? _trayMenu;
    private AppSettings _settings = new();
    private OAuthService? _oauth;
    private ReminderManager? _manager;
    private ReminderWindow? _reminderWindow;
    private UpcomingWindow? _upcomingWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Exception("DispatcherUnhandled", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Exception("AppDomainUnhandled", args.ExceptionObject as Exception
                ?? new Exception(args.ExceptionObject?.ToString() ?? "unknown"));

        // El tema se aplica antes de crear cualquier ventana (incluido el aviso de "ya está abierta").
        _settings = AppSettings.Load();
        ThemeManager.Initialize(_settings.Theme);

        _singleInstance = new System.Threading.Mutex(true, "GmailCalendarNotifier.SingleInstance", out bool isNew);
        if (!isNew)
        {
            MessageDialog.Show(null, "Gmail Calendar Notifier is already running (see the system tray).",
                "Already running", MessageBoxImage.Information);
            Shutdown();
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        _oauth = new OAuthService(_settings);

        StartupManager.Apply(_settings.RunAtStartup);

        SetupTray();

        _manager = new ReminderManager(_settings, _oauth, Dispatcher);
        _reminderWindow = new ReminderWindow(_manager, _settings);

        _manager.ActiveChanged += active =>
        {
            if (active) _reminderWindow!.PopUp();
            else _reminderWindow!.HideWindow();
        };
        _manager.StatusChanged += status =>
        {
            if (_tray != null) _tray.Text = Truncate("Gmail Calendar Notifier\n" + status, 127);
        };

        if (!_settings.IsSignedIn)
            ShowSettings();

        _manager.Start();
    }

    private void SetupTray()
    {
        _trayMenu = new TrayMenu(
            showReminders: ShowReminders,
            refresh: () => _manager?.RefreshNow(),
            settings: () => ShowSettings(),
            exit: ExitApp);

        // El menú del tray sigue el tema (claro/oscuro/sistema) de la app.
        ThemeManager.ThemeChanged += _trayMenu.ApplyTheme;

        _tray = new WinForms.NotifyIcon
        {
            Icon = Branding.LoadTrayIcon() ?? System.Drawing.SystemIcons.Information,
            Visible = true,
            Text = "Gmail Calendar Notifier",
            ContextMenuStrip = _trayMenu.Menu
        };

        _tray.DoubleClick += (_, _) => ShowReminders();
    }

    private void ShowReminders()
    {
        if (_manager == null) return;

        if (_upcomingWindow == null || !_upcomingWindow.IsLoaded)
        {
            _upcomingWindow = new UpcomingWindow(_manager);
            _upcomingWindow.Closed += (_, _) => _upcomingWindow = null;
        }

        _upcomingWindow.Show();
        if (_upcomingWindow.WindowState == WindowState.Minimized)
            _upcomingWindow.WindowState = WindowState.Normal;
        _upcomingWindow.Activate();
        _upcomingWindow.Refresh();
    }

    private bool ShowSettings()
    {
        var win = new SettingsWindow(_settings, _oauth!) { Topmost = true };
        bool? result = win.ShowDialog();
        if (result == true)
        {
            _manager?.RefreshNow();
            return true;
        }
        return false;
    }

    private void ExitApp()
    {
        _manager?.Stop();
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        if (_trayMenu != null) { ThemeManager.ThemeChanged -= _trayMenu.ApplyTheme; _trayMenu.Dispose(); }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max);
}