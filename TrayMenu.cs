using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace GmailCalendarNotifier;

/// <summary>
/// Menú contextual de la bandeja con aspecto moderno: sigue el tema claro/oscuro de la app,
/// resalta con esquinas redondeadas, usa íconos Segoe Fluent y redondea el menú en Windows 11.
/// </summary>
internal sealed class TrayMenu : IDisposable
{
    private readonly ContextMenuStrip _menu = new();
    private readonly List<(ToolStripMenuItem Item, string Glyph)> _glyphItems = new();
    private readonly Font _font = new("Segoe UI", 9.75f);
    private readonly string? _iconFont = FindIconFont();

    public ContextMenuStrip Menu => _menu;

    public TrayMenu(Action showReminders, Action refresh, Action settings, Action exit)
    {
        _menu.Font = _font;
        _menu.ShowImageMargin = true;
        _menu.ShowCheckMargin = false;
        _menu.ImageScalingSize = SystemInformation.SmallIconSize;
        _menu.Padding = new Padding(4);
        _menu.MinimumSize = new Size(200, 0);

        Add("Show reminders", "\uE787", showReminders);   // Calendar
        Add("Refresh now", "\uE72C", refresh);            // Refresh
        _menu.Items.Add(new ToolStripSeparator());
        Add("Settings…", "\uE713", settings);             // Settings
        _menu.Items.Add(new ToolStripSeparator());
        Add("Exit", "\uE7E8", exit);                      // Power

        _menu.HandleCreated += (_, _) => RoundCorners(_menu.Handle);

        ApplyTheme();
    }

    private void Add(string text, string glyph, Action onClick)
    {
        var item = new ToolStripMenuItem(text) { Padding = new Padding(6, 7, 6, 7) };
        item.Click += (_, _) => onClick();
        _menu.Items.Add(item);
        _glyphItems.Add((item, glyph));
    }

    /// <summary>Recolorea el menú con la paleta del tema actual.</summary>
    public void ApplyTheme()
    {
        var bg = ThemeManager.GetDrawingColor("SurfaceBrush", Color.White);
        var fg = ThemeManager.GetDrawingColor("TextBrush", Color.Black);
        var hover = ThemeManager.GetDrawingColor("SurfaceHoverBrush", Color.Gainsboro);
        var border = ThemeManager.GetDrawingColor("BorderStrongBrush", Color.Silver);
        var separator = ThemeManager.GetDrawingColor("BorderSubtleBrush", Color.Gainsboro);

        _menu.BackColor = bg;
        _menu.ForeColor = fg;
        _menu.Renderer = new TrayMenuRenderer(bg, hover, border, separator, fg);

        foreach (ToolStripItem item in _menu.Items)
            item.ForeColor = fg;

        foreach (var (item, glyph) in _glyphItems)
        {
            var old = item.Image;
            item.Image = RenderGlyph(glyph, fg);
            old?.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var (item, _) in _glyphItems) item.Image?.Dispose();
        _menu.Dispose();
        _font.Dispose();
    }

    // ------------------------------------------------------------------

    private Image? RenderGlyph(string glyph, Color color)
    {
        if (_iconFont == null) return null;

        int px = SystemInformation.SmallIconSize.Width;
        var bmp = new Bitmap(px, px);
        using var g = Graphics.FromImage(bmp);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var font = new Font(_iconFont, px * 0.75f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(color);
        using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(glyph, font, brush, new RectangleF(0, 0, px, px), fmt);
        return bmp;
    }

    private static string? FindIconFont()
    {
        try
        {
            using var fonts = new InstalledFontCollection();
            var names = fonts.Families.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
                if (names.Contains(candidate)) return candidate;
        }
        catch { /* sin íconos: el menú funciona igual */ }
        return null;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private static void RoundCorners(IntPtr hwnd)
    {
        if (Environment.OSVersion.Version.Build < 22000) return;
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));
    }

    private static GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // ------------------------------------------------------------------

    private sealed class TrayMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly Color _bg, _hover, _border, _separator, _text;
        private readonly bool _round = Environment.OSVersion.Version.Build >= 22000;

        public TrayMenuRenderer(Color bg, Color hover, Color border, Color separator, Color text)
            : base(new ProfessionalColorTable())
        {
            _bg = bg; _hover = hover; _border = border; _separator = separator; _text = text;
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var brush = new SolidBrush(_bg);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            using var pen = new Pen(_border);
            if (_round)
            {
                using var path = RoundedRect(r, 8);
                g.DrawPath(pen, path);
            }
            else
            {
                g.DrawRectangle(pen, r);
            }
        }

        // Sin la franja gris detrás de los íconos.
        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;

            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(2, 1, e.Item.Width - 5, e.Item.Height - 3);
            using var path = RoundedRect(r, 6);
            using var brush = new SolidBrush(_hover);
            g.FillPath(brush, path);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(_separator);
            e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = _text;
            base.OnRenderItemText(e);
        }
    }
}
