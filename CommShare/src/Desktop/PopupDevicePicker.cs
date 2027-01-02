using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace CommShare.Desktop;

// A fixed-height strip keeps the pairing actions in place as discovery updates.
internal sealed class DevicePicker : Panel
{
    private const int PageSize = 2;
    private readonly Bitmap phone = SignalArtwork.LoadGlyph("phone.png");
    private readonly Font nameFont = new(PopupTheme.Typeface, 9f, FontStyle.Bold);
    private readonly Font compactFont = new(PopupTheme.Typeface, 8f, FontStyle.Bold);
    private readonly Font hintFont = new(PopupTheme.Typeface, 8.25f);
    private readonly ToolTip names = new();
    private readonly PhoneChoice[] choices;
    private readonly PageButton previous, next;
    private NearbyDevice[] options = [];
    private string? preferredAddress;
    private string placeholder = "正在搜索";
    private PopupTheme theme = PopupTheme.Current;
    private int page;

    internal NearbyDevice? SelectedItem { get; private set; }
    internal event Action? SelectionChanged;
    private int Start => page * PageSize;
    private int LastPage => Math.Max(0, options.Length - 1) / PageSize;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal PopupTheme Theme
    {
        set { theme = value; BackColor = value.Canvas; Invalidate(true); }
    }

    internal DevicePicker()
    {
        DoubleBuffered = true;
        TabStop = false;
        AccessibleRole = AccessibleRole.Grouping;
        AccessibleName = "附近的手机";
        previous = new PageButton(this, -1, "上一页");
        next = new PageButton(this, 1, "下一页");
        choices = [new PhoneChoice(this, 0), new PhoneChoice(this, 1)];
        Height = LogicalToDeviceUnits(PhoneAvatar.TopInset) + LogicalToDeviceUnits(PhoneAvatar.Side) +
            LogicalToDeviceUnits(PhoneAvatar.NameHeight) + LogicalToDeviceUnits(PhoneAvatar.CaptionHeight);
        Controls.AddRange([previous, .. choices, next]);
        BindPage();
    }

    internal void SetOptions(NearbyDevice[] phones, string hint)
    {
        if (options.SequenceEqual(phones) && placeholder == hint) return;
        // Names and sort order may change during a scan. Keep the same address in view.
        string? anchor = SelectedItem?.Address ?? options.ElementAtOrDefault(Start)?.Address;
        options = phones;
        placeholder = hint;
        int index = Array.FindIndex(phones, p => p.Address == anchor);
        page = index >= 0 ? index / PageSize : Math.Min(page, LastPage);
        if (!phones.Any(p => p.Address == preferredAddress))
            preferredAddress = phones is [var only] ? only.Address : null;
        BindPage();
    }

    private string Caption(NearbyDevice? phone)
    {
        if (phone is null) return placeholder;
        // Keep the distinguishing digits visible even when the phone name is ellipsized.
        if (options.Any(other => other.Address != phone.Address &&
                string.Equals(other.Name, phone.Name, StringComparison.CurrentCultureIgnoreCase)))
            return "附近 · " + phone.Address[^5..];
        return "附近的手机";
    }

    private void BindPage()
    {
        var before = SelectedItem;
        // The pair button must never act on a phone hidden on another page.
        SelectedItem = null;
        SuspendLayout();
        try
        {
            previous.Visible = next.Visible = LastPage > 0;
            previous.Enabled = page > 0;
            next.Enabled = page < LastPage;
            for (int i = 0; i < choices.Length; ++i)
            {
                var device = options.ElementAtOrDefault(Start + i);
                bool selected = device != null && device.Address == preferredAddress;
                if (selected) SelectedItem = device;
                choices[i].Bind(device, selected);
            }
        }
        finally { ResumeLayout(true); }
        if (before != SelectedItem) SelectionChanged?.Invoke();
    }

    private void MovePage(int direction)
    {
        int target = Math.Clamp(page + direction, 0, LastPage);
        if (target == page) return;
        page = target;
        BindPage();
        choices[0].Focus();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (Controls.Count < PageSize + 2) return;
        int edge = LastPage > 0 ? LogicalToDeviceUnits(18) : 0;
        int width = Math.Max(0, ClientSize.Width - edge * 2);
        int count = Math.Clamp(options.Length - Start, 1, PageSize);
        previous.Bounds = new Rectangle(0, 0, edge, Height);
        next.Bounds = new Rectangle(ClientSize.Width - edge, 0, edge, Height);
        for (int i = 0; i < count; ++i)
            choices[i].Bounds = Rectangle.FromLTRB(edge + width * i / count, 0, edge + width * (i + 1) / count, Height);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (LastPage > 0 && keyData is Keys.PageUp or Keys.PageDown)
        {
            MovePage(keyData == Keys.PageUp ? -1 : 1);
            return true;
        }
        if (options.Length > 1 && keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down)
        {
            int current = Array.FindIndex(choices, c => c.Focused);
            if (current >= 0)
            {
                int step = keyData is Keys.Left or Keys.Up ? -1 : 1;
                int index = Math.Clamp(Start + current + step, 0, options.Length - 1);
                preferredAddress = options[index].Address;
                page = index / PageSize;
                BindPage();
                choices[index % PageSize].Focus();
                return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // A RadioButton may send Click just because focus moved to it on a page change.
    // Only an explicit click or navigation key should change the pairing target.
    private sealed class PhoneChoice : CheckBox
    {
        private readonly DevicePicker picker;
        private readonly int slot;
        private string hint = "";
        private bool hovering;

        internal PhoneChoice(DevicePicker picker, int slot)
        {
            this.picker = picker;
            this.slot = slot;
            AutoCheck = AutoSize = UseMnemonic = false;
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
            Margin = Padding.Empty;
            Click += (_, _) =>
            {
                picker.preferredAddress = picker.options[picker.Start + slot].Address;
                picker.BindPage();
            };
        }

        internal void Bind(NearbyDevice? device, bool selected)
        {
            Visible = device != null || slot == 0;
            Enabled = device != null && picker.options.Length > 1;
            Checked = selected;
            TabStop = Enabled;
            Text = device?.Name ?? "附近的手机";
            hint = picker.Caption(device);
            AccessibleName = Text + "，" + hint;
            AccessibleRole = Enabled ? AccessibleRole.RadioButton : AccessibleRole.StaticText;
            picker.names.SetToolTip(this, Enabled ? Text : null);
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovering = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovering = false; Invalidate(); }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (keyData == Keys.Enter) { OnClick(EventArgs.Empty); return true; }
            return base.ProcessDialogKey(keyData);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            int D(int n) => LogicalToDeviceUnits(n);
            var g = e.Graphics;
            var theme = picker.theme;
            g.Clear(theme.Canvas);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool selected = Enabled && Checked;
            int top = D(PhoneAvatar.TopInset), side = D(PhoneAvatar.Side), nameHeight = D(PhoneAvatar.NameHeight);
            var box = new Rectangle((Width - side) / 2, top, side, side);
            PhoneAvatar.DrawGlyph(g, picker.phone, box, selected || (Enabled && hovering) ? theme.Accent : theme.Muted);
            if (selected)
            {
                int cx = box.Right - D(6), cy = box.Bottom - D(6);
                using var cutout = new SolidBrush(theme.Canvas);
                using var fill = new SolidBrush(theme.Primary);
                g.FillEllipse(cutout, cx - D(7), cy - D(7), D(14), D(14));
                g.FillEllipse(fill, cx - D(6), cy - D(6), D(12), D(12));
                using var check = new Pen(theme.OnPrimary, 1.2f * DeviceDpi / 96f)
                    { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLines(check, new Point[] { new(cx - D(3), cy), new(cx - D(1), cy + D(2)), new(cx + D(3), cy - D(2)) });
            }
            const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding |
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
            int x = Enabled ? D(4) : 0, w = Math.Max(1, Width - 2 * x);
            var font = Enabled && TextRenderer.MeasureText(g, Text, picker.nameFont,
                new Size(int.MaxValue, nameHeight), flags & ~TextFormatFlags.EndEllipsis).Width > w
                ? picker.compactFont : picker.nameFont;
            TextRenderer.DrawText(g, Text, font, new Rectangle(x, top + side, w, nameHeight),
                selected ? theme.Accent : theme.Text, flags);
            TextRenderer.DrawText(g, hint, picker.hintFont, new Rectangle(x, top + side + nameHeight, w,
                D(PhoneAvatar.CaptionHeight)), theme.Muted, flags);
            if (Focused && ShowFocusCues)
            {
                using var focus = new Pen(theme.Accent, D(1));
                g.DrawRoundedRectangle(focus, Rectangle.Inflate(ClientRectangle, -D(1), -D(1)), new Size(D(12), D(12)));
            }
        }
    }

    private sealed class PageButton : Button
    {
        private readonly DevicePicker picker;
        private readonly int direction;

        internal PageButton(DevicePicker picker, int direction, string label)
        {
            this.picker = picker;
            this.direction = direction;
            Text = AccessibleName = label;
            DoubleBuffered = true;
            Margin = Padding.Empty;
            Cursor = Cursors.Hand;
            Click += (_, _) => picker.MovePage(direction);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var theme = picker.theme;
            var g = e.Graphics;
            g.Clear(theme.Canvas);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int x = Width / 2, y = Height / 2, d = LogicalToDeviceUnits(2) * direction;
            using var pen = new Pen(!Enabled ? theme.Card : Focused ? theme.Accent : theme.Muted, 1.5f * DeviceDpi / 96f)
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(pen, new Point[] { new(x - d, y - 2*d), new(x + d, y), new(x - d, y + 2*d) });
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { phone.Dispose(); nameFont.Dispose(); compactFont.Dispose(); hintFont.Dispose(); names.Dispose(); }
        base.Dispose(disposing);
    }
}
