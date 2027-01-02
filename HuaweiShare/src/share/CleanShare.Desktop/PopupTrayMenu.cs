using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace CleanShare.Desktop;

// Keep the native context menu for focus, dismissal and keyboard navigation.
// Each setting is a single checkable menu item, including its switch.
internal sealed class TrayMenu : ContextMenuStrip
{
    private enum Kind { Open, Setting, Exit, Command }
    private readonly Font labelFont = new(PopupTheme.Typeface, 9f);
    private readonly Bitmap nearbyIcon = ShareArtwork.LoadGlyph(ShareIcons.Nearby);
    private readonly Bitmap exitGlyph = ShareArtwork.LoadGlyph("exit.png");
    private PopupTheme theme = PopupTheme.Current;
    private Icon? logo;
    internal readonly ToolStripMenuItem OpenPanel = new Row("打开华为分享", Kind.Open);
    internal readonly ToolStripMenuItem Nearby = new Row("附近分享", Kind.Command) { Name = "\uE701" };
    internal readonly ToolStripMenuItem History = new Row("传输记录", Kind.Command) { Name = "\uE81C" };
    internal readonly ToolStripMenuItem DirectoryItem = new Row("打开接收目录", Kind.Command) { Name = "\uE8B7" };
    internal readonly ToolStripMenuItem Paste = new Row("分享剪贴板内容", Kind.Command) { Name = "\uE8C8" };
    internal readonly ToolStripMenuItem Receiving = new Row("后台接收附近分享", Kind.Setting) { CheckOnClick = true };
    internal readonly ToolStripMenuItem Startup = new Row("开机自动启动", Kind.Setting) { CheckOnClick = true };
    internal readonly ToolStripMenuItem Settings = new Row("设置", Kind.Command) { Name = "\uE713" };
    internal readonly ToolStripMenuItem CheckUpdates = new Row("检查更新", Kind.Command) { Name = "\uE72C" };
    internal readonly ToolStripMenuItem Quit = new Row("退出华为分享", Kind.Exit);

    internal TrayMenu()
    {
        DropShadowEnabled = false;
        ShowImageMargin = ShowCheckMargin = false;
        Font = labelFont;
        Items.AddRange(new ToolStripItem[] { OpenPanel, new ToolStripSeparator(),
            Nearby, History, Paste, DirectoryItem, new ToolStripSeparator(),
            Receiving, Startup, Settings, CheckUpdates, new ToolStripSeparator(), Quit });
        ApplyTheme(theme);
        MeasureRows();
    }

    internal void ApplyTheme(PopupTheme colors)
    {
        theme = colors;
        BackColor = UiMotion.Lerp(theme.Canvas, theme.Card, theme.IsDark ? .32f : .94f);
        ForeColor = theme.Text;
        Renderer = new PopupMenuRenderer(theme);
        PopupControls.ApplyWindowFrame(this, colors);
        Invalidate();
    }

    protected override void OnOpening(CancelEventArgs e)
    {
        base.OnOpening(e);
        if (!e.Cancel) MeasureRows();
    }

    private void MeasureRows()
    {
        int D(int n) => LogicalToDeviceUnits(n);

        logo?.Dispose();
        logo = ShareIcons.Launcher(D(16));
        int label = TextRenderer.MeasureText(Receiving.Text, Font, Size.Empty, TextFormatFlags.NoPadding).Width;
        int width = Math.Max(D(188), label + D(68));
        int height = Math.Max(D(30), Font.Height + D(8));
        SuspendLayout();
        Padding = new Padding(0, D(4), 0, D(4));
        MinimumSize = MaximumSize = new Size(width, 0);
        foreach (ToolStripItem item in Items)
        {
            item.AutoSize = false;
            item.Margin = item.Padding = Padding.Empty;
            item.Size = new Size(width, item is ToolStripSeparator ? D(7) : height);
        }
        ResumeLayout();
    }

    private sealed class Row(string title, Kind kind) : ToolStripMenuItem(title)
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Owner is not TrayMenu menu) return;
            int D(int n) => menu.LogicalToDeviceUnits(n);
            var theme = menu.theme;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int x = D(14), middle = Height / 2;
            var ink = Enabled ? theme.Text : UiMotion.Lerp(menu.BackColor, theme.Text, .53f);
            var label = Enabled && Selected ? theme.Accent : ink;
            if (kind == Kind.Setting)
                ShareRow.DrawSwitch(g, Width - x, middle, menu.DeviceDpi, menu.BackColor, theme, Checked, Enabled);
            else
            {
                if (kind == Kind.Open && menu.logo is { } icon)
                    g.DrawIconUnstretched(icon, new Rectangle(x, middle - icon.Height / 2, icon.Width, icon.Height));
                if (kind == Kind.Exit)
                {
                    int edge = D(18);
                    var area = new Rectangle(x + D(8) - edge / 2, middle - edge / 2, edge, edge);
                    PopupControls.DrawTinted(g, menu.exitGlyph, area, label);
                }
                if (this == menu.Nearby)
                    ShareIcons.Draw(g, menu.nearbyIcon,
                        new Rectangle(x, middle - D(8), D(16), D(16)));
                else if (kind == Kind.Command && !string.IsNullOrEmpty(Name))
                    DesktopSymbol.Draw(g, Name!, new(x - D(2), 0, D(20), Height), label, 10f);
                x += D(24);
            }
            int right = Width - D(kind == Kind.Setting ? 50 : 14);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, right - x, Height), label,
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { logo?.Dispose(); nearbyIcon.Dispose(); exitGlyph.Dispose(); labelFont.Dispose(); }
        base.Dispose(disposing);
    }
}
