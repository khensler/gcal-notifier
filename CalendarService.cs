using System.Net.Http;
using System.Text.Json;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;

namespace GmailCalendarNotifier;

public class CalendarService
{
    private readonly AppSettings _settings;
    private readonly OAuthService _oauth;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public CalendarService(AppSettings settings, OAuthService oauth)
    {
        _settings = settings;
        _oauth = oauth;
    }

    public async Task<List<ReminderItem>> FetchRemindersAsync(int lookaheadHours = 26, CancellationToken ct = default)
    {
        return _settings.UseCustomOAuthClient
            ? await FetchViaRestAsync(lookaheadHours, ct)
            : await FetchViaCaldavAsync(lookaheadHours, ct);
    }

    public async Task<List<(string Id, string Name)>> ListCalendarsAsync(CancellationToken ct = default)
    {
        if (_settings.UseCustomOAuthClient)
        {
            var list = await GetRestCalendarsAsync(ct);
            return list.Select(t => (t.Id, t.Name)).ToList();
        }

        var token = await _oauth.GetAccessTokenAsync(ct);
        var dav = await CaldavClient.ListCalendarsAsync(token, ct);
        return dav.Select(t => (t.Id, t.DisplayName)).ToList();
    }

    // ---------- CalDAV path ----------

    private async Task<List<ReminderItem>> FetchViaCaldavAsync(int lookaheadHours, CancellationToken ct)
    {
        var token = await _oauth.GetAccessTokenAsync(ct);
        var calendars = await CaldavClient.ListCalendarsAsync(token, ct);

        try
        {
            var primaryId = await CaldavClient.GetPrimaryCalendarIdAsync(token, ct);
            RememberAccount(primaryId);
        }
        catch (Exception ex) { Log.Exception("GetPrimaryCalendarId", ex); }

        var now = DateTime.Now;
        var windowStart = now.AddHours(-2).ToUniversalTime();
        var windowEnd = now.AddHours(lookaheadHours).ToUniversalTime();

        var results = new List<ReminderItem>();
        var seen = new HashSet<string>();

        foreach (var (calendarId, displayName) in calendars)
        {
            if (!_settings.IsCalendarEnabled(calendarId))
            {
                Log.Write($"CalDAV: skipping calendar '{displayName}' (disabled in settings).");
                continue;
            }

            try
            {
                var vcals = await CaldavClient.ReportEventsAsync(token, calendarId, windowStart, windowEnd, ct);
                Log.Write($"CalDAV: calendar '{displayName}' (id='{calendarId}') returned {vcals.Count} vcalendar string(s).");

                var parsed = ParseVCalendars(vcals, now, lookaheadHours, calendarId, displayName);
                Log.Write($"CalDAV: calendar '{displayName}' → {parsed.Count} item(s) emitted.");

                foreach (var item in parsed)
                    if (seen.Add(item.Key)) results.Add(item);
            }
            catch (Exception ex) { Log.Exception($"CaldavReport({displayName})", ex); }
        }

        Log.Write($"CalDAV: fetched {results.Count} item(s) across {calendars.Count} calendar(s).");
        return results;
    }

    // ---------- REST path ----------

    private async Task<List<ReminderItem>> FetchViaRestAsync(int lookaheadHours, CancellationToken ct)
    {
        var token = await _oauth.GetAccessTokenAsync(ct);
        var now = DateTime.Now;
        var timeMin = now.AddHours(-2).ToUniversalTime();
        var timeMax = now.AddHours(lookaheadHours).ToUniversalTime();

        var calendars = await GetRestCalendarsAsync(ct);
        if (calendars.Any(c => c.Id == "primary")) RememberAccount("primary");

        var results = new List<ReminderItem>();
        foreach (var (calId, calName, calDefaults) in calendars)
        {
            if (!_settings.IsCalendarEnabled(calId)) continue;

            var url =
                $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(calId)}/events" +
                $"?singleEvents=true&orderBy=startTime&showDeleted=false&maxResults=250" +
                $"&timeMin={Uri.EscapeDataString(Rfc3339(timeMin))}&timeMax={Uri.EscapeDataString(Rfc3339(timeMax))}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new("Bearer", token);
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Write($"REST: calendar '{calName}' returned HTTP {(int)resp.StatusCode}.");
                continue;
            }

            var parsed = ParseRestEvents(await resp.Content.ReadAsStringAsync(ct), now, calId, calName, calDefaults);
            Log.Write($"REST: calendar '{calName}' → {parsed.Count} item(s) emitted.");
            results.AddRange(parsed);
        }
        return results;
    }

    public List<ReminderItem> ParseRestEvents(string json, DateTime now,
        string calendarId = "", string calendarName = "",
        List<int>? calendarDefaultLeads = null)
    {
        var calendarDefaults = calendarDefaultLeads ?? new List<int>();
        var results = new List<ReminderItem>();
        var calendarSound = _settings.CalendarSoundOrEmpty(calendarId);

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items)) return results;

        foreach (var ev in items.EnumerateArray())
        {
            if (RestStr(ev, "status") == "cancelled") continue;
            if (!ev.TryGetProperty("start", out var start)) continue;

            DateTime startLocal;
            DateTime endLocal;
            bool isAllDay;

            if (start.TryGetProperty("dateTime", out var startDt))
            {
                if (!DateTimeOffset.TryParse(startDt.GetString(), out var startOffset)) continue;
                startLocal = startOffset.LocalDateTime;
                endLocal = startLocal;
                isAllDay = false;

                if (ev.TryGetProperty("end", out var end) &&
                    end.TryGetProperty("dateTime", out var endDt) &&
                    DateTimeOffset.TryParse(endDt.GetString(), out var endOffset))
                    endLocal = endOffset.LocalDateTime;
            }
            else if (start.TryGetProperty("date", out var startDate))
            {
                if (!DateTime.TryParse(startDate.GetString(), out var d)) continue;
                startLocal = new DateTime(d.Year, d.Month, d.Day, 0, 0, 0, DateTimeKind.Local);
                endLocal = startLocal.AddDays(1);
                isAllDay = true;

                if (ev.TryGetProperty("end", out var end) &&
                    end.TryGetProperty("date", out var endDate) &&
                    DateTime.TryParse(endDate.GetString(), out var ed))
                    endLocal = new DateTime(ed.Year, ed.Month, ed.Day, 0, 0, 0, DateTimeKind.Local);
            }
            else continue;

            if (endLocal < now) continue;

            var uid = RestStr(ev, "iCalUID");
            if (string.IsNullOrEmpty(uid)) uid = RestStr(ev, "id");

            var title = string.IsNullOrWhiteSpace(RestStr(ev, "summary")) ? "(No title)" : RestStr(ev, "summary");

            if (isAllDay && _settings.HideBirthdays && LooksLikeBirthday(title))
            {
                Log.Write($"REST: skip birthday event '{title}' in '{calendarName}'.");
                continue;
            }

            var leads = RestLeadMinutesList(uid, ev, calendarDefaults);
            var location = RestStr(ev, "location");
            var description = RestStr(ev, "description");
            var htmlLink = RestStr(ev, "htmlLink");
            var recurrence = RestRecurrenceText(ev);

            DateTime anchor = isAllDay
                ? startLocal.Date.AddHours(_settings.AllDayAnchorHour)
                : startLocal;

            if (leads.Count == 0)
            {
                results.Add(new ReminderItem
                {
                    Key = $"{uid}|{startLocal:o}|-1",
                    Uid = uid,
                    CalendarId = calendarId,
                    CalendarName = calendarName,
                    Title = title,
                    Location = location,
                    Description = description,
                    HtmlLink = htmlLink,
                    Start = startLocal,
                    End = endLocal,
                    IsAllDay = isAllDay,
                    LeadMinutes = -1,
                    RecurrenceText = recurrence,
                    SoundFilePath = calendarSound,
                    ReminderTime = DateTime.MaxValue,
                });
                continue;
            }

            foreach (var lead in leads)
            {
                // All-day: ignore sub-day precision. "7 hours before" on a date without a time
                // makes no sense — round down to whole days.
                int effectiveLead = isAllDay ? (lead / 1440) * 1440 : lead;

                results.Add(new ReminderItem
                {
                    Key = $"{uid}|{startLocal:o}|{lead}",
                    Uid = uid,
                    CalendarId = calendarId,
                    CalendarName = calendarName,
                    Title = title,
                    Location = location,
                    Description = description,
                    HtmlLink = htmlLink,
                    Start = startLocal,
                    End = endLocal,
                    IsAllDay = isAllDay,
                    LeadMinutes = effectiveLead,
                    RecurrenceText = recurrence,
                    SoundFilePath = calendarSound,
                    ReminderTime = anchor.AddMinutes(-effectiveLead),
                });
            }
        }
        return results;
    }

    private static bool LooksLikeBirthday(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        string[] markers = { "cumpleaños", "cumpleanos", "birthday", "🎂" };
        return markers.Any(m => title.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    private static string RestRecurrenceText(JsonElement ev)
    {
        if (!ev.TryGetProperty("recurrence", out var rec) || rec.ValueKind != JsonValueKind.Array) return "";

        foreach (var r in rec.EnumerateArray())
        {
            var s = r.GetString();
            if (s == null) continue;
            if (s.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
                return ReminderItem.DescribeRRule(s.Substring(6));
        }
        return "";
    }

    private List<int> RestLeadMinutesList(string uid, JsonElement ev, List<int> calendarDefaults)
    {
        if (!string.IsNullOrEmpty(uid))
        {
            if (_settings.EventsWithNoReminders.Contains(uid))
                return new List<int>();
            if (_settings.EventReminders.TryGetValue(uid, out var custom))
                return custom.OrderByDescending(m => m).Distinct().ToList();
        }

        if (_settings.UseEventAlarms && ev.TryGetProperty("reminders", out var rem))
        {
            if (rem.TryGetProperty("overrides", out var overrides) &&
                overrides.ValueKind == JsonValueKind.Array &&
                overrides.GetArrayLength() > 0)
            {
                var leads = new List<int>();
                foreach (var o in overrides.EnumerateArray())
                    if (o.TryGetProperty("minutes", out var m) && m.TryGetInt32(out var mins) && mins >= 0)
                        leads.Add(mins);
                if (leads.Count > 0) return leads.OrderByDescending(m => m).Distinct().ToList();
            }

            bool useDefault = !rem.TryGetProperty("useDefault", out var ud) || ud.GetBoolean();
            if (useDefault && calendarDefaults.Count > 0)
                return calendarDefaults.OrderByDescending(m => m).Distinct().ToList();
        }

        return new List<int> { Math.Max(0, _settings.DefaultReminderMinutes) };
    }

    private async Task<List<(string Id, string Name, List<int> DefaultLeads)>> GetRestCalendarsAsync(CancellationToken ct)
    {
        var list = new List<(string, string, List<int>)>();
        var token = await _oauth.GetAccessTokenAsync(ct);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                "https://www.googleapis.com/calendar/v3/users/me/calendarList");
            req.Headers.Authorization = new("Bearer", token);
            using var resp = await Http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("items", out var items))
                {
                    foreach (var c in items.EnumerateArray())
                    {
                        bool selected = !c.TryGetProperty("selected", out var sel) || sel.GetBoolean();
                        if (!selected) continue;

                        var id = c.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                        if (string.IsNullOrEmpty(id)) continue;
                        var name = c.TryGetProperty("summary", out var nm) ? nm.GetString() ?? id : id;

                        var defaults = new List<int>();
                        if (c.TryGetProperty("defaultReminders", out var dr) && dr.ValueKind == JsonValueKind.Array)
                            foreach (var r in dr.EnumerateArray())
                                if (r.TryGetProperty("minutes", out var m) && m.TryGetInt32(out var mins) && mins >= 0)
                                    defaults.Add(mins);

                        list.Add((id, name, defaults.OrderByDescending(x => x).Distinct().ToList()));
                    }
                }
            }
        }
        catch { }
        if (list.Count == 0) list.Add(("primary", "Primary", new List<int>()));
        return list;
    }

    private void RememberAccount(string calendarId)
    {
        if (!string.IsNullOrEmpty(calendarId) && calendarId != "primary" && _settings.AccountEmail != calendarId)
        {
            _settings.AccountEmail = calendarId;
            try { _settings.Save(); } catch { }
        }
    }

    private static string RestStr(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";

    private static string Rfc3339(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    public List<ReminderItem> ParseVCalendars(
        IEnumerable<string> vcalendars, DateTime now, int lookaheadHours = 26,
        string calendarId = "", string calendarName = "")
    {
        var windowStart = now.AddHours(-2);
        var windowEnd = now.AddHours(lookaheadHours);
        var results = new List<ReminderItem>();
        var seen = new HashSet<string>();
        var calendarSound = _settings.CalendarSoundOrEmpty(calendarId);

        foreach (var text in vcalendars)
        {
            Calendar calendar;
            try { calendar = Calendar.Load(text); }
            catch (Exception ex) { Log.Exception($"ParseVCalendars.Load({calendarName})", ex); continue; }

            foreach (var ev in calendar.Events)
            {
                if (ev.Start == null) continue;

                bool isAllDay = !ev.Start.HasTime;
                var title = string.IsNullOrWhiteSpace(ev.Summary) ? "(No title)" : ev.Summary.Trim();

                if (isAllDay && _settings.HideBirthdays && LooksLikeBirthday(title))
                {
                    Log.Write($"CalDAV: skip birthday event '{title}' in '{calendarName}'.");
                    continue;
                }

                IEnumerable<Occurrence> occurrences;
                try { occurrences = ev.GetOccurrences(windowStart, windowEnd); }
                catch (Exception ex) { Log.Exception($"ParseVCalendars.Occurrences({ev.Uid})", ex); continue; }

                var leads = LeadMinutesListFor(ev.Uid ?? "", ev);
                var uid = ev.Uid ?? "";
                var location = ev.Location?.Trim() ?? "";
                var description = ev.Description?.Trim() ?? "";
                var recurrence = DescribeCaldavRecurrence(ev);

                foreach (var occ in occurrences)
                {
                    DateTime start, end, anchor;

                    if (isAllDay)
                    {
                        var raw = occ.Period.StartTime.Value;
                        start = new DateTime(raw.Year, raw.Month, raw.Day, 0, 0, 0, DateTimeKind.Local);

                        var rawEnd = occ.Period.EndTime?.Value ?? raw.AddDays(1);
                        end = new DateTime(rawEnd.Year, rawEnd.Month, rawEnd.Day, 0, 0, 0, DateTimeKind.Local);
                        if (end <= start) end = start.AddDays(1);

                        anchor = start.AddHours(_settings.AllDayAnchorHour);
                    }
                    else
                    {
                        start = occ.Period.StartTime.AsUtc.ToLocalTime();
                        end = occ.Period.EndTime?.AsUtc.ToLocalTime() ?? start;
                        anchor = start;
                    }

                    if (end < now) continue;

                    if (leads.Count == 0)
                    {
                        var sentinelKey = $"{uid}|{start:o}|-1";
                        if (!seen.Add(sentinelKey)) continue;

                        results.Add(new ReminderItem
                        {
                            Key = sentinelKey,
                            Uid = uid,
                            CalendarId = calendarId,
                            CalendarName = calendarName,
                            Title = title,
                            Location = location,
                            Description = description,
                            Start = start,
                            End = end,
                            IsAllDay = isAllDay,
                            LeadMinutes = -1,
                            RecurrenceText = recurrence,
                            SoundFilePath = calendarSound,
                            ReminderTime = DateTime.MaxValue,
                        });
                        continue;
                    }

                    foreach (var lead in leads)
                    {
                        var key = $"{uid}|{start:o}|{lead}";
                        if (!seen.Add(key)) continue;

                        // All-day: ignore sub-day precision.
                        int effectiveLead = isAllDay ? (lead / 1440) * 1440 : lead;

                        results.Add(new ReminderItem
                        {
                            Key = key,
                            Uid = uid,
                            CalendarId = calendarId,
                            CalendarName = calendarName,
                            Title = title,
                            Location = location,
                            Description = description,
                            Start = start,
                            End = end,
                            IsAllDay = isAllDay,
                            LeadMinutes = effectiveLead,
                            RecurrenceText = recurrence,
                            SoundFilePath = calendarSound,
                            ReminderTime = anchor.AddMinutes(-effectiveLead),
                        });
                    }
                }
            }
        }
        return results;
    }

    private static string DescribeCaldavRecurrence(CalendarEvent ev)
    {
        try
        {
            if (ev.RecurrenceRules == null || ev.RecurrenceRules.Count == 0) return "";
            var r = ev.RecurrenceRules[0];
            var freq = r.Frequency.ToString().ToUpperInvariant();
            int interval = r.Interval > 0 ? r.Interval : 1;
            return ReminderItem.DescribeRRule($"FREQ={freq};INTERVAL={interval}");
        }
        catch { return "Repeats"; }
    }

    private List<int> LeadMinutesListFor(string uid, CalendarEvent ev)
    {
        if (!string.IsNullOrEmpty(uid))
        {
            if (_settings.EventsWithNoReminders.Contains(uid))
                return new List<int>();
            if (_settings.EventReminders.TryGetValue(uid, out var custom))
                return custom.OrderByDescending(m => m).Distinct().ToList();
        }

        if (_settings.UseEventAlarms && ev.Alarms is { Count: > 0 })
        {
            var leads = new List<int>();
            foreach (var alarm in ev.Alarms)
            {
                var dur = alarm.Trigger?.Duration;
                if (dur.HasValue)
                {
                    int lead = (int)Math.Round(-dur.Value.TotalMinutes);
                    if (lead >= 0) leads.Add(lead);
                }
            }
            if (leads.Count > 0) return leads.OrderByDescending(m => m).Distinct().ToList();
        }

        return new List<int> { Math.Max(0, _settings.DefaultReminderMinutes) };
    }
}