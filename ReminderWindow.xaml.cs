using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace GmailCalendarNotifier;

public partial class ReminderWindow : Window
{
    private readonly ReminderManager _manager;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _refreshTimer;

    private const int MaxSnoozeMinutes = 30 * 24 * 60; // cap at 30 days

    // ---- Win32: strip the Close (X) item from the system menu ----
    [DllImport("user32.dll")]
    private static extern IntPtr GetSystemMenu(IntPtr hWnd, bool bRevert);

    [DllImport("user32.dll")]
    private static extern bool DeleteMenu(IntPtr hMenu, uint uPosition, uint uFlags);

    private const uint SC_CLOSE = 0xF060;
    private const uint MF_BYCOMMAND = 0x00000000;

    public ReminderWindow(ReminderManager manager, AppSettings settings)
    {
        InitializeComponent();
        ThemeManager.Register(this);
        _manager = manager;
        _settings = settings;

        ReminderList.ItemsSource = _manager.Active;
        _manager.Active.CollectionChanged += (_, _) => UpdateHeader();

        // Live-update the "Due in X" countdown text.
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _refreshTimer.Tick += (_, _) => RefreshTexts();
        _refreshTimer.Start();

        // Never let the user close the window from its chrome — only Snooze/Dismiss (or
        // the manager emptying the Active list) can hide it. We also remove the X button
        // from the title bar (see SourceInitialized below); this handler is a safety net
        // for Alt+F4 and any other path that would try to close the window.
        Closing += (e, args) => { args.Cancel = true; };

        SourceInitialized += (_, _) =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                var hMenu = GetSystemMenu(hwnd, false);
                if (hMenu != IntPtr.Zero)
                    DeleteMenu(hMenu, SC_CLOSE, MF_BYCOMMAND);
            }
            catch (Exception ex)
            {
                Log.Exception("ReminderWindow.DisableClose", ex);
            }
        };
    }

    private void RefreshTexts()
    {
        foreach (var item in _manager.Active) item.RefreshDisplay();
    }

    private void UpdateHeader()
    {
        int n = _manager.Active.Count;
        HeaderText.Text = n == 1 ? "1 Reminder" : $"{n} Reminders";
        if (ReminderList.SelectedIndex < 0 && n > 0) ReminderList.SelectedIndex = 0;
    }

    /// <summary>Pop the window to the front, centered on the primary screen, and play the sound.</summary>
    public void PopUp()
    {
        RefreshTexts();
        UpdateHeader();

        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        CenterOnPrimary();
        Topmost = true;
        Activate();
        Focus();

        if (_settings.PlaySound)
        {
            string? soundToPlay = _settings.SoundFilePath;
            bool loopToUse = _settings.SoundLoop;

            // Per-calendar override: if the next-up reminder's calendar has its own
            // sound, use that file and its per-calendar Loop flag.
            var first = _manager.Active.FirstOrDefault();
            if (first != null && !string.IsNullOrEmpty(first.SoundFilePath))
            {
                soundToPlay = first.SoundFilePath;
                loopToUse = first.SoundLoop;
            }

            ReminderSound.Play(
                soundToPlay,
                loopToUse,
                _settings.PlayOnAllOutputDevices,
                _settings.RaiseVolumeOnReminder,
                _settings.MinimumVolumePercent);
        }
    }

    /// <summary>Hide the window (used by the manager when the Active list empties).</summary>
    public void HideWindow() => Hide();

    private void Location_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        OpenUrl(e.Uri.AbsoluteUri);
        e.Handled = true;
    }

    private void OpenInCalendar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ReminderItem item && item.HasWebUrl)
            OpenUrl(item.WebUrl);
    }

    private static void OpenUrl(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { /* ignore */ }
    }

    private void CenterOnPrimary()
    {
        var area = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        Left = area.Left + (area.Width - w) / 2;
        Top = area.Top + (area.Height - h) / 2;
    }

    // ---------- Snooze value helpers ----------

    private int GetSnoozeMinutes()
        => int.TryParse(SnoozeBox.Text.Trim(), out var v) && v > 0
            ? Math.Min(v, MaxSnoozeMinutes)
            : 5;

    private void SetSnoozeMinutes(int minutes)
        => SnoozeBox.Text = Math.Max(1, Math.Min(minutes, MaxSnoozeMinutes)).ToString();

    private void SnoozeMinus_Click(object sender, RoutedEventArgs e)
        => SetSnoozeMinutes(GetSnoozeMinutes() - 1);

    private void SnoozePlus_Click(object sender, RoutedEventArgs e)
        => SetSnoozeMinutes(GetSnoozeMinutes() + 1);

    private void SnoozePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string s && int.TryParse(s, out var mins))
            SetSnoozeMinutes(mins);
    }

    private void SnoozeBox_PreviewTextInput(object sender,
        System.Windows.Input.TextCompositionEventArgs e)
    {
        e.Handled = !e.Text.All(char.IsDigit);
    }

    private void SnoozeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        SetSnoozeMinutes(GetSnoozeMinutes());
    }

    // ---------- Action buttons ----------

    private void Snooze_Click(object sender, RoutedEventArgs e)
    {
        ReminderSound.Stop();
        int minutes = GetSnoozeMinutes();
        foreach (var item in SelectedOrAll()) _manager.Snooze(item, minutes);
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e)
    {
        ReminderSound.Stop();
        foreach (var item in SelectedOrAll()) _manager.Dismiss(item);
    }

    private void DismissAll_Click(object sender, RoutedEventArgs e)
    {
        ReminderSound.Stop();
        _manager.DismissAll();
    }

    private List<ReminderItem> SelectedOrAll()
    {
        if (ReminderList.SelectedItems.Count > 0)
            return ReminderList.SelectedItems.Cast<ReminderItem>().ToList();
        return _manager.Active.ToList();
    }
}