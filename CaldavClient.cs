using System.Net.Http;
using System.Text;
using System.Xml.Linq;

namespace GmailCalendarNotifier;

/// <summary>
/// Minimal Google CalDAV client (the same API Thunderbird uses). Discovers the user's
/// principal, resolves the calendar-home-set, and pulls events in a time window as raw
/// iCal text.
/// </summary>
public static class CaldavClient
{
    private const string Base = "https://apidata.googleusercontent.com/caldav/v2/";
    private static readonly XNamespace D = "DAV:";
    private static readonly XNamespace C = "urn:ietf:params:xml:ns:caldav";
    private static readonly HttpMethod Propfind = new("PROPFIND");
    private static readonly HttpMethod Report = new("REPORT");

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>
    /// The signed-in user's primary calendar id (their email), discovered from the
    /// current-user-principal href. Throws on failure.
    /// </summary>
    public static async Task<string> GetPrimaryCalendarIdAsync(string token, CancellationToken ct = default)
    {
        var principalPath = await GetPrincipalPathAsync(token, ct);

        // principalPath looks like: /caldav/v2/{url-encoded-id}/user
        var segments = principalPath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        int caldavIdx = Array.IndexOf(segments, "caldav");
        if (caldavIdx < 0 || caldavIdx + 2 >= segments.Length)
            throw new InvalidOperationException($"CalDAV: unexpected principal href '{principalPath}'.");

        var id = Uri.UnescapeDataString(segments[caldavIdx + 2]);
        if (string.IsNullOrEmpty(id))
            throw new InvalidOperationException("CalDAV: principal href had no calendar id.");
        return id;
    }

    /// <summary>
    /// Discover every calendar collection the signed-in user has access to.
    /// Returns (calendarId, displayName) pairs. Falls back to the primary calendar
    /// alone if discovery fails for any reason.
    /// </summary>
    public static async Task<List<(string Id, string DisplayName)>> ListCalendarsAsync(
        string token, CancellationToken ct = default)
    {
        var calendars = new List<(string Id, string DisplayName)>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            // 1) Principal → 2) calendar-home-set
            var homeSetPath = await GetCalendarHomeSetPathAsync(token, ct);
            if (string.IsNullOrEmpty(homeSetPath))
                throw new InvalidOperationException("CalDAV: calendar-home-set was empty.");

            // 3) PROPFIND Depth:1 on the home set → the actual calendar collections.
            const string body =
                "<d:propfind xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\">" +
                "<d:prop><d:resourcetype/><d:displayname/></d:prop></d:propfind>";

            var url = "https://apidata.googleusercontent.com" +
                      (homeSetPath.StartsWith('/') ? homeSetPath : "/" + homeSetPath);

            var xml = await SendAsync(Propfind, url, token, body, depth: 1, ct);
            var doc = XDocument.Parse(xml);

            foreach (var response in doc.Descendants(D + "response"))
            {
                var rawHref = response.Element(D + "href")?.Value ?? "";

                var prop = response.Elements(D + "propstat")
                    .Where(ps => (ps.Element(D + "status")?.Value ?? "").Contains(" 200 "))
                    .Select(ps => ps.Element(D + "prop"))
                    .FirstOrDefault(p => p != null);

                var resType = prop?.Element(D + "resourcetype");
                if (resType?.Element(C + "calendar") == null) continue;

                // Reduce absolute URL or path to a path.
                string path = rawHref;
                if (Uri.TryCreate(rawHref, UriKind.Absolute, out var abs))
                    path = abs.AbsolutePath;

                // The calendar id is the segment right before /events or the last segment.
                var segments = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                int caldavIdx = Array.IndexOf(segments, "caldav");
                if (caldavIdx < 0 || caldavIdx + 2 >= segments.Length) continue;

                var id = Uri.UnescapeDataString(segments[caldavIdx + 2]);
                if (string.IsNullOrEmpty(id) || !seenIds.Add(id)) continue;

                var name = prop?.Element(D + "displayname")?.Value;
                calendars.Add((id, string.IsNullOrWhiteSpace(name) ? id : name));
                Log.Write($"CalDAV: calendar discovered id='{id}' name='{name}'");
            }

            Log.Write($"CalDAV: discovered {calendars.Count} calendar(s).");
        }
        catch (Exception ex)
        {
            Log.Exception("CaldavClient.ListCalendars", ex);
        }

        // Fallback: if discovery returned nothing, use only the primary calendar.
        if (calendars.Count == 0)
        {
            try
            {
                var primaryId = await GetPrimaryCalendarIdAsync(token, ct);
                calendars.Add((primaryId, primaryId));
                Log.Write($"CalDAV: discovery empty — falling back to primary calendar only (id='{primaryId}').");
            }
            catch (Exception ex)
            {
                Log.Exception("CaldavClient.ListCalendars.Fallback", ex);
            }
        }

        return calendars;
    }

    /// <summary>PROPFIND /caldav/v2/ for current-user-principal; returns its href path.</summary>
    private static async Task<string> GetPrincipalPathAsync(string token, CancellationToken ct)
    {
        const string body =
            "<d:propfind xmlns:d=\"DAV:\"><d:prop><d:current-user-principal/></d:prop></d:propfind>";

        var xml = await SendAsync(Propfind, Base, token, body, depth: 0, ct);
        var doc = XDocument.Parse(xml);

        var href = doc.Descendants(D + "current-user-principal")
            .Elements(D + "href").FirstOrDefault()?.Value;
        if (string.IsNullOrEmpty(href))
            throw new InvalidOperationException("CalDAV: could not find current-user-principal.");

        return href;
    }

    /// <summary>PROPFIND the principal for calendar-home-set; returns its href path.</summary>
    private static async Task<string> GetCalendarHomeSetPathAsync(string token, CancellationToken ct)
    {
        var principalPath = await GetPrincipalPathAsync(token, ct);

        var url = "https://apidata.googleusercontent.com" +
                  (principalPath.StartsWith('/') ? principalPath : "/" + principalPath);

        const string body =
            "<d:propfind xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\">" +
            "<d:prop><c:calendar-home-set/></d:prop></d:propfind>";

        var xml = await SendAsync(Propfind, url, token, body, depth: 0, ct);
        var doc = XDocument.Parse(xml);

        var href = doc.Descendants(C + "calendar-home-set")
            .Elements(D + "href").FirstOrDefault()?.Value;

        Log.Write($"CalDAV: calendar-home-set = '{href}'");
        return href ?? "";
    }

    /// <summary>
    /// Return raw VCALENDAR strings for every event on the given calendar that overlaps
    /// [utcStart, utcEnd]. Each string is one event's full iCal (with its VTIMEZONE).
    /// </summary>
    public static async Task<List<string>> ReportEventsAsync(
        string token, string calendarId, DateTime utcStart, DateTime utcEnd, CancellationToken ct = default)
    {
        string Fmt(DateTime d) => d.ToString("yyyyMMdd'T'HHmmss'Z'");
        var body =
            "<c:calendar-query xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\">" +
            "<d:prop><d:getetag/><c:calendar-data/></d:prop>" +
            "<c:filter><c:comp-filter name=\"VCALENDAR\"><c:comp-filter name=\"VEVENT\">" +
            $"<c:time-range start=\"{Fmt(utcStart)}\" end=\"{Fmt(utcEnd)}\"/>" +
            "</c:comp-filter></c:comp-filter></c:filter></c:calendar-query>";

        var url = Base + Uri.EscapeDataString(calendarId) + "/events";
        var xml = await SendAsync(Report, url, token, body, depth: 1, ct);

        var doc = XDocument.Parse(xml);
        return doc.Descendants(C + "calendar-data")
            .Select(e => e.Value)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
    }

    private static async Task<string> SendAsync(
        HttpMethod method, string url, string token, string body, int depth, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new("Bearer", token);
        req.Headers.Add("Depth", depth.ToString());
        req.Content = new StringContent(body, Encoding.UTF8, "application/xml");

        using var resp = await Http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 207)
        {
            Log.Write($"CalDAV {method} {url} -> {(int)resp.StatusCode}");
            throw new InvalidOperationException(
                $"CalDAV request failed ({(int)resp.StatusCode}). {Truncate(text, 300)}");
        }
        return text;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max);
}