using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace GmailCalendarNotifier;

public partial class UpcomingWindow : Window
{
    private readonly ReminderManager _manager;
    private readonly DispatcherTimer _refreshTimer;
    private bool _showAll;

    private const int DefaultCount = 5;

    public UpcomingWindow(ReminderManager manager)
    {
        InitializeComponent();
        ThemeManager.Register(this);
        _manager = manager;
        _manager.Polled += OnPolled;
        Closed += (_, _) => _manager.Polled -= OnPolled;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _refreshTimer.Tick += (_, _) => Refresh();
        _refreshTimer.Start();

        Loaded += (_, _) => Refresh();
    }

    private void OnPolled()
    {
        if (Dispatcher.CheckAccess()) Refresh();
        else Dispatcher.Invoke(Refresh);
    }

    public void Refresh()
    {
        var allEvents = _manager.UpcomingEventRows(int.MaxValue, true);
        var allReminders = _manager.UpcomingReminders(int.MaxValue, true);

        var eventsToShow = _showAll
            ? allEvents
            : allEvents.Take(DefaultCount).ToList();

        var remindersToShow = _showAll
            ? allReminders
            : allReminders.Take(DefaultCount).ToList();

        EventsList.ItemsSource = eventsToShow;
        RemindersList.ItemsSource = remindersToShow;

        EventsEmpty.Visibility = eventsToShow.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RemindersEmpty.Visibility = remindersToShow.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        int lookaheadDays = ReminderManager.LookaheadHours / 24;
        string endDate = DateTime.Now.AddHours(ReminderManager.LookaheadHours).ToString("MMM d");
        string windowText = $"in the next {lookaheadDays} days (through {endDate})";

        bool eventsHaveMore = allEvents.Count > DefaultCount;
        EventsSeeAll.Visibility = eventsHaveMore ? Visibility.Visible : Visibility.Collapsed;
        EventsSeeAll.Text = _showAll
            ? "▲ Show fewer events"
            : $"▼ See all {allEvents.Count} events {windowText}";

        bool remindersHaveMore = allReminders.Count > DefaultCount;
        RemindersSeeAll.Visibility = remindersHaveMore ? Visibility.Visible : Visibility.Collapsed;
        RemindersSeeAll.Text = _showAll
            ? "▲ Show fewer reminders"
            : $"▼ See all {allReminders.Count} reminders {windowText}";
    }

    private void SeeAll_Click(object sender, MouseButtonEventArgs e)
    {
        _showAll = !_showAll;
        Refresh();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void EditEvent_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ReminderItem item) return;
        if (string.IsNullOrEmpty(item.Uid))
        {
            MessageDialog.Show(this,
                "This event has no stable identifier, so reminders can't be saved for it.",
                "Can't edit", MessageBoxImage.Warning);
            return;
        }

        var allForEvent = _manager.UpcomingReminders(int.MaxValue, true)
            .Where(r => r.Uid == item.Uid && r.Start == item.Start)
            .ToList();

        var dlg = new EventRemindersWindow(_manager.Settings, item, allForEvent) { Owner = this };
        dlg.ShowDialog();
        _manager.RefreshNow();
    }

    private void OpenInCalendar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ReminderItem item) return;
        if (!item.HasWebUrl) return;
        OpenUrl(item.WebUrl);
    }

    private void ReminderEnabled_Click(object sender, RoutedEventArgs e)
    {
        // Se califica el tipo completo porque el proyecto referencia WPF y WinForms
        // a la vez, y ambos exponen una clase CheckBox.
        if (sender is not System.Windows.Controls.CheckBox cb) return;
        if (cb.DataContext is not ReminderItem item) return;

        // El binding TwoWay ya actualizó item.Enabled; persistimos la elección.
        var settings = _manager.Settings;
        if (item.Enabled)
            settings.DisabledReminders.Remove(item.Key);
        else
            settings.DisabledReminders.Add(item.Key);

        try { settings.Save(); } catch { /* non-fatal */ }

        // Si se desactiva un recordatorio que ya estaba activo (popup abierto),
        // lo quitamos de la lista activa sin marcarlo como "dismissed".
        if (!item.Enabled && item.Active)
            _manager.Dismiss(item);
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
}