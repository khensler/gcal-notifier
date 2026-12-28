using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GmailCalendarNotifier;

/// <summary>
/// User configuration, persisted as JSON in %APPDATA%\GmailCalendarNotifier\settings.json.
/// The OAuth refresh token is NOT stored here — see <see cref="TokenStore"/> (DPAPI-encrypted).
/// </summary>
public class AppSettings
{
    /// <summary>Default minutes-before-start to remind, used when an event has no reminder of its own.</summary>
    public int DefaultReminderMinutes { get; set; } = 5;

    /// <summary>How often to re-download the calendar, in minutes.</summary>
    public int PollIntervalMinutes { get; set; } = 5;

    /// <summary>Honor each event's own reminder overrides when present; otherwise always use the default.</summary>
    public bool UseEventAlarms { get; set; } = true;

    /// <summary>Play a sound when a reminder pops.</summary>
    public bool PlaySound { get; set; } = true;

    /// <summary>Loop the app-level sound file until the reminder is dismissed/snoozed.</summary>
    public bool SoundLoop { get; set; } = false;

    /// <summary>Raise the system volume to a minimum level when a reminder plays.</summary>
    public bool RaiseVolumeOnReminder { get; set; } = true;

    /// <summary>Minimum system volume (1–100) to enforce when a reminder plays.</summary>
    public int MinimumVolumePercent { get; set; } = 60;

    /// <summary>
    /// Cuando es true, el sonido del recordatorio se reproduce por TODOS los
    /// dispositivos de salida activos (p. ej. auriculares Y altavoces del PC a la vez),
    /// en lugar de solo por el dispositivo predeterminado.
    /// </summary>
    public bool PlayOnAllOutputDevices { get; set; } = false;

    /// <summary>Hide all-day events whose title looks like a birthday ("Cumpleaños" / "Birthday").</summary>
    public bool HideBirthdays { get; set; } = false;

    /// <summary>
    /// Local hour (0–23) used as the anchor time for all-day events. The reminder fires at
    /// this hour on the event's date (or N days before for leads ≥ 1 day).
    /// </summary>
    public int AllDayAnchorHour { get; set; } = 9;

    /// <summary>
    /// Full path to the app-level audio file (mp3/wav/wma/m4a).
    /// Empty = use the default Windows notification sound.
    /// </summary>
    public string SoundFilePath { get; set; } = "";

    /// <summary>Color theme: "System" (follow Windows), "Light" or "Dark".</summary>
    public string Theme { get; set; } = "System";

    /// <summary>Start automatically when Windows starts (managed via Run registry key).</summary>
    public bool RunAtStartup { get; set; } = false;

    /// <summary>Email of the account most recently signed in (for display only).</summary>
    public string AccountEmail { get; set; } = "";

    /// <summary>When true, use a custom Google OAuth client and read via REST; else built-in + CalDAV.</summary>
    public bool UseCustomOAuthClient { get; set; } = false;

    /// <summary>OAuth client id/secret for a user-supplied "Desktop app" client.</summary>
    public string OAuthClientId { get; set; } = "";
    public string OAuthClientSecret { get; set; } = "";

    /// <summary>Per-calendar enable flags. Missing key = enabled.</summary>
    public Dictionary<string, bool> CalendarEnabled { get; set; } = new();

    /// <summary>Per-calendar custom sound. Missing key = use <see cref="SoundFilePath"/>.</summary>
    public Dictionary<string, string> CalendarSounds { get; set; } = new();

    /// <summary>Per-calendar loop flag. Missing or false = play the file once.</summary>
    public Dictionary<string, bool> CalendarSoundLoop { get; set; } = new();

    /// <summary>Claves (ReminderItem.Key) de recordatorios desactivados por el usuario en la ventana Upcoming.</summary>
    public HashSet<string> DisabledReminders { get; set; } = new();

    /// <summary>
    /// Per-event reminder overrides, keyed by event UID. A missing key = use the event's
    /// own alarms or the app default. Each list holds lead times (minutes before start).
    /// </summary>
    public Dictionary<string, List<int>> EventReminders { get; set; } = new();

    /// <summary>
    /// UIDs of events the user has explicitly set to "no reminders". Distinct from an absent
    /// entry in <see cref="EventReminders"/>.
    /// </summary>
    public HashSet<string> EventsWithNoReminders { get; set; } = new();

    public bool IsCalendarEnabled(string id) =>
        !CalendarEnabled.TryGetValue(id, out var enabled) || enabled;

    public string CalendarSoundOrEmpty(string id) =>
        CalendarSounds.TryGetValue(id, out var s) ? (s ?? "") : "";

    public bool CalendarSoundLoopOrFalse(string id) =>
        CalendarSoundLoop.TryGetValue(id, out var v) && v;

    [JsonIgnore]
    public bool IsSignedIn => TokenStore.HasRefreshToken;

    // ---- persistence ----

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string ConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "GmailCalendarNotifier");

    public static string ConfigPath => Path.Combine(ConfigDir, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var s = JsonSerializer.Deserialize<AppSettings>(json);
                if (s != null) return s;
            }
        }
        catch { /* fall through to defaults */ }
        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, JsonOpts));
    }
}