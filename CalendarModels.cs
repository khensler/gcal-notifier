using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;

namespace GmailCalendarNotifier;

/// <summary>A single reminder for one occurrence of a calendar event.</summary>
public class ReminderItem : INotifyPropertyChanged
{
    /// <summary>Stable identity: event UID + occurrence start + lead. De-dupes across polls.</summary>
    public required string Key { get; init; }

    public required string Title { get; init; }
    public string Location { get; init; } = "";
    public string Description { get; init; } = "";

    /// <summary>iCal UID of the event (e.g. "abc123@google.com").</summary>
    public string Uid { get; init; } = "";

    /// <summary>The calendar this event lives on.</summary>
    public string CalendarId { get; init; } = "";

    /// <summary>Human-readable calendar name (as shown in Google Calendar).</summary>
    public string CalendarName { get; init; } = "";

    /// <summary>Canonical event web link when known (e.g. the REST API's htmlLink).</summary>
    public string HtmlLink { get; init; } = "";

    /// <summary>Local start time of this occurrence.</summary>
    public DateTime Start { get; init; }

    /// <summary>Local end time of this occurrence.</summary>
    public DateTime End { get; init; }

    /// <summary>Local time at which this reminder should first pop.</summary>
    public DateTime ReminderTime { get; set; }

    /// <summary>True for all-day events (the date is meaningful, the time is not).</summary>
    public bool IsAllDay { get; init; }

    /// <summary>
    /// Minutes before start that this reminder fires. A value of -1 marks an "event with no
    /// reminders" — used so the event still shows up in the Events tab while never firing.
    /// </summary>
    public int LeadMinutes { get; init; }

    /// <summary>True if this item represents a real, fireable reminder.</summary>
    public bool HasReminders => LeadMinutes >= 0;

    /// <summary>Human-readable recurrence summary ("Repeats every week"), or "" if not recurring.</summary>
    public string RecurrenceText { get; init; } = "";

    /// <summary>Optional per-calendar sound file. Empty = use the app-level sound.</summary>
    public string SoundFilePath { get; init; } = "";

    /// <summary>Loop the calendar sound until dismissed. Only meaningful when SoundFilePath is set.</summary>
    public bool SoundLoop { get; init; }

    /// <summary>True once the user dismisses it (so it never comes back this run).</summary>
    public bool Dismissed { get; set; }

    /// <summary>True while it is currently shown in the reminder window.</summary>
    public bool Active { get; set; }

    private bool _enabled = true;
    /// <summary>
    /// False = el usuario desactivó este recordatorio desde la ventana Upcoming.
    /// El recordatorio sigue visible en la lista, pero no se dispara ni aparece en el popup.
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled)));
        }
    }

    // ---- display helpers (bound by the UI) ----

    private static readonly Regex UrlRx =
        new(@"https?://[^\s<>""]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] MeetingHosts =
        { "meet.google.com", "zoom.us", "teams.microsoft.com", "teams.live.com",
          "webex.com", "meet.jit.si", "whereby.com", "gotomeeting.com", "bluejeans.com" };

    private static readonly string[] BirthdayMarkers =
        { "cumpleaños", "cumpleanos", "birthday", "🎂" };

    /// <summary>Heuristic: does the title look like a birthday event?</summary>
    public bool LooksLikeBirthday =>
        !string.IsNullOrEmpty(Title) &&
        BirthdayMarkers.Any(m => Title.Contains(m, StringComparison.OrdinalIgnoreCase));

    /// <summary>The first URL found in the location, or "" if none.</summary>
    public string LocationUrl
    {
        get { var m = UrlRx.Match(Location ?? ""); return m.Success ? m.Value : ""; }
    }

    /// <summary>Best meeting URL in the description (known host preferred), else the first URL.</summary>
    public string DescriptionUrl
    {
        get
        {
            var urls = UrlRx.Matches(Description ?? "").Select(m => m.Value).ToList();
            var preferred = urls.FirstOrDefault(u =>
                MeetingHosts.Any(h => u.Contains(h, StringComparison.OrdinalIgnoreCase)));
            return preferred ?? urls.FirstOrDefault() ?? "";
        }
    }

    public string LinkUrl => LocationUrl.Length > 0 ? LocationUrl : DescriptionUrl;
    public bool HasLink => LinkUrl.Length > 0;
    public string LinkText => LocationUrl.Length > 0 ? Location : "Join meeting";
    public bool ShowPlainLocation => !string.IsNullOrWhiteSpace(Location) && LocationUrl.Length == 0;

    /// <summary>Link to open this event in the Google Calendar web UI.</summary>
    public string WebUrl
    {
        get
        {
            if (!string.IsNullOrEmpty(HtmlLink)) return HtmlLink;
            if (string.IsNullOrEmpty(Uid) || string.IsNullOrEmpty(CalendarId)) return "";
            var eventId = Uid;
            int at = eventId.IndexOf('@');
            if (at > 0) eventId = eventId.Substring(0, at);
            var eid = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{eventId} {CalendarId}")).TrimEnd('=');
            return $"https://www.google.com/calendar/event?eid={eid}";
        }
    }

    public bool HasWebUrl => WebUrl.Length > 0;

    /// <summary>e.g. "Tomorrow 9:00 AM" or "Fri 2:30 PM" (event start).</summary>
    public string WhenText
    {
        get
        {
            var today = DateTime.Today;
            string day = Start.Date == today ? "Today"
                : Start.Date == today.AddDays(1) ? "Tomorrow"
                : Start.ToString("ddd M/d");
            return IsAllDay ? $"{day} (all day)" : $"{day} {Start:t}";
        }
    }

    /// <summary>e.g. "Today 2:50 PM" — when the reminder pops.</summary>
    public string ReminderWhenText => FriendlyDateTime(ReminderTime);

    private static string FriendlyDateTime(DateTime dt)
    {
        var today = DateTime.Today;
        string day = dt.Date == today ? "Today"
            : dt.Date == today.AddDays(1) ? "Tomorrow"
            : dt.ToString("ddd M/d");
        return $"{day} {dt:t}";
    }

    public string LeadText => IsAllDay ? HumanizeAllDayLead(LeadMinutes) : HumanizeLead(LeadMinutes);

    public static string HumanizeLead(int minutes)
    {
        if (minutes < 0) return "no reminders";
        if (minutes == 0) return "at start";
        if (minutes < 60) return $"{minutes} min before";
        if (minutes < 1440)
        {
            int h = minutes / 60, m = minutes % 60;
            return m == 0 ? $"{h} hr before" : $"{h} hr {m} min before";
        }
        int d = minutes / 1440, rh = (minutes % 1440) / 60;
        return rh == 0 ? $"{d} day{(d == 1 ? "" : "s")} before" : $"{d} d {rh} hr before";
    }

    /// <summary>Humanize for all-day events, where sub-day precision is meaningless.</summary>
    public static string HumanizeAllDayLead(int minutes)
    {
        if (minutes < 0) return "no reminders";
        int days = minutes / 1440;
        if (days <= 0) return "on the day";
        if (days == 1) return "1 day before";
        return $"{days} days before";
    }

    /// <summary>Human friendly summary from an iCal RRULE body (e.g. "FREQ=WEEKLY;INTERVAL=2").</summary>
    public static string DescribeRRule(string rrule)
    {
        if (string.IsNullOrWhiteSpace(rrule)) return "";
        try
        {
            var parts = rrule.Split(';')
                .Select(p => p.Split('=', 2))
                .Where(a => a.Length == 2)
                .ToDictionary(a => a[0].Trim().ToUpperInvariant(),
                              a => a[1].Trim(),
                              StringComparer.OrdinalIgnoreCase);

            if (!parts.TryGetValue("FREQ", out var freqRaw)) return "Repeats";
            var freq = freqRaw.ToUpperInvariant();

            int interval = 1;
            if (parts.TryGetValue("INTERVAL", out var iv) &&
                int.TryParse(iv, out var ivn) && ivn > 0)
                interval = ivn;

            string unit = freq switch
            {
                "SECONDLY" => "second",
                "MINUTELY" => "minute",
                "HOURLY" => "hour",
                "DAILY" => "day",
                "WEEKLY" => "week",
                "MONTHLY" => "month",
                "YEARLY" => "year",
                _ => ""
            };
            if (string.IsNullOrEmpty(unit)) return "Repeats";
            return interval == 1 ? $"Repeats every {unit}" : $"Repeats every {interval} {unit}s";
        }
        catch { return "Repeats"; }
    }

    /// <summary>Live countdown, Outlook-style.</summary>
    public string StatusText
    {
        get
        {
            if (IsAllDay) return "All-day event on " + Start.ToString("ddd M/d");

            var now = DateTime.Now;
            if (Start > now) return "Due in " + Friendly(Start - now);
            if (End > now) return "Now (started " + Friendly(now - Start) + " ago)";
            return "Overdue " + Friendly(now - Start);
        }
    }

    private static string Friendly(TimeSpan span)
    {
        if (span.TotalMinutes < 1) return "less than a minute";
        if (span.TotalMinutes < 60)
        {
            int m = (int)Math.Round(span.TotalMinutes);
            return $"{m} minute{(m == 1 ? "" : "s")}";
        }
        if (span.TotalHours < 24)
        {
            int h = (int)span.TotalHours;
            int m = span.Minutes;
            return m == 0 ? $"{h} hour{(h == 1 ? "" : "s")}" : $"{h} hr {m} min";
        }
        int d = (int)span.TotalDays;
        return $"{d} day{(d == 1 ? "" : "s")}";
    }

    /// <summary>Ask the UI to re-read the live text (called by the window's refresh timer).</summary>
    public void RefreshDisplay()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WhenText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReminderWhenText)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>One row in the Events tab: an event plus all of its reminders.</summary>
public class EventRow
{
    public required ReminderItem Item { get; init; }
    public required IList<ReminderItem> All { get; init; }

    public string Title => Item.Title;
    public string CalendarName => Item.CalendarName;
    public string WhenText => Item.WhenText;
    public string RecurrenceText => Item.RecurrenceText;

    /// <summary>Every real reminder time for this event, one per line, soonest first.</summary>
    public string RemindersText
    {
        get
        {
            var real = All.Where(r => r.HasReminders)
                          .OrderBy(r => r.ReminderTime)
                          .ToList();
            if (real.Count == 0) return "(no reminders)";
            return string.Join(Environment.NewLine, real.Select(r => r.ReminderWhenText));
        }
    }
}