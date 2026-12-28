using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GmailCalendarNotifier;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly OAuthService _oauth;

    // Reproductor único para previsualizar: sonido global o sonido de un calendario.
    private readonly MediaPlayer _previewPlayer = new() { Volume = 1.0 };
    private enum PreviewKind { None, Global, Calendar }
    private PreviewKind _previewKind = PreviewKind.None;
    private CalendarChoice? _previewCalendar;
    private bool _suppressPreviewEvents;

    // Lista de calendarios mostrada con checkboxes, sonido propio, Test/Stop y Loop.
    private readonly ObservableCollection<CalendarChoice> _calendars = new();

    // Tema: se previsualiza en vivo; si se cierra sin guardar, se vuelve al tema guardado.
    private bool _ready;
    private bool _saved;

    private enum StatusKind { Info, Success, Error, Warning }

    public SettingsWindow(AppSettings settings, OAuthService oauth)
    {
        InitializeComponent();
        ThemeManager.Register(this);
        _settings = settings;
        _oauth = oauth;

        ReminderBox.Text = settings.DefaultReminderMinutes.ToString();
        PollBox.Text = settings.PollIntervalMinutes.ToString();
        UseAlarmsCheck.IsChecked = settings.UseEventAlarms;
        HideBirthdaysCheck.IsChecked = settings.HideBirthdays;
        SoundCheck.IsChecked = settings.PlaySound;
        StartupCheck.IsChecked = settings.RunAtStartup;
        SoundPathBox.Text = settings.SoundFilePath;
        SoundLoopCheck.IsChecked = settings.SoundLoop;
        AllDevicesCheck.IsChecked = settings.PlayOnAllOutputDevices;

        // Volumen mínimo configurable.
        RaiseVolumeCheck.IsChecked = settings.RaiseVolumeOnReminder;
        VolumePercentBox.Text = Math.Clamp(settings.MinimumVolumePercent, 1, 100).ToString();
        UpdateVolumePercentEnabled();

        CustomRadio.IsChecked = settings.UseCustomOAuthClient;
        BuiltInRadio.IsChecked = !settings.UseCustomOAuthClient;
        ClientIdBox.Text = settings.OAuthClientId;
        ClientSecretBox.Text = settings.OAuthClientSecret;
        UpdateCustomFieldsVisibility();

        switch (ThemeManager.Normalize(settings.Theme))
        {
            case ThemeManager.Light: ThemeLightRadio.IsChecked = true; break;
            case ThemeManager.Dark: ThemeDarkRadio.IsChecked = true; break;
            default: ThemeSystemRadio.IsChecked = true; break;
        }

        UpdateAccountUi();

        // Enganchar el reproductor de preview.
        _previewPlayer.MediaEnded += (_, _) => { if (!_suppressPreviewEvents) StopPreview(); };
        _previewPlayer.MediaFailed += (_, _) => { if (!_suppressPreviewEvents) StopPreview(); };
        Closed += (_, _) =>
        {
            StopPreview();
            if (!_saved) ThemeManager.Apply(_settings.Theme); // descartar la previsualización
        };
        UpdateTestButton();

        // Lista de calendarios.
        CalendarItems.ItemsSource = _calendars;
        Loaded += (_, _) =>
        {
            if (_settings.IsSignedIn)
            {
                _ = RefreshCalendarListAsync();
            }
            else
            {
                SetCalendarStatus("Sign in to load the calendar list.", StatusKind.Info);
                CalendarScroll.Visibility = Visibility.Collapsed;
            }
        };

        _ready = true;
    }

    private void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready) return; // ignora los Checked de la inicialización
        if ((sender as FrameworkElement)?.Tag is string mode)
            ThemeManager.Apply(mode);
    }

    private string SelectedTheme()
        => ThemeDarkRadio.IsChecked == true ? ThemeManager.Dark
         : ThemeLightRadio.IsChecked == true ? ThemeManager.Light
         : ThemeManager.SystemMode;

    private void OAuthMode_Changed(object sender, RoutedEventArgs e) => UpdateCustomFieldsVisibility();

    private void UpdateCustomFieldsVisibility()
    {
        if (CustomFields != null)
            CustomFields.Visibility = CustomRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateAccountUi()
    {
        bool signedIn = _settings.IsSignedIn;
        AccountText.Text = signedIn
            ? (string.IsNullOrEmpty(_settings.AccountEmail) ? "Signed in" : $"Signed in as {_settings.AccountEmail}")
            : "Not signed in";
        SignInButton.Content = signedIn ? "Re-authorize" : "Sign in with Google";
        SignOutButton.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
    }

    // Los estados usan pinceles del tema (DynamicResource), así que se ven bien en claro y en oscuro.
    private static string StatusBrushKey(StatusKind kind) => kind switch
    {
        StatusKind.Success => "SuccessBrush",
        StatusKind.Error => "DangerBrush",
        StatusKind.Warning => "WarningBrush",
        _ => "TextSecondaryBrush",
    };

    private void SetCalendarStatus(string text, StatusKind kind)
    {
        CalendarStatus.Text = text;
        CalendarStatus.SetResourceReference(TextBlock.ForegroundProperty, StatusBrushKey(kind));
        CalendarStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        SetStatus("Opening your browser to sign in…", StatusKind.Info);
        SignInButton.IsEnabled = false;
        try
        {
            var email = await _oauth.SignInAsync();
            _settings.Save();
            UpdateAccountUi();
            SetStatus($"Signed in{(string.IsNullOrEmpty(email) ? "" : " as " + email)}.", StatusKind.Success);
            await RefreshCalendarListAsync();
        }
        catch (Exception ex)
        {
            SetStatus("Sign-in failed: " + ex.Message, StatusKind.Error);
        }
        finally
        {
            SignInButton.IsEnabled = true;
        }
    }

    private void SignOut_Click(object sender, RoutedEventArgs e)
    {
        StopPreview();
        _oauth.SignOut();
        _settings.Save();
        UpdateAccountUi();
        _calendars.Clear();
        CalendarScroll.Visibility = Visibility.Collapsed;
        SetCalendarStatus("Sign in to load the calendar list.", StatusKind.Info);
        SetStatus("Signed out.", StatusKind.Info);
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (!_settings.IsSignedIn)
        {
            SetStatus("Sign in first, then test.", StatusKind.Error);
            return;
        }
        SetStatus("Testing…", StatusKind.Info);
        try
        {
            var reminders = await new CalendarService(_settings, _oauth).FetchRemindersAsync();
            SetStatus($"Success — found {reminders.Count} upcoming event(s) in the next day.", StatusKind.Success);
        }
        catch (Exception ex)
        {
            SetStatus("Failed: " + ex.Message, StatusKind.Error);
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        StopPreview();

        _settings.DefaultReminderMinutes = ParseInt(ReminderBox.Text, _settings.DefaultReminderMinutes);
        _settings.PollIntervalMinutes = Math.Max(1, ParseInt(PollBox.Text, _settings.PollIntervalMinutes));
        _settings.UseEventAlarms = UseAlarmsCheck.IsChecked == true;
        _settings.HideBirthdays = HideBirthdaysCheck.IsChecked == true;
        _settings.PlaySound = SoundCheck.IsChecked == true;
        _settings.RunAtStartup = StartupCheck.IsChecked == true;
        _settings.SoundFilePath = SoundPathBox.Text.Trim();
        _settings.SoundLoop = SoundLoopCheck.IsChecked == true;
        _settings.Theme = SelectedTheme();
        _saved = true;
        _settings.PlayOnAllOutputDevices = AllDevicesCheck.IsChecked == true;

        // Volumen mínimo configurable.
        _settings.RaiseVolumeOnReminder = RaiseVolumeCheck.IsChecked == true;
        _settings.MinimumVolumePercent = Math.Clamp(
            ParseInt(VolumePercentBox.Text, _settings.MinimumVolumePercent), 1, 100);

        // Persistir las elecciones por calendario (enabled + sonido + loop).
        foreach (var c in _calendars)
        {
            _settings.CalendarEnabled[c.Id] = c.Enabled;

            if (string.IsNullOrEmpty(c.SoundFilePath))
            {
                _settings.CalendarSounds.Remove(c.Id);
                _settings.CalendarSoundLoop.Remove(c.Id);
            }
            else
            {
                _settings.CalendarSounds[c.Id] = c.SoundFilePath;

                if (c.SoundLoop)
                    _settings.CalendarSoundLoop[c.Id] = true;
                else
                    _settings.CalendarSoundLoop.Remove(c.Id);
            }
        }

        // Detect a change to the OAuth client.
        bool newUseCustom = CustomRadio.IsChecked == true;
        string newId = ClientIdBox.Text.Trim();
        string newSecret = ClientSecretBox.Text.Trim();
        bool clientChanged = newUseCustom != _settings.UseCustomOAuthClient
                             || newId != _settings.OAuthClientId
                             || newSecret != _settings.OAuthClientSecret;

        _settings.UseCustomOAuthClient = newUseCustom;
        _settings.OAuthClientId = newId;
        _settings.OAuthClientSecret = newSecret;

        if (clientChanged && _settings.IsSignedIn)
        {
            _oauth.SignOut();
            SetStatus("Sign-in method changed — please sign in again.", StatusKind.Warning);
        }

        _settings.Save();
        StartupManager.Apply(_settings.RunAtStartup);

        if (clientChanged)
        {
            UpdateAccountUi();
            return;
        }

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        StopPreview();
        DialogResult = _settings.IsSignedIn;
        Close();
    }

    private void SetStatus(string text, StatusKind kind)
    {
        StatusLabel.Text = text;
        StatusLabel.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, StatusBrushKey(kind));
        StatusLabel.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Log_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = Log.LogPath;
            if (System.IO.File.Exists(path))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            else
                SetStatus("No log yet — try signing in first. Log path: " + path, StatusKind.Info);
        }
        catch (Exception ex)
        {
            SetStatus("Couldn't open log: " + ex.Message, StatusKind.Error);
        }
    }

    // =====================================================================
    //  Calendarios
    // =====================================================================

    private async void ReloadCalendars_Click(object sender, RoutedEventArgs e)
        => await RefreshCalendarListAsync();

    private async Task RefreshCalendarListAsync()
    {
        if (!_settings.IsSignedIn)
        {
            SetCalendarStatus("Sign in to load the calendar list.", StatusKind.Info);
            CalendarScroll.Visibility = Visibility.Collapsed;
            return;
        }

        StopPreview(); // defensivo: un ítem previsualizando va a desaparecer
        ReloadCalendarsButton.IsEnabled = false;
        SetCalendarStatus("Loading calendars…", StatusKind.Info);

        try
        {
            var list = await new CalendarService(_settings, _oauth).ListCalendarsAsync();

            _calendars.Clear();
            foreach (var (id, name) in list)
            {
                _calendars.Add(new CalendarChoice
                {
                    Id = id,
                    Name = name,
                    Enabled = _settings.IsCalendarEnabled(id),
                    SoundFilePath = _settings.CalendarSoundOrEmpty(id),
                    SoundLoop = _settings.CalendarSoundLoopOrFalse(id),
                });
            }

            CalendarScroll.Visibility = _calendars.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            if (_calendars.Count == 0)
                SetCalendarStatus("No calendars found.", StatusKind.Info);
            else
                SetCalendarStatus(
                    $"{_calendars.Count} calendar(s) — uncheck the ones you don't want reminders for, and give each one its own sound and loop if you like.",
                    StatusKind.Info);
        }
        catch (Exception ex)
        {
            SetCalendarStatus("Couldn't load calendars: " + ex.Message, StatusKind.Error);
            CalendarScroll.Visibility = Visibility.Collapsed;
        }
        finally
        {
            ReloadCalendarsButton.IsEnabled = true;
        }
    }

    private void CalendarSound_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not CalendarChoice c) return;

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Choose a sound for \"{c.Name}\"",
            Filter = "Audio files|*.mp3;*.wav;*.wma;*.m4a;*.aac|All files|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) == true)
            c.SoundFilePath = dlg.FileName;
    }

    private void CalendarSoundClear_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is CalendarChoice c)
        {
            if (_previewKind == PreviewKind.Calendar && _previewCalendar == c)
                StopPreview();
            c.SoundFilePath = "";
        }
    }

    private void CalendarTest_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not CalendarChoice c) return;

        // Toggle off if this calendar is the one currently previewing.
        if (_previewKind == PreviewKind.Calendar && _previewCalendar == c)
        {
            StopPreview();
            return;
        }

        var path = c.SoundFilePath?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
        {
            SetStatus($"No valid sound set for \"{c.Name}\". Set one first.", StatusKind.Error);
            return;
        }

        StopPreview();
        try
        {
            _previewPlayer.Open(new Uri(path, UriKind.Absolute));
            _previewPlayer.Play();
            _previewKind = PreviewKind.Calendar;
            _previewCalendar = c;
            c.IsTesting = true;
            UpdateTestButton();
        }
        catch (Exception ex)
        {
            SetStatus("Couldn't play that file: " + ex.Message, StatusKind.Error);
            StopPreview();
        }
    }

    // =====================================================================
    //  Preview del sonido (global + calendarios, un solo reproductor)
    // =====================================================================

    private void StopPreview()
    {
        _suppressPreviewEvents = true;
        try { _previewPlayer.Stop(); _previewPlayer.Close(); } catch { /* ignore */ }
        _suppressPreviewEvents = false;

        if (_previewCalendar != null)
        {
            _previewCalendar.IsTesting = false;
            _previewCalendar = null;
        }
        _previewKind = PreviewKind.None;
        UpdateTestButton();
    }

    private void TestSound_Click(object sender, RoutedEventArgs e)
    {
        // Toggle off if the global preview is running.
        if (_previewKind == PreviewKind.Global)
        {
            StopPreview();
            return;
        }

        var path = SoundPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
        {
            SetStatus("Choose a valid sound file first.", StatusKind.Error);
            return;
        }

        StopPreview();
        try
        {
            _previewPlayer.Open(new Uri(path, UriKind.Absolute));
            _previewPlayer.Play();
            _previewKind = PreviewKind.Global;
            UpdateTestButton();
        }
        catch (Exception ex)
        {
            SetStatus("Couldn't play that file: " + ex.Message, StatusKind.Error);
            StopPreview();
        }
    }

    private void UpdateTestButton()
    {
        if (TestSoundButton == null) return;
        TestSoundButton.Content = _previewKind == PreviewKind.Global ? "Stop" : "Test";
    }

    private void BrowseSound_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a reminder sound",
            Filter = "Audio files|*.mp3;*.wav;*.wma;*.m4a;*.aac|All files|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) == true)
            SoundPathBox.Text = dlg.FileName;
    }

    private void ClearSound_Click(object sender, RoutedEventArgs e)
    {
        if (_previewKind == PreviewKind.Global) StopPreview();
        SoundPathBox.Text = "";
    }

    // =====================================================================
    //  Volumen mínimo
    // =====================================================================

    private void RaiseVolumeCheck_Changed(object sender, RoutedEventArgs e)
        => UpdateVolumePercentEnabled();

    private void UpdateVolumePercentEnabled()
    {
        if (VolumePercentPanel != null)
            VolumePercentPanel.IsEnabled = RaiseVolumeCheck.IsChecked == true;
    }

    private void VolumePercentBox_PreviewTextInput(object sender,
        System.Windows.Input.TextCompositionEventArgs e)
    {
        e.Handled = !e.Text.All(char.IsDigit);
    }

    // =====================================================================

    private static int ParseInt(string text, int fallback)
        => int.TryParse(text.Trim(), out var v) ? v : fallback;
}