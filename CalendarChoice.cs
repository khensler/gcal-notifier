using System.ComponentModel;
using System.IO;

namespace GmailCalendarNotifier;

/// <summary>A calendar shown in Settings with a checkbox, an optional custom sound, a
/// preview (Test/Stop) button, and a per-calendar loop flag.</summary>
public class CalendarChoice : INotifyPropertyChanged
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";

    private bool _enabled = true;
    public bool Enabled
    {
        get => _enabled;
        set { if (_enabled == value) return; _enabled = value; Notify(nameof(Enabled)); }
    }

    private string _soundFilePath = "";
    public string SoundFilePath
    {
        get => _soundFilePath;
        set
        {
            if (_soundFilePath == value) return;
            _soundFilePath = value ?? "";
            Notify(nameof(SoundFilePath));
            Notify(nameof(SoundLabel));
            Notify(nameof(SoundSet));
            Notify(nameof(SoundTooltip));
        }
    }

    private bool _soundLoop;
    public bool SoundLoop
    {
        get => _soundLoop;
        set { if (_soundLoop == value) return; _soundLoop = value; Notify(nameof(SoundLoop)); }
    }

    private bool _isTesting;
    /// <summary>True while this calendar's sound is being previewed (drives "Stop").</summary>
    public bool IsTesting
    {
        get => _isTesting;
        set
        {
            if (_isTesting == value) return;
            _isTesting = value;
            Notify(nameof(IsTesting));
            Notify(nameof(TestLabel));
        }
    }

    /// <summary>Label of the per-calendar Test/Stop button.</summary>
    public string TestLabel => _isTesting ? "Stop" : "Test";

    /// <summary>"App sound" if no custom sound, else the file name.</summary>
    public string SoundLabel =>
        string.IsNullOrEmpty(_soundFilePath) ? "App sound" : Path.GetFileName(_soundFilePath);

    /// <summary>Full path (or a hint) for the button tooltip.</summary>
    public string SoundTooltip =>
        string.IsNullOrEmpty(_soundFilePath)
            ? "Uses the app-level sound. Click to set a custom sound for this calendar."
            : _soundFilePath;

    /// <summary>True if a custom sound is set (drives the "clear" button visibility).</summary>
    public bool SoundSet => !string.IsNullOrEmpty(_soundFilePath);

    private void Notify(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public event PropertyChangedEventHandler? PropertyChanged;
}