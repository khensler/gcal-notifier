using System.Windows;
using System.Windows.Controls;

namespace GmailCalendarNotifier;

/// <summary>Reemplazo del MessageBox nativo: hereda el tema claro/oscuro de la app.</summary>
public partial class MessageDialog : Window
{
    private MessageDialog(string message, string caption, MessageBoxImage image)
    {
        InitializeComponent();
        ThemeManager.Register(this);

        CaptionText.Text = caption;
        MessageText.Text = message;

        var (glyph, brushKey) = image switch
        {
            MessageBoxImage.Warning => ("!", "WarningBrush"),
            MessageBoxImage.Error => ("×", "DangerBrush"),
            _ => ("i", "AccentBrush"),
        };
        IconText.Text = glyph;
        IconText.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
    }

    /// <summary>Muestra el diálogo (modal). Con propietario visible se centra sobre él.</summary>
    public static void Show(Window? owner, string message, string caption,
        MessageBoxImage image = MessageBoxImage.Information)
    {
        var dlg = new MessageDialog(message, caption, image);

        if (owner != null && owner.IsLoaded && owner.IsVisible)
        {
            dlg.Owner = owner;
            dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dlg.Topmost = true;
        }

        dlg.ShowDialog();
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => Close();
}
