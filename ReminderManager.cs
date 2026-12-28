using System.Collections.ObjectModel;
using System.Windows.Threading;

namespace GmailCalendarNotifier;

public class ReminderManager
{
    /// <summary>How far into the future events are fetched and shown.</summary>
    public const int LookaheadHours = 24 * 7;

    private readonly AppSettings _settings;
    private readonly CalendarService _service;
    private readonly Dispatcher _dispatcher;

    // Tick on a system timer (thread-pool) instead of a DispatcherTimer, because
    // DispatcherTimer is driven by WM_TIMER (a low-priority message) and can be
    // delayed for many seconds when the UI thread is busy. The thread-pool callback
    // marshals Tick() onto the UI thread at Send priority.
    private System.Threading.Timer? _tickTimer;
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private readonly DispatcherTimer _pollTimer;

    private readonly Dictionary<string, ReminderItem> _known = new();

    public ObservableCollection<ReminderItem> Active { get; } = new();

    public event Action<bool>? ActiveChanged;
    public event Action<string>? StatusChanged;
    public event Action? Polled;

    public AppSettings Settings => _settings;

    public ReminderManager(AppSettings settings, OAuthService oauth, Dispatcher dispatcher)
    {
        _settings = settings;
        _service = new CalendarService(settings, oauth);
        _dispatcher = dispatcher;

        _pollTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMinutes(Math.Max(1, settings.PollIntervalMinutes))
        };
        _pollTimer.Tick += async (_, _) => await PollAsync();
    }

    public async void Start()
    {
        _tickTimer = new System.Threading.Timer(
            _ => _dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(Tick)),
            null,
            TickInterval,
            TickInterval);

        _pollTimer.Start();
        await PollAsync();
    }

    public void Stop()
    {
        _tickTimer?.Dispose();
        _tickTimer = null;
        _pollTimer.Stop();
    }

    public async void RefreshNow() => await PollAsync();

    private async Task PollAsync()
    {
        if (!_settings.IsSignedIn)
        {
            StatusChanged?.Invoke("Not signed in — open Settings and sign in with Google.");
            Polled?.Invoke();
            return;
        }

        try
        {
            var fresh = await _service.FetchRemindersAsync(LookaheadHours);
            var freshKeys = new HashSet<string>(fresh.Select(f => f.Key));

            foreach (var item in fresh)
            {
                if (!_known.ContainsKey(item.Key))
                {
                    // Respeta la elección del usuario: si había desactivado este recordatorio
                    // desde la ventana Upcoming, se recrea ya desactivado.
                    item.Enabled = !_settings.DisabledReminders.Contains(item.Key);
                    _known[item.Key] = item;
                }
            }

            bool removedAnyActive = false;
            var toRemove = _known.Keys.Where(k => !freshKeys.Contains(k)).ToList();
            foreach (var key in toRemove)
            {
                if (_known.TryGetValue(key, out var item))
                {
                    if (item.Active)
                    {
                        Active.Remove(item);
                        removedAnyActive = true;
                    }
                    _known.Remove(key);
                }
            }

            StatusChanged?.Invoke($"Last synced {DateTime.Now:t} — {_known.Count} upcoming.");
            Tick();

            if (removedAnyActive && Active.Count == 0)
                ActiveChanged?.Invoke(false);
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Sync failed: {ex.Message}");
        }

        Polled?.Invoke();
    }

    private void Tick()
    {
        var now = DateTime.Now;
        bool added = false;

        foreach (var item in _known.Values)
        {
            if (!item.HasReminders) continue;
            if (!item.Enabled) continue;             // desactivado por el usuario: no dispara
            if (item.Dismissed || item.Active) continue;
            if (now < item.ReminderTime) continue;

            if (Active.Any(a => IsSameEventOccurrence(a, item)))
            {
                item.Active = true;
                continue;
            }

            // Diagnostic: log how late this reminder is being detected. If this shows
            // 15-20s, the problem is the timer/UI thread. If it shows <1s, the problem
            // is downstream (sound init, WASAPI, the file itself).
            var late = (now - item.ReminderTime).TotalSeconds;
            Log.Write($"ReminderManager: '{item.Title}' due {item.ReminderTime:HH:mm:ss.fff}, " +
                      $"detected {now:HH:mm:ss.fff} ({late:0.00}s late).");

            item.Active = true;
            InsertSorted(item);
            added = true;
        }

        if (added) ActiveChanged?.Invoke(true);
    }

    private static bool IsSameEventOccurrence(ReminderItem a, ReminderItem b)
    {
        if (!string.IsNullOrEmpty(a.Uid) && !string.IsNullOrEmpty(b.Uid))
            return a.Uid == b.Uid && a.Start == b.Start && a.CalendarId == b.CalendarId;

        return a.Title == b.Title
               && a.Start == b.Start
               && a.CalendarId == b.CalendarId;
    }

    private void InsertSorted(ReminderItem item)
    {
        int i = 0;
        while (i < Active.Count && Active[i].Start <= item.Start) i++;
        Active.Insert(i, item);
    }

    public ReminderItem? NextUpcoming()
    {
        var now = DateTime.Now;
        return _known.Values
            .Where(k => k.HasReminders && !k.Dismissed && k.End > now)
            .OrderBy(k => k.Start)
            .FirstOrDefault();
    }

    public int KnownCount => _known.Count;

    public IList<EventRow> UpcomingEventRows(int count, bool all = false)
    {
        var now = DateTime.Now;
        var rows = _known.Values
            .Where(k => !k.Dismissed &&
                        (k.End > now || (k.HasReminders && k.ReminderTime > now)))
            .GroupBy(k => string.IsNullOrEmpty(k.Uid) ? k.Key : k.Uid)
            .Select(g =>
            {
                var first = g.OrderBy(k => k.Start).First();
                return new EventRow
                {
                    Item = first,
                    All = g.Where(k => k.Start == first.Start)
                           .OrderBy(k => k.ReminderTime)
                           .ToList(),
                };
            })
            .OrderBy(r => r.Item.Start)
            .ToList();

        if (!all && rows.Count > count) return rows.Take(count).ToList();
        return rows;
    }

    public IList<ReminderItem> UpcomingReminders(int count, bool all = false)
    {
        var now = DateTime.Now;
        var items = _known.Values
            .Where(k => k.HasReminders && !k.Dismissed &&
                        (k.End > now || k.ReminderTime > now))
            .OrderBy(k => k.ReminderTime);

        IEnumerable<ReminderItem> result = items;
        if (!all) result = result.Take(count);
        return result.ToList();
    }

    public void Snooze(ReminderItem item, int minutes)
    {
        item.Active = false;
        item.ReminderTime = DateTime.Now.AddMinutes(minutes);
        Active.Remove(item);
        if (Active.Count == 0) ActiveChanged?.Invoke(false);

        Log.Write($"ReminderManager: '{item.Title}' snoozed {minutes} min, will fire at " +
                  $"{item.ReminderTime:HH:mm:ss.fff}.");
    }

    public void Dismiss(ReminderItem item)
    {
        item.Active = false;
        item.Dismissed = true;
        Active.Remove(item);
        if (Active.Count == 0) ActiveChanged?.Invoke(false);
    }

    public void DismissAll()
    {
        foreach (var item in Active.ToList())
        {
            item.Active = false;
            item.Dismissed = true;
        }
        Active.Clear();
        ActiveChanged?.Invoke(false);
    }
}