using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Application = System.Windows.Application;

namespace GmailCalendarNotifier;

/// <summary>
/// Tema de la app: "System" (sigue a Windows), "Light" u "Dark".
/// Carga los estilos (Themes/Controls.xaml), intercambia la paleta (Light.xaml ↔ Dark.xaml) en caliente y
/// ajusta la barra de título nativa (modo oscuro + color de fondo en Windows 11).
/// </summary>
public static class ThemeManager
{
    public const string SystemMode = "System";
    public const string Light = "Light";
    public const string Dark = "Dark";

    private static string _mode = SystemMode;
    private static bool _systemHookInstalled;
    private static ResourceDictionary? _themeDict;
    private static ResourceDictionary? _controlsDict;

    /// <summary>True si el tema efectivo actual es oscuro.</summary>
    public static bool IsDark { get; private set; }

    /// <summary>Se dispara después de aplicar un tema (útil para el menú del tray).</summary>
    public static event Action? ThemeChanged;

    public static string Normalize(string? mode) => mode switch
    {
        Light => Light,
        Dark => Dark,
        _ => SystemMode,
    };

    /// <summary>Aplica el tema guardado. Llamar una vez al arrancar, antes de crear ventanas.</summary>
    public static void Initialize(string? mode)
    {
        Apply(mode);

        if (!_systemHookInstalled)
        {
            _systemHookInstalled = true;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }
    }

    /// <summary>Cambia el tema (también se usa para previsualizar desde Settings).</summary>
    public static void Apply(string? mode)
    {
        _mode = Normalize(mode);
        bool dark = _mode == Dark || (_mode == SystemMode && SystemUsesDarkTheme());

        var app = Application.Current;
        if (app == null) return;

        var merged = app.Resources.MergedDictionaries;

        // Estilos de controles: se cargan una sola vez, por código, para no depender de App.xaml.
        if (_controlsDict == null)
        {
            _controlsDict = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Themes/Controls.xaml", UriKind.Absolute)
            };
            merged.Add(_controlsDict);
        }

        // Paleta de colores: se intercambia en caliente (los estilos usan DynamicResource).
        var dict = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Absolute)
        };
        int idx = _themeDict != null ? merged.IndexOf(_themeDict) : -1;
        if (idx >= 0) merged[idx] = dict;
        else merged.Insert(0, dict);
        _themeDict = dict;

        IsDark = dark;

        foreach (Window w in app.Windows)
            ApplyToWindow(w);

        ThemeChanged?.Invoke();
    }

    /// <summary>
    /// Registrar cada ventana en su constructor (después de InitializeComponent): le pone el
    /// ícono de la app y aplica la barra de título del tema actual en cuanto exista el handle nativo.
    /// </summary>
    public static void Register(Window window)
    {
        Branding.ApplyIcon(window);
        window.SourceInitialized += (_, _) => ApplyToWindow(window);
    }

    // ------------------------------------------------------------------
    //  Colores del tema actual (para código que dibuja con GDI+, p. ej. el menú del tray)
    // ------------------------------------------------------------------

    public static System.Drawing.Color GetDrawingColor(string brushKey, System.Drawing.Color fallback)
    {
        if (Application.Current?.TryFindResource(brushKey) is SolidColorBrush b)
        {
            var c = b.Color;
            return System.Drawing.Color.FromArgb(c.A, c.R, c.G, c.B);
        }
        return fallback;
    }

    // ------------------------------------------------------------------
    //  Detección del tema de Windows
    // ------------------------------------------------------------------

    private static bool SystemUsesDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (_mode != SystemMode) return;

        // SystemEvents llega en otro hilo: volver al dispatcher de la UI.
        Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            bool nowDark = SystemUsesDarkTheme();
            if (nowDark != IsDark) Apply(_mode);
        }));
    }

    // ------------------------------------------------------------------
    //  Barra de título nativa (DWM)
    // ------------------------------------------------------------------

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19; // Windows 10 1903–1909
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;     // Windows 10 2004+ y 11
    private const int DWMWA_BORDER_COLOR = 34;                // Windows 11
    private const int DWMWA_CAPTION_COLOR = 35;               // Windows 11
    private const int DWMWA_TEXT_COLOR = 36;                  // Windows 11

    private static void ApplyToWindow(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int dark = IsDark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref dark, sizeof(int));

            // Windows 11: que la barra de título tenga el mismo color que el fondo de la ventana.
            if (Environment.OSVersion.Version.Build >= 22000)
            {
                SetColorAttribute(hwnd, DWMWA_CAPTION_COLOR, "WindowBrush");
                SetColorAttribute(hwnd, DWMWA_TEXT_COLOR, "TextBrush");
                SetColorAttribute(hwnd, DWMWA_BORDER_COLOR, "BorderSubtleBrush");
            }
        }
        catch (Exception ex)
        {
            Log.Exception("ThemeManager.ApplyToWindow", ex);
        }
    }

    private static void SetColorAttribute(IntPtr hwnd, int attribute, string brushKey)
    {
        if (Application.Current?.TryFindResource(brushKey) is not SolidColorBrush b) return;
        var c = b.Color;
        int colorRef = c.R | (c.G << 8) | (c.B << 16); // COLORREF = 0x00BBGGRR
        DwmSetWindowAttribute(hwnd, attribute, ref colorRef, sizeof(int));
    }
}
