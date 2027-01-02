using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace CommShare.Desktop;

// Keep the native context menu for focus, dismissal and keyboard navigation.
// Each setting is a single checkable menu item, including its switch.
internal sealed class TrayMenu : ContextMenuStrip
{
    private enum Kind { Open, Setting, Update, Exit }
    private readonly Font labelFont = new(PopupTheme.Typeface, 9f);
    private readonly Bitmap exitGlyph = SignalArtwork.LoadGlyph("exit.png");
    private PopupTheme theme = PopupTheme.Current;
    private Icon? logo;
    private readonly UsageRow usage = new() { Available = false };
    internal readonly ToolStripMenuItem OpenPanel = new Row("打开通信共享", Kind.Open);
    internal readonly ToolStripMenuItem Offline = new Row("无网时连接已配对手机", Kind.Setting);
    internal readonly ToolStripMenuItem Login = new Row("登录后自动连接", Kind.Setting);
    internal readonly ToolStripMenuItem RememberRoute = new Row("记住上次网络选择", Kind.Setting);
    internal readonly ToolStripMenuItem CheckUpdates = new Row("检查更新", Kind.Update);
    internal readonly ToolStripMenuItem Quit = new Row("退出", Kind.Exit);

    internal TrayMenu()
    {
        DropShadowEnabled = false;
        ShowImageMargin = ShowCheckMargin = false;
        Font = labelFont;
        Offline.ToolTipText = "开盖、唤醒或断网时自动连接，可能使用手机流量。";
        RememberRoute.ToolTipText = "下次连接时沿用上次手动选择的自动切换、Wi-Fi 或移动数据。";
        Items.AddRange(new ToolStripItem[] { OpenPanel, usage, new ToolStripSeparator(), Offline, Login, RememberRoute,
            new ToolStripSeparator(), CheckUpdates, Quit });
        ApplyTheme(theme);
        MeasureRows();
    }

    internal void SetUsage(LinkUsage? counts, bool connected)
    {
        usage.Available = counts.HasValue;
        if (counts is { } current) usage.Update(current, connected);
    }

    internal void SetState(AutoConnectMode mode, bool paired, bool atLogin, bool rememberRoute,
        bool connectAtLogin)
    {
        Offline.Checked = mode == AutoConnectMode.Offline;
        Offline.Enabled = paired || Offline.Checked;
        Login.Text = mode == AutoConnectMode.Off && (!atLogin || connectAtLogin) ? "登录后自动连接" : "登录后自动启动";
        Login.Checked = atLogin;
        Login.Enabled = paired || atLogin;
        RememberRoute.Checked = rememberRoute;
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
        if (logo?.Width == D(16)) return;
        logo?.Dispose();
        logo = SignalArtwork.TrayIcon(new Size(D(16), D(16)));
        int label = TextRenderer.MeasureText(Offline.Text, Font, Size.Empty, TextFormatFlags.NoPadding).Width;
        int width = Math.Max(D(188), label + D(68));
        int height = Math.Max(D(30), Font.Height + D(8));
        SuspendLayout();
        Padding = new Padding(0, D(4), 0, D(4));
        MinimumSize = MaximumSize = new Size(width, 0);
        foreach (ToolStripItem item in Items)
        {
            item.AutoSize = false;
            item.Margin = item.Padding = Padding.Empty;
            // WinForms insets a static label by four logical pixels on either side.
            item.Size = item == usage ? new Size(width - D(8), Math.Max(D(42), Font.Height * 2 + D(6))) :
                new Size(width, item is ToolStripSeparator ? D(7) : height);
        }
        ResumeLayout();
    }

    // A read-only summary, skipped by menu keyboard navigation.
    private sealed class UsageRow : ToolStripLabel
    {
        private string title = "", total = "", sent = "", received = "";

        internal void Update(LinkUsage counts, bool connected)
        {
            title = connected ? "本次流量" : "上次流量";
            total = counts.Total;
            sent = LinkUsage.Format(counts.Uploaded);
            received = LinkUsage.Format(counts.Downloaded);
            AccessibleName = $"{title} {total}，上传 {sent}，下载 {received}";
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Owner is not TrayMenu menu) return;
            int inset = menu.LogicalToDeviceUnits(14);
            var box = new Rectangle(inset - Bounds.Left, 0, menu.ClientSize.Width - inset * 2, Height / 2);
            const TextFormatFlags left = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
            const TextFormatFlags right = left | TextFormatFlags.Right;
            TextRenderer.DrawText(e.Graphics, title, Font, box, menu.theme.Text, left);
            TextRenderer.DrawText(e.Graphics, total, Font, box, menu.theme.Text, right);
            box.Y += box.Height;
            TextRenderer.DrawText(e.Graphics, "↑ " + sent, Font, box, menu.theme.Muted, left);
            TextRenderer.DrawText(e.Graphics, "↓ " + received, Font, box, menu.theme.Muted, right);
        }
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
            {
                DrawSwitch(g, menu, Width - x, middle, ink);
            }
            else
            {
                if (kind == Kind.Open && menu.logo is { } icon)
                    g.DrawIconUnstretched(icon, new Rectangle(x, middle - icon.Height / 2, icon.Width, icon.Height));
                if (kind == Kind.Update)
                {
                    var frame = g.Save();
                    g.TranslateTransform(x + D(8), middle);
                    float scale = D(12) / 16f;
                    g.ScaleTransform(scale, scale);
                    using var pen = new Pen(label, 1.9f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    PopupControls.DrawRefresh(g, pen);
                    g.Restore(frame);
                }
                if (kind == Kind.Exit)
                {
                    int edge = D(18);
                    var area = new Rectangle(x + D(8) - edge / 2, middle - edge / 2, edge, edge);
                    PopupControls.DrawTinted(g, menu.exitGlyph, area, label);
                }
                x += D(24);
            }
            int right = Width - D(kind == Kind.Setting ? 50 : 14);
            const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding |
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, right - x, Height), label, flags);
        }

        private void DrawSwitch(Graphics g, TrayMenu menu, int right, int mid, Color ink)
        {
            int D(int n) => menu.LogicalToDeviceUnits(n);
            int h = D(16), w = D(28), diameter = D(10);
            var track = new Rectangle(right - w, mid - h / 2, w, h);
            var off = UiMotion.Lerp(menu.BackColor, ink, Enabled ? .71f : .74f);
            if (Checked)
            {
                using var fill = new SolidBrush(menu.theme.Accent);
                g.FillRoundedRectangle(fill, track, new Size(h, h));
            }
            else
            {
                float stroke = menu.DeviceDpi / 96f;
                using var edge = new Pen(off, stroke);
                var outline = RectangleF.Inflate(track, -stroke / 2, -stroke / 2);
                g.DrawRoundedRectangle(edge, outline, new SizeF(outline.Height, outline.Height));
            }
            int inset = (h - diameter) / 2;
            using var knob = new SolidBrush(Checked ? menu.BackColor : off);
            g.FillEllipse(knob, Checked ? right - inset - diameter : track.X + inset,
                mid - diameter / 2, diameter, diameter);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { logo?.Dispose(); exitGlyph.Dispose(); labelFont.Dispose(); }
        base.Dispose(disposing);
    }
}
