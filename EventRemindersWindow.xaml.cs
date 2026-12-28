using System.Collections.ObjectModel;
using System.Windows;

namespace GmailCalendarNotifier;

public partial class EventRemindersWindow : Window
{
    private readonly AppSettings _settings;
    private readonly ReminderItem _item;
    private readonly ObservableCollection<LeadRow> _leads = new();
    private readonly List<int> _initialList = new();
    private readonly bool _hadOverride;

    public EventRemindersWindow(AppSettings settings, ReminderItem item, IList<ReminderItem> allForEvent)
    {
        InitializeComponent();
        ThemeManager.Register(this);
        _settings = settings;
        _item = item;

        EventTitleText.Text = item.Title;
        EventInfoText.Text = $"{item.CalendarName}  •  {item.WhenText}";

        // The user has already made an explicit choice for this event if either:
        //  - it has specific reminder overrides, OR
        //  - it's in the "no reminders" set.
        _hadOverride = _settings.EventReminders.ContainsKey(item.Uid)
                       || _settings.EventsWithNoReminders.Contains(item.Uid);

        List<int> seed;
        if (_settings.EventReminders.TryGetValue(item.Uid, out var existing))
            seed = existing;
        else
            seed = allForEvent.Select(r => r.LeadMinutes).Distinct().ToList();

        _initialList = seed.OrderByDescending(m => m).Distinct().ToList();

        foreach (var m in _initialList)
            _leads.Add(new LeadRow(m));

        ReminderList.ItemsSource = _leads;
        _leads.CollectionChanged += (_, _) => UpdateEmptyState();
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
        => ListEmpty.Visibility = _leads.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void AddReminder_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(LeadBox.Text.Trim(), out var value) || value <= 0)
        {
            MessageDialog.Show(this, "Enter a positive number.", "Invalid",
                MessageBoxImage.Warning);
            return;
        }

        int unit = UnitCombo.SelectedIndex;
        int minutes = unit switch
        {
            0 => value,                 // minutes
            1 => value * 60,            // hours
            2 => value * 60 * 24,       // days
            _ => value,
        };

        if (minutes > 30 * 24 * 60)
        {
            MessageDialog.Show(this, "Maximum lead time is 30 days.", "Too large",
                MessageBoxImage.Warning);
            return;
        }

        if (_leads.Any(l => l.Minutes == minutes))
            return;

        _leads.Add(new LeadRow(minutes));

        var sorted = _leads.OrderByDescending(l => l.Minutes).ToList();
        _leads.Clear();
        foreach (var l in sorted) _leads.Add(l);
    }

    private void RemoveReminder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LeadRow row)
            _leads.Remove(row);
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        // Remove every trace of an override → the event falls back to its own alarms
        // (or the app default when none are set).
        _settings.EventReminders.Remove(_item.Uid);
        _settings.EventsWithNoReminders.Remove(_item.Uid);
        try { _settings.Save(); } catch { /* non-fatal */ }
        DialogResult = true;
        Close();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var current = _leads.Select(l => l.Minutes)
                            .OrderByDescending(m => m)
                            .Distinct()
                            .ToList();

        bool changed = !current.SequenceEqual(_initialList);
        if (!changed && !_hadOverride)
        {
            DialogResult = false;
            Close();
            return;
        }

        if (current.Count == 0)
        {
            // Explicit "no reminders": remove from EventReminders (in case there was one),
            // add to EventsWithNoReminders so the parser keeps emitting the sentinel.
            _settings.EventReminders.Remove(_item.Uid);
            _settings.EventsWithNoReminders.Add(_item.Uid);
        }
        else
        {
            // Specific reminders: store them and clear the "no reminders" marker.
            _settings.EventReminders[_item.Uid] = current;
            _settings.EventsWithNoReminders.Remove(_item.Uid);
        }

        try { _settings.Save(); } catch { /* non-fatal */ }

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    /// <summary>Row shown in the reminders list — one custom lead time.</summary>
    public class LeadRow
    {
        public int Minutes { get; }
        public string Text { get; }

        public LeadRow(int minutes)
        {
            Minutes = minutes;
            Text = ReminderItem.HumanizeLead(minutes);
        }
    }
}