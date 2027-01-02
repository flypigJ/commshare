using CommShare.Desktop;
using System.Drawing.Imaging;

namespace CommShare;

internal static partial class PopupChecks
{
    // Exercise a real layered child, without taking over Explorer's network slot.
    private static void CheckIndicator(string directory)
    {
        Directory.CreateDirectory(directory);
        CheckSignalArtwork(directory);
        foreach (int size in new[] { 16, 20, 24, 32, 40 })
        {
            var horizontal = new Rectangle(-60 * size, -3 * size, 60 * size, 3 * size);
            var vertical = new Rectangle(-3 * size, -60 * size, 3 * size, 60 * size);
            if (!ShellLayout.TryTrayEntry(horizontal, size, out var x) || x != new Point(-2 * size, -3 * size / 2) ||
                !ShellLayout.TryTrayEntry(vertical, size, out var y) || y != new Point(-3 * size / 2, -2 * size) ||
                ShellLayout.TryTrayEntry(vertical with { Width = 1 }, size, out _) ||
                ShellLayout.TryTrayEntry(horizontal with { Height = 1 }, size, out _))
                throw new Exception($"Unexpected tray lookup at glyph size {size}.");
        }
        // DoEvents without an Application.Run loop can remove the context
        // before an async layout result returns to the UI thread.
        using var ui = new WindowsFormsSynchronizationContext();
        var work = Screen.PrimaryScreen!.WorkingArea;
        using var bar = new Form
        {
            FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual,
            ShowInTaskbar = false, BackColor = Color.FromArgb(28, 28, 28),
            ClientSize = new Size(96, 64), Location = new Point(work.Left + 120, work.Top + 100)
        };
        var native = new Rectangle(32, 16, 32, 32);
        bar.Paint += (_, e) => e.Graphics.FillEllipse(Brushes.Magenta, Rectangle.Inflate(native, 0, -4));
        SetWindowLong(bar.Handle, -20, GetWindowLong(bar.Handle, -20) | 0x08000000);
        bar.Show();
        bar.TopMost = true;
        Pump(120);
        SynchronizationContext.SetSynchronizationContext(ui);
        var slot = bar.RectangleToScreen(native);
        var expected = ShellIndicator.IconBounds(slot);
        var center = new Point(slot.Left + slot.Width / 2, slot.Top + slot.Height / 2);
        var target = WindowFromPoint(center);
        if (target != bar.Handle) throw new Exception("The simulated network slot is covered before the indicator starts.");
        void WaitForVisibility(ShellIndicator layer, bool visible)
        {
            long deadline = Environment.TickCount64 + 3000;
            while (layer.Visible != visible && Environment.TickCount64 < deadline) Pump(20);
            if (layer.Visible != visible)
                throw new Exception($"Expected visible={visible} for {slot}. Tray={bar.Handle}, hit={WindowFromPoint(center)}.");
        }

        var latestSlot = slot;
        var slotGate = new object();
        int reads = 0;
        using var indicator = new ShellIndicator(() => bar.Handle, _ =>
        {
            Rectangle snapshot;
            lock (slotGate) snapshot = latestSlot;
            // Simulate an Explorer accessibility query taking longer than the hover animation.
            if (Interlocked.Increment(ref reads) > 1) Thread.Sleep(650);
            return snapshot;
        });
        var phone = new SignalFrame(4, null, "phone", false, Traffic.Download);
        indicator.UpdateSignal(phone);
        WaitForVisibility(indicator, true);
        if (indicator.Bounds != expected || expected.Width != 44 || expected.Height != 32)
            throw new Exception($"Invalid network bounds: {indicator.Bounds}, expected {expected}.");

        void Check(int level, string name)
        {
            bar.BackColor = Color.FromArgb(level, level, level);
            bar.Refresh();
            Pump(145);
            using var capture = new Bitmap(bar.ClientSize.Width, bar.ClientSize.Height);
            using (var graphics = Graphics.FromImage(capture))
                graphics.CopyFromScreen(bar.PointToScreen(Point.Empty), Point.Empty, bar.ClientSize);
            capture.Save(Path.Combine(directory, name + ".png"), ImageFormat.Png);
            int stale = 0, oldGlyph = 0, signal = 0, first = native.Bottom, last = native.Top;
            for (int y = native.Top; y < native.Bottom; y++)
            for (int x = native.X - 6; x < native.Right + 6; x++)
            {
                var c = capture.GetPixel(x, y);
                if (level < 128 ? c.R < level - 2 : c.R > level + 2) stale++;
                if (c.R - c.G > 20 || c.B - c.G > 20) oldGlyph++;
                if (Math.Abs(c.R - level) > 100)
                {
                    signal++;
                    first = Math.Min(first, y);
                    last = Math.Max(last, y);
                }
            }
            Console.WriteLine($"{name} stale={stale}, underlying={oldGlyph}, signal={signal}, rows={first}..{last}");
            if (last - first + 1 is < 22 or > 24 || Math.Abs(first + last + 1 - native.Top - native.Bottom) > 1)
                throw new Exception($"The signal must be centered and fit the 24px volume glyph at {name}.");
            int surface = capture.GetPixel(native.Left + native.Width / 2, native.Top + 3).R;
            var hit = WindowFromPoint(center);
            if (stale != 0 || oldGlyph != 0 || signal < 150 || Math.Abs(surface - level) > 2 || hit != target)
                throw new Exception($"Unexpected surface {surface}/{level} or hit target {hit}/{target} at {name}.");
        }
        Check(28, "idle");
        Check(43, "hover");
        Check(236, "light");
        Check(28, "restored");

        // Simulate auto-hide motion while the locator still holds the old screen position.
        for (int step = 0; step < 6; step++)
        {
            bar.Top += 7;
            slot = bar.RectangleToScreen(native);
            lock (slotGate) latestSlot = slot;
            expected = ShellIndicator.IconBounds(slot);
            if (!indicator.Visible || indicator.Bounds != expected)
                throw new Exception($"Indicator did not move with its parent. Expected {expected}, got {indicator.Bounds}.");
            Pump(40);
        }
        Pump(725);
        if (!indicator.Visible || indicator.Bounds != expected)
            throw new Exception($"A stale layout result moved the indicator. Expected {expected}, got {indicator.Bounds}.");
        center = new Point(slot.Left + slot.Width / 2, slot.Top + slot.Height / 2);
        Check(28, "moved");

        // Explorer may omit a hidden slot for many polls. On reveal the
        // painted child must already be covering the original glyph.
        var shown = bar.Location;
        bar.Top = Screen.FromPoint(shown).Bounds.Bottom;
        lock (slotGate) latestSlot = Rectangle.Empty;
        Pump(3400);
        if (!indicator.Visible || indicator.Bounds != ShellIndicator.IconBounds(bar.RectangleToScreen(native)))
            throw new Exception("Auto-hide detached the painted signal from the taskbar.");
        bar.Location = shown;
        if (!indicator.Visible || indicator.Bounds != expected)
            throw new Exception("Signal missing on the first frame of taskbar reveal.");
        lock (slotGate) latestSlot = slot;

        indicator.UpdateSignal(phone with { Network = "wifi" });
        Present();
        if (indicator.Visible || WindowFromPoint(center) != target)
            throw new Exception("Wi-Fi did not restore the native button.");

        // Test left and right taskbars without moving the user's Explorer window.
        foreach (var side in new[] { "left", "right" })
        {
            native = new Rectangle(32, 240, 32, 32);
            bar.Bounds = new Rectangle(side == "left" ? work.Left + 16 : work.Right - 112, work.Top + 16, 96, 360);
            bar.Refresh();
            Pump(120);
            var bounds = bar.Bounds;
            slot = bar.RectangleToScreen(native);
            center = new Point(slot.Left + 16, slot.Top + 16);
            target = WindowFromPoint(center);
            using var vertical = new ShellIndicator(() => bar.Handle, tray =>
                ShellLayout.TryTrayEntry(bounds, slot.Height, out _) ? slot : Rectangle.Empty);
            vertical.UpdateSignal(phone);
            WaitForVisibility(vertical, true);
            if (vertical.Bounds != ShellIndicator.IconBounds(slot))
                throw new Exception($"Missing signal on {side} taskbar.");
            Check(28, side);
            using var cover = new Form
            {
                FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual,
                ShowInTaskbar = false, Bounds = vertical.Bounds
            };
            SetWindowLong(cover.Handle, -20, GetWindowLong(cover.Handle, -20) | 0x08000000);
            cover.Show();
            cover.TopMost = true;
            bar.TopMost = false;
            cover.BringToFront();
            Pump(90);
            if (WindowFromPoint(center) != cover.Handle)
                throw new Exception($"The cover is not on top at {center}: cover={cover.Handle}/{GetWindowLong(cover.Handle,-20):X8} " +
                    $"tray={bar.Handle}/{GetWindowLong(bar.Handle,-20):X8} hit={WindowFromPoint(center)}.");
            WaitForVisibility(vertical, false);
            bar.TopMost = true;
            cover.Hide();
            WaitForVisibility(vertical, true);
        }
    }
}
