using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace CommShare.Desktop;

// The shell keeps its native button and handles all pointer input. This
// click-through layered child of Shell_TrayWnd is pre-attached while the taskbar
// is in Band 1 so DWM automatically promotes it into Band 6 whenever
// ControlCenterWindow opens, and keeps it hidden unless the verified phone route
// is active.
internal sealed class ShellIndicator : IDisposable
{
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 250 };
    private readonly System.Windows.Forms.Timer appearance = new() { Interval = 30 };
    private (Rectangle ClientBounds, nint Tray, Rectangle DisplayBounds) target;
    private (nint Tray, Point Origin) lastLookupPlacement;
    private (nint Tray, Point Origin) lastPlacement;
    private Rectangle renderedBounds;
    private bool sampling;
    private long fastUntil, nextSample, popupReadyAt;
    private Point lastCursor;
    private readonly Func<nint> findTray;
    private readonly Func<nint, Rectangle> findNetwork;
    private nint handle;
    private nint parentTray;
    private bool locating;
    private bool disposed;
    private bool popupFallback;
    private int transientEmptyCount;
    private (Color Top, Color Bottom) background;
    private SignalFrame frame;
    private SignalFrame rendered;

    internal bool Visible { get; private set; }
    internal Rectangle Bounds => Visible && GetWindowRect(handle, out var bounds)
        ? Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom) : Rectangle.Empty;

    internal ShellIndicator() : this(() => ShellLayout.FindWindow("Shell_TrayWnd", null), ShellLayout.FindNetwork) { }

    internal ShellIndicator(Func<nint> findTray, Func<nint, Rectangle> findNetwork)
    {
        this.findTray = findTray;
        this.findNetwork = findNetwork;
        refresh.Tick += (_, _) => Locate();
        appearance.Tick += (_, _) =>
        {
            if (target.Tray != 0) RefreshAppearance();
            else if (!locating)
            {
                nint tray = findTray();
                if (TryClientOrigin(tray, out var origin) && lastLookupPlacement != (tray, origin)) Locate();
            }
        };
        TryPreAttach();
    }

    internal void UpdateSignal(SignalFrame next)
    {
        frame = next;
        refresh.Enabled = frame.ShowOnTaskbar;
        appearance.Enabled = frame.ShowOnTaskbar;
        if (refresh.Enabled) Locate();
        else
        {
            transientEmptyCount = 0;
            HideWindow();
            if (handle == 0 || popupFallback) TryPreAttach();
        }
    }

    private void TryPreAttach()
    {
        if (disposed) return;
        nint tray = findTray();
        if (tray != 0) TryEnsureChild(tray, Point.Empty, new Size(16, 16));
    }

    private bool TryEnsureChild(nint tray, Point clientPt, Size size)
    {
        if (handle != 0 && !popupFallback && parentTray == tray && IsWindow(handle)) return true;
        if (tray == 0) return false;
        if (GetWindowBand(tray, out uint band) && band != 1) return false;
        HideAndDestroy();
        // WS_CHILD | WS_CLIPSIBLINGS (0x44000000, initially hidden),
        // WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TRANSPARENT (0x08080020).
        handle = CreateWindowExW(0x08080020, "Static", "", 0x44000000,
            clientPt.X, clientPt.Y, Math.Max(1, size.Width), Math.Max(1, size.Height),
            tray, 0, 0, 0);
        if (handle == 0)
        {
            parentTray = 0;
            return false;
        }
        parentTray = tray;
        popupFallback = false;
        return true;
    }

    private async void Locate()
    {
        if (locating || !frame.ShowOnTaskbar || disposed) return;
        locating = true;
        try
        {
            nint tray = findTray();
            if (!TryClientOrigin(tray, out var origin))
            {
                transientEmptyCount = 0;
                HideWindow();
                HideAndDestroy();
                return;
            }
            if (target.Tray != 0 && target.Tray != tray) HideWindow();
            lastLookupPlacement = (tray, origin);
            var area = await Task.Run(() => findNetwork(tray));
            if (disposed || !frame.ShowOnTaskbar) return;
            // The accessibility bounds are in screen coordinates. An in-flight
            // result from a sliding taskbar cannot establish a new client anchor.
            if (findTray() != tray)
            {
                transientEmptyCount = 0;
                HideWindow();
                HideAndDestroy();
                return;
            }
            if (!TryClientOrigin(tray, out var currentOrigin) || currentOrigin != origin)
                return;
            if (!area.IsEmpty && ShellLayout.Hit(area, tray))
            {
                transientEmptyCount = 0;
                var clientBounds = IconBounds(area);
                clientBounds.Offset(-origin.X, -origin.Y);
                target = (clientBounds, tray, Screen.FromRectangle(area).Bounds);
                appearance.Start();
                RefreshAppearance();
                return;
            }
            // A hidden taskbar has no reliable UI Automation glyph. Retain the
            // previously verified child so Explorer reveals it on its first frame.
            if (IsAttachedChildOffscreen(tray, origin)) return;
            // Ride through brief single-frame XAML hover/state animations without blinking,
            // while hiding immediately if another window covers the taskbar.
            if (target.Tray == tray && transientEmptyCount < 3)
            {
                transientEmptyCount++;
                RefreshAppearance();
                return;
            }
            transientEmptyCount = 0;
            HideWindow();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or Win32Exception or ArgumentException
            or UnauthorizedAccessException or InvalidCastException or InvalidComObjectException or NotSupportedException)
        {
            transientEmptyCount = 0;
            if (!disposed && (!TryClientOrigin(target.Tray, out var origin) ||
                !IsAttachedChildOffscreen(target.Tray, origin))) HideWindow();
        }
        finally { locating = false; }
    }

    // The firmware glyph is wider than the native square. Grow into the
    // padding on both sides without moving the original Wi-Fi button center.
    internal static Rectangle IconBounds(Rectangle slot) =>
        Rectangle.Inflate(slot, (int)Math.Round(slot.Width * 3 / 16d), 0);

    private bool IsAttachedChildOffscreen(nint tray, Point origin)
    {
        if (!Visible || popupFallback || target.Tray != tray || parentTray != tray || !IsWindow(handle))
            return false;
        var sampleBounds = Rectangle.Inflate(target.ClientBounds, 0, 1);
        sampleBounds.Offset(origin);
        return !target.DisplayBounds.Contains(sampleBounds);
    }

    // Explorer can animate the shared network/volume button while a UIA
    // lookup is still in flight. Reuse the verified slot for color changes.
    private async void RefreshAppearance()
    {
        if (sampling || disposed || !frame.ShowOnTaskbar || target.Tray == 0) return;
        var location = target;
        var (clientBounds, tray, _) = location;
        if (!TryClientOrigin(tray, out var origin)) { HideWindow(); return; }
        if (findTray() != tray) { HideWindow(); return; }
        // The layered child moves and clips with Explorer. Do not hide or
        // resample it while the taskbar is partially or fully off screen.
        if (IsAttachedChildOffscreen(tray, origin)) return;
        var area = clientBounds;
        area.Offset(origin);
        long now = Environment.TickCount64;
        if (lastPlacement != (tray, origin))
        {
            lastPlacement = (tray, origin);
            popupReadyAt = now + 90;
            if (popupFallback) HideOverlay();
        }
        if (!ShellLayout.Hit(area, tray)) { HideOverlay(); return; }
        var cursor = Cursor.Position;
        if (cursor != lastCursor)
        {
            var group = Rectangle.Inflate(area, area.Width * 5, area.Height);
            if (group.Contains(cursor) || group.Contains(lastCursor)) fastUntil = now + 300;
            lastCursor = cursor;
        }
        if (now < nextSample && now >= fastUntil && Visible &&
            renderedBounds == (popupFallback ? area : clientBounds) && frame == rendered) return;
        sampling = true;
        try
        {
            var sampled = await Task.Run(() => ReadBackground(area));
            if (disposed || location != target || !frame.ShowOnTaskbar ||
                !TryClientOrigin(tray, out var currentOrigin) || currentOrigin != origin) return;
            if (!ShellLayout.Hit(area, tray)) { HideOverlay(); return; }
            nextSample = now + 90;
            if (background != sampled) fastUntil = now + 300;
            Present(clientBounds, area, tray, sampled);
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentException)
        {
            if (!disposed && location == target &&
                TryClientOrigin(tray, out var currentOrigin) && currentOrigin == origin) HideOverlay();
        }
        finally { sampling = false; }
    }

    private static (Color Top, Color Bottom) ReadBackground(Rectangle area)
    {
        // Read both margins in a single screen transfer, away from the UI thread.
        using var strip = new Bitmap(1, area.Height + 2, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(strip))
            graphics.CopyFromScreen(area.Left + area.Width / 2, area.Top - 1, 0, 0, strip.Size);
        return (strip.GetPixel(0, 0), strip.GetPixel(0, strip.Height - 1));
    }

    private static bool TryClientOrigin(nint tray, out Point origin)
    {
        origin = Point.Empty;
        return tray != 0 && ClientToScreen(tray, ref origin);
    }

    private void Present(Rectangle clientBounds, Rectangle area, nint tray, (Color Top, Color Bottom) sampled)
    {
        bool replaced = false;
        if (handle == 0 || popupFallback || parentTray != tray || !IsWindow(handle))
        {
            if (TryEnsureChild(tray, clientBounds.Location, clientBounds.Size))
                replaced = true;
            else if (handle == 0 || !IsWindow(handle))
            {
                if (Environment.TickCount64 < popupReadyAt) return;
                HideAndDestroy();
                // WS_POPUP fallback when CommShare started while taskbar was already in Band 6;
                // upgrades to WS_CHILD automatically on the first tick after Band returns to 1.
                handle = CreateWindowExW(0x080800A8, "Static", "", unchecked((int)0x80000000),
                    area.X, area.Y, area.Width, area.Height, 0, 0, 0, 0);
                if (handle == 0) { Visible = false; return; }
                parentTray = 0;
                popupFallback = true;
                replaced = true;
            }
        }

        // A top-level fallback cannot follow the taskbar. Wait for the
        // animation to settle before showing it at a screen position.
        if (popupFallback && Environment.TickCount64 < popupReadyAt) return;
        var destination = popupFallback ? area : clientBounds;
        if (!replaced && Visible && renderedBounds == destination && frame == rendered && background == sampled) return;
        background = sampled;
        using var surface = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(surface))
        {
            var brushBounds = new Rectangle(0, -1, area.Width, area.Height + 2);
            using var brush = new LinearGradientBrush(brushBounds, background.Top, background.Bottom, LinearGradientMode.Vertical);
            // Only mask the original square. The wider handset artwork
            // must composite on Explorer itself in the side margins.
            g.Clear(Color.Transparent);
            g.FillRectangle(brush, (area.Width - area.Height) / 2, 0, area.Height, area.Height);
            bool light = background.Top.GetBrightness() + background.Bottom.GetBrightness() > 1;
            SignalArtwork.Draw(g, new Rectangle(Point.Empty, area.Size), light ? Color.Black : Color.White,
                frame.Bars, frame.Radio, frame.ShowOnTaskbar, frame.Activity, taskbar: true);
        }
        // UpdateLayeredWindow takes a screen destination. Leave it unchanged
        // here and position a child exactly once, in its parent's coordinates.
        if (!LayeredBitmap.Present(handle, surface, null)) { HideOverlay(); return; }
        rendered = frame;

        renderedBounds = destination;
        if (SetWindowPos(handle, popupFallback ? -1 : 0, destination.X, destination.Y,
            destination.Width, destination.Height, 0x0050)) Visible = true;
        else HideOverlay();
    }

    private void HideWindow()
    {
        if (!frame.ShowOnTaskbar) appearance.Stop();
        target = default;
        HideOverlay();
    }

    private void HideOverlay()
    {
        if (Visible && handle != 0 && IsWindow(handle)) ShowWindow(handle, 0);
        Visible = false;
    }

    private void HideAndDestroy()
    {
        Visible = false;
        parentTray = 0;
        popupFallback = false;
        if (handle != 0)
        {
            if (IsWindow(handle)) DestroyWindow(handle);
            handle = 0;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        refresh.Dispose();
        HideAndDestroy();
        appearance.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(int exStyle, string cls, string title, int style,
        int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowBand(nint hwnd, out uint pdwBand);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, int flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmdShow);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Point pt);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out NativeRect bounds);
}
