using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GmailCalendarNotifier;

/// <summary>Ícono de la app (Assets/app.ico) para las ventanas WPF y para el tray.</summary>
internal static class Branding
{
    private static readonly Uri IconUri = new("pack://application:,,,/Assets/app.ico", UriKind.Absolute);
    private static ImageSource? _wpfIcon;

    /// <summary>Pone el ícono de la app en la barra de título / barra de tareas de la ventana.</summary>
    public static void ApplyIcon(System.Windows.Window window)
    {
        try
        {
            _wpfIcon ??= BitmapFrame.Create(IconUri, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            window.Icon = _wpfIcon;
        }
        catch (Exception ex)
        {
            Log.Exception("Branding.ApplyIcon", ex);
        }
    }

    /// <summary>Ícono para la bandeja del sistema, en el tamaño pequeño que pide Windows.</summary>
    public static Icon? LoadTrayIcon()
    {
        try
        {
            var info = System.Windows.Application.GetResourceStream(IconUri);
            if (info == null) return null;
            using var stream = info.Stream;
            return new Icon(stream, SystemInformation.SmallIconSize);
        }
        catch (Exception ex)
        {
            Log.Exception("Branding.LoadTrayIcon", ex);
            return null;
        }
    }
}
