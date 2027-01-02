using System.Runtime.InteropServices;
using CommShare.Desktop;
using HwCommShare.Independent;

namespace CommShare;

// Run on an unlocked Windows desktop. DrawToBitmap repaints the controls and
// hides the missing pixels produced by the second native ShowWindow.
internal static partial class PopupChecks
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--check-updates" or "--check-updates-live"])
        {
            UpdateChecks.RunAsync(args[0] == "--check-updates-live").GetAwaiter().GetResult();
            return;
        }
        if (args is ["--check-startup"])
        {
            CheckStartup();
            return;
        }
        if (args is ["--check-indicator", var indicatorPath])
        {
            ApplicationConfiguration.Initialize();
            CheckIndicator(indicatorPath);
            return;
        }
        if (args is ["--verify-taskbar"] or ["--verify-taskbar", _])
        {
            ApplicationConfiguration.Initialize();
            if (!ShellLayout.IsNetworkGlyph('\uEC3F') || !ShellLayout.IsNetworkGlyph('\uE839') ||
                !ShellLayout.IsNetworkGlyph('\uF384') || !ShellLayout.IsNetworkGlyph('\uEB60') ||
                ShellLayout.IsNetworkGlyph('\uE74F'))
                throw new Exception("ShellLayout.IsNetworkGlyph classification failed.");
            using var ui = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(ui);
            var slot = ShellLayout.FindNetwork(ShellLayout.FindWindow("Shell_TrayWnd", null));
            if (slot.IsEmpty) throw new Exception("ShellLayout.FindNetwork returned empty bounds on live taskbar.");
            var area = ShellIndicator.IconBounds(slot);
            if (!area.Contains(slot) || area.Width <= slot.Width || area.Width > slot.Width * 1.5 ||
                area.Left + area.Right != slot.Left + slot.Right || area.Height != slot.Height)
                throw new Exception("Enlarged signal must stay centered in the Wi-Fi slot.");
            void SaveGlyph(string name)
            {
                if (args.Length < 2) return;
                Directory.CreateDirectory(args[1]);
                using var pixels = new Bitmap(area.Width, area.Height);
                using (var g = Graphics.FromImage(pixels))
                    g.CopyFromScreen(area.Location, Point.Empty, area.Size);
                pixels.Save(Path.Combine(args[1], name + ".png"));
            }
            var center = new Point(area.Left + area.Width / 2, area.Top + area.Height / 2);
            nint originalTarget = WindowFromPoint(center);
            SaveGlyph("native");
            using var indicator = new ShellIndicator();
            var phone = SignalFrame.ForSession(true, false, "phone", new(4, -60, "5G"), 0, false);
            indicator.UpdateSignal(phone);
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (!indicator.Visible && wait.Elapsed < TimeSpan.FromSeconds(3))
            {
                Application.DoEvents();
                Thread.Sleep(25);
            }
            bool visible = indicator.Visible;
            var actual = indicator.Bounds;
            if (!visible || actual != area)
                throw new Exception($"ShellIndicator failed to present over taskbar glyph: visible={visible} actual={actual} expected={area}");
            foreach (Traffic traffic in new[] { Traffic.None, Traffic.Upload, Traffic.Download, Traffic.Upload | Traffic.Download })
            {
                indicator.UpdateSignal(phone with { Activity = traffic });
                Pump(360);
                if (!indicator.Visible || indicator.Bounds != area || WindowFromPoint(center) != originalTarget)
                    throw new Exception($"Unexpected position or hit target during {traffic}.");
                SaveGlyph($"mobile-{(byte)traffic}");
            }
            indicator.UpdateSignal(phone with { Radio = "4G", Activity = Traffic.Download });
            Pump(360);
            SaveGlyph("mobile-4g");
            indicator.UpdateSignal(phone with { Radio = null, Activity = Traffic.Download });
            Pump(360);
            SaveGlyph("mobile-no-radio");
            indicator.UpdateSignal(SignalFrame.ForSession(true, false, "wifi", new(4, -60, "5G"), 0, false));
            Present();
            if (indicator.Visible) throw new Exception("ShellIndicator did not hide when switching back to Wi-Fi.");
            SaveGlyph("restored");
            Console.WriteLine($"Taskbar glyph verified: area={area} fourStates=true nativeHitTarget=true hiddenOnWifi=true");
            return;
        }
        if (args is ["--capture-ui", var outDir])
        {
            ApplicationConfiguration.Initialize();
            Directory.CreateDirectory(outDir);
            CheckSignalArtwork(outDir);
            using (var tray = SignalArtwork.TrayIcon(SystemInformation.SmallIconSize))
            using (var image = tray.ToBitmap())
            {
                // The white signal now reaches the top-center of the old probe.
                var blue = image.GetPixel(image.Width / 6, image.Height / 6);
                if (blue.A < 240 || blue.B < 175 || blue.B - blue.R < 80)
                    throw new Exception("Expected the blue communication sharing tray icon.");
                image.Save(Path.Combine(outDir, "tray.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
            var captureRoot = ProductStorage.Pairing;
            try
            {
                File.WriteAllText(ProductStorage.TargetFile, "synthetic");
                File.WriteAllText(ProductStorage.TargetNameFile, "华为 Pura 80 Pro");
                File.WriteAllText(Path.Combine(captureRoot, "identity.dpapi"), "");
                NpcapSetup.Installed = false;
                using var grant = new SharingGrant();
                grant.PrepareAsync().GetAwaiter().GetResult();
                var work = Screen.PrimaryScreen!.WorkingArea;
                var traySlot = new Rectangle(work.Left + work.Width / 4, work.Bottom, 32, 32);
                using (var incomplete = new SharingWindow(grant, _ => Task.FromResult(WifiReadiness.Unchanged)))
                {
                    incomplete.ApplyTheme(PopupTheme.Dark);
                    incomplete.FitTo(work, traySlot);
                    incomplete.ShowAnimated();
                    Pump(300);
                    if (!FindButton(incomplete, "重新配对").Visible || !FindButton(incomplete, "更换手机").Visible ||
                        Descendants(incomplete).Any(c => c.Text == "我的电脑"))
                        throw new Exception("Unexpected re-pairing actions or header.");
                    CaptureWindow(incomplete, Path.Combine(outDir, "incomplete.png"));
                    incomplete.Hide();
                }
                File.WriteAllText(Path.Combine(captureRoot, "binding.dpapi"), "");
                using var popup = new SharingWindow(grant, _ => Task.FromResult(WifiReadiness.Unchanged));
                popup.ApplyTheme(PopupTheme.Dark);
                popup.FitTo(work, traySlot);
                popup.ShowAnimated();
                Pump(280);
                if (!popup.Visible) throw new Exception("ShowAnimated left SharingWindow hidden.");
                var title = Descendants(popup).OfType<Label>().Single(l => l.Text == "通信共享");
                var handset = Descendants(popup).OfType<PhoneAvatar>().Single();
                var deviceName = Descendants(popup).OfType<Label>().Single(l => l.Text == "华为 Pura 80 Pro");
                var caption = Descendants(popup).OfType<ConnectionStatus>().Single();
                if (handset.Bottom > deviceName.Top || deviceName.PointToScreen(new Point(0, deviceName.Height)).Y >
                    caption.PointToScreen(Point.Empty).Y)
                    throw new Exception("The handset, name and status must occupy separate rows.");
                foreach (var item in new Control[] { title, handset, deviceName })
                {
                    var rect = item.RectangleToScreen(item.ClientRectangle);
                    if (!item.Visible || rect.Height < item.Font.Height ||
                        Math.Abs(rect.Left + rect.Right - popup.Left - popup.Right) > 1)
                        throw new Exception($"Missing or displaced {item.GetType().Name} '{item.Text}': {rect}.");
                }
                if (!title.Visible || title.Width < title.PreferredWidth ||
                    Descendants(popup).Any(c => c.Text == "我的电脑"))
                    throw new Exception("The popup header should only contain the title.");
                var share = FindButton(popup, "开始共享");
                bool MentionsDriver() => Descendants(popup).Any(c => c.Visible &&
                    c.Text.Contains("Npcap", StringComparison.OrdinalIgnoreCase));
                var idleBounds = popup.Bounds;
                if (MentionsDriver() || !share.Visible || !share.Enabled || popup.IsGrantReady ||
                    popup.Height > popup.LogicalToDeviceUnits(166) ||
                    !Descendants(popup).Any(c => c.Visible && c.Text == "已配对"))
                    throw new Exception("Missing drivers must not add controls or disable Start sharing.");
                CaptureWindow(popup, Path.Combine(outDir, "popup-driver.png"));
                popup.ConnectSavedPhoneAsync(atLogin: true).GetAwaiter().GetResult();
                popup.StartAutoSharing();
                if (NpcapSetup.Prompts != 0 || popup.IsSessionActive)
                    throw new Exception("Background connections must never prompt for a driver.");
                NpcapSetup.Confirmation = new();
                share.PerformClick();
                Pump(50);
                share.PerformClick();
                if (share.Enabled || !popup.OwnsDialog || NpcapSetup.Prompts != 1 || popup.IsSessionActive)
                    throw new Exception("Expected one pending driver confirmation.");
                NpcapSetup.Confirmation.SetResult(false);
                Pump(220);
                if (!share.Enabled || popup.OwnsDialog || popup.IsSessionActive || popup.Bounds != idleBounds ||
                    MentionsDriver() || NpcapSetup.Installed)
                    throw new Exception("Cancel should return to the unchanged paired phone.");
                NpcapSetup.Confirmation = null;
                share.PerformClick();
                Pump(320);
                if (!popup.IsGrantReady || !popup.IsSessionActive || grant.Requests != 1 || NpcapSetup.Prompts != 2)
                    throw new Exception("Installing the driver should resume sharing with the startup approval.");
                Console.WriteLine($"Passed: on-demand confirmation, cancel and resume. Idle panel {idleBounds.Size}.");
                CaptureWindow(popup, Path.Combine(outDir, "popup-active-phone-dark.png"));

                void CheckRoute(string choice, string status)
                {
                    var options = Descendants(popup).OfType<RouteOption>().Where(o => o.Visible).ToArray();
                    if (options.Length != 3 || options.Single(o => o.Checked).Route != choice ||
                        !Descendants(popup).OfType<Label>().Any(l => l.Visible && l.Text == status) ||
                        options.Any(o => !popup.ClientRectangle.Contains(popup.RectangleToClient(o.RectangleToScreen(o.ClientRectangle)))))
                        throw new Exception($"Unexpected or clipped route selector: {choice}, {status}");
                }
                void Choose(string choice)
                {
                    Descendants(popup).OfType<RouteOption>().Single(o => o.Route == choice).PerformClick();
                    Pump(250);
                }
                CheckRoute("auto", "电脑使用移动数据");
                CheckRouteHover(popup, outDir);
                Choose("wifi");
                CheckRoute("wifi", "电脑使用 Wi-Fi");
                CaptureWindow(popup, Path.Combine(outDir, "popup-active-wifi-dark.png"));
                Choose("phone");
                CheckRoute("phone", "电脑使用移动数据");
                var signal = Descendants(popup).OfType<RadioBadge>().Single();
                if (title.TextAlign != ContentAlignment.MiddleLeft || !handset.Visible ||
                    handset.Right > deviceName.Left || deviceName.Bottom > caption.Top || deviceName.Right > signal.Left ||
                    share.Width != popup.ClientSize.Width - popup.LogicalToDeviceUnits(24) ||
                    share.Text != "停止共享" || Descendants(popup).Any(c => c.Text == "我的电脑"))
                    throw new Exception("Expected the connected horizontal phone row and one full-width Stop button.");
                SharingGrant.AdvanceCounters();
                Pump(1150);
                popup.ApplyTheme(PopupTheme.Dark);
                Pump(60);
                if (signal.AccessibleName is not { } description || !description.Contains("上行") ||
                    !description.Contains("下行") || !description.Contains("5A（默认）") || signal.Text != "")
                    throw new Exception($"Missing activity or fallback label: {signal.AccessibleName}.");
                CaptureWindow(popup, Path.Combine(outDir, "popup-traffic-dark.png"));
                foreach (var technology in new[] { "4G", "5G" })
                {
                    signal.UpdateSignal(new SignalReading(4, -54, technology), true, Traffic.Download);
                    signal.Refresh();
                    DwmFlush();
                    CaptureWindow(popup, Path.Combine(outDir, $"popup-{technology}.png"));
                }
                Choose("auto");
                CheckRoute("auto", "电脑使用移动数据");
                popup.ApplyTheme(PopupTheme.Light);
                Pump(280);
                CaptureWindow(popup, Path.Combine(outDir, "popup-active-phone-light.png"));
                var failures = new List<NetworkNotice>();
                popup.NetworkChanged += failures.Add;
                SharingGrant.Fail("direct-rejected", -426114923);
                popup.ApplyTheme(PopupTheme.Dark);
                Pump(320);
                if (!Descendants(popup).Any(c => c.Visible && c.Text == NetworkNotifications.PhoneWifiHint) || failures.Count > 0)
                    throw new Exception($"Expected inline Wi-Fi hint. Visible={popup.Visible}, notices={failures.Count}, " +
                        string.Join(" / ", Descendants(popup).Where(c => c.Text.Length > 0).Select(c => $"{c.Text} ({c.Visible})")));
                CaptureWindow(popup, Path.Combine(outDir, "popup-phone-wifi.png"));
                popup.Hide();
                Console.WriteLine($"Captured active UI screenshots in {outDir} at {popup.DeviceDpi} DPI.");
            }
            finally
            {
                foreach (string file in Directory.EnumerateFiles(captureRoot)) File.Delete(file);
                Directory.Delete(captureRoot);
            }
            return;
        }
        if (args is ["--check-motion-96" or "--check-discovery-96" or "--check-menu-96", _])
            Application.SetHighDpiMode(HighDpiMode.DpiUnaware);
        ApplicationConfiguration.Initialize();
        if (args is ["--check-update-dialog"] or ["--check-update-dialog", _])
        {
            UpdateChecks.CheckDialog(args.Length == 2 ? args[1] : null);
            return;
        }
        if (args is ["--check-driver", var preview])
        {
            CheckDriverDialog(preview);
            return;
        }
        if (args is ["--check-menu" or "--check-menu-96", var directory])
        {
            CheckTrayMenu(directory);
            return;
        }
        var root = ProductStorage.Pairing;
        try
        {
            if (args is ["--check-notices" or "--check-notices-native"])
            {
                NotificationChecks.Run(root, args[0] == "--check-notices-native");
                return;
            }
            if (args is not ["--check-tile", _]) SeedPairing();
            if (args is ["--check-tray"])
            {
                CheckTrayActivation();
                return;
            }
            if (args is ["--check-discovery" or "--check-discovery-96", var path])
            {
                CheckDiscovery(path, args[0] == "--check-discovery");
                return;
            }
            using var grant = new SharingGrant();
            grant.PrepareAsync().GetAwaiter().GetResult();
            using var popup = new SharingWindow(grant, _ => Task.FromResult(WifiReadiness.Unchanged));
            if (args is ["--check-dismiss"])
            {
                CheckDismiss(popup);
                return;
            }
            const int ExtendedStyle = -20, NoActivate = 0x08000000;
            SetWindowLong(popup.Handle, ExtendedStyle, GetWindowLong(popup.Handle, ExtendedStyle) | NoActivate);
            if (args is ["--check-tile", var samples])
            {
                CheckTile(popup, samples);
                return;
            }
            if (args is ["--check-session"])
            {
                CheckSession(popup);
                return;
            }
            if (args is ["--check-wake"])
            {
                WakeChecks.Run(popup);
                return;
            }
            if (args is ["--check-motion" or "--check-motion-96" or "--record-motion", var folder])
            {
                CheckMotion(popup, folder, args[0]);
                return;
            }
            popup.ConnectSavedPhoneAsync().GetAwaiter().GetResult();
            foreach (var theme in new[] { PopupTheme.Dark, PopupTheme.Light })
            {
                popup.ApplyTheme(theme);
                for (int pass = 0; pass < 2; pass++)
                {
                    popup.FitTo(Screen.PrimaryScreen!.WorkingArea);
                    popup.Show();
                    Present();
                    CheckFrame(popup, theme);
                    popup.Hide();
                    Present();
                }
            }
            Console.WriteLine($"Popup first show and reopen passed in both themes at {popup.DeviceDpi} DPI.");
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(root)) File.Delete(file);
            Directory.Delete(root);
        }
    }

    private static void SeedPairing()
    {
        File.WriteAllText(ProductStorage.TargetFile, "synthetic");
        File.WriteAllText(Path.Combine(ProductStorage.Pairing, "identity.dpapi"), "");
        File.WriteAllText(Path.Combine(ProductStorage.Pairing, "binding.dpapi"), "");
    }

    private static void CheckDismiss(SharingWindow popup)
    {
        var work = Screen.PrimaryScreen!.WorkingArea;
        using var other = new Form
        {
            StartPosition = FormStartPosition.Manual, ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None,
            Bounds = new Rectangle(work.Left + 10, work.Top + 10, 64, 48), Text = "Outside"
        };
        other.Show();
        popup.FitTo(work);
        int dismissed = 0;
        popup.Dismissed += () => dismissed++;
        popup.ConnectSavedPhoneAsync().GetAwaiter().GetResult();
        popup.ShowAnimated();
        Pump(290);
        for (int i = 1; i <= 2; i++)
        {
            if (i == 2) popup.ShowAnimated();
            if (!popup.Visible) throw new Exception("No visible sharing panel.");
            other.Activate();
            Pump(80);
            if (popup.Visible || dismissed != i || !popup.IsSessionActive)
                throw new Exception($"Focus switch {i} failed to dismiss only the window.");
        }
        popup.ShowAnimated();
        Pump(250);
        if (!popup.Visible || popup.Opacity != 1) throw new Exception("Subsequent open lost visibility.");
        int outside = 0;
        using var watcher = new PopupDismissal(popup, () => outside++);
        watcher.Watch(true);
        watcher.Observe(0, other.Location);
        watcher.Observe(1, popup.Bounds.Location);
        watcher.Observe(1, other.Location);
        watcher.Observe(0, other.Location);
        if (outside != 0) throw new Exception("Dragging off a control dismissed the panel.");
        watcher.Observe(2, other.Location);
        watcher.Observe(2, other.Location);
        if (outside != 1) throw new Exception("A non-activating target must dismiss exactly once.");
        watcher.Watch(false);
        popup.Hide();
        Console.WriteLine("Passed: immediate and settled focus loss, outside press, drag, reopen and continuing sharing.");
    }

    private static void CheckMotion(SharingWindow popup, string folder, string mode)
    {
        // Outside clicks are covered separately in CheckDismiss.
        popup.AutoDismiss = false;
        bool record = mode == "--record-motion";
        Directory.CreateDirectory(folder);
        SharingGrant.DelayConnection = true;
        SignalFrame latest = default;
        popup.TrayStatusChanged += next => latest = next;
        popup.ApplyTheme(PopupTheme.Light);
        var work = Screen.PrimaryScreen!.WorkingArea;
        popup.FitTo(work, new Rectangle(work.Left + work.Width / 4 - 16, work.Bottom, 32, 32));
        var viewport = (ScrollableControl)popup.Controls[0];
        var trace = new List<string> { "timeMs,stage,x,y,width,height,scroll,contentWidth,contentHeight" };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var sizes = new HashSet<Size>();
        var routeBounds = new HashSet<Rectangle>();
        int scrolled = 0, shifted = 0;
        Rectangle? idle = null;
        var card = Descendants(popup).OfType<SurfaceCard>().Single();
        if (record) Directory.CreateDirectory(Path.Combine(folder, "frames"));
        void Sample(string phase, int duration)
        {
            long end = clock.ElapsedMilliseconds + (record ? Math.Max(duration, 520) : duration);
            do
            {
                Application.DoEvents();
                DwmFlush();
                var content = viewport.Controls[0].Size;
                bool scroll = viewport.VerticalScroll.Visible || viewport.HorizontalScroll.Visible ||
                    (GetWindowLong(viewport.Handle, -16) & 0x00300000) != 0;
                if (scroll) scrolled++;
                if (phase is not ("open" or "idle" or "connect" or "stopped"))
                {
                    sizes.Add(popup.Size);
                    routeBounds.Add(popup.RectangleToClient(card.RectangleToScreen(card.ClientRectangle)));
                }
                if (idle.HasValue && (popup.Left != idle.Value.Left || popup.Bottom != idle.Value.Bottom)) shifted++;
                trace.Add($"{clock.ElapsedMilliseconds},{phase},{popup.Left},{popup.Top},{popup.Width},{popup.Height},{scroll},{content.Width},{content.Height}");
                if (record && popup.Opacity == 1 && phase != "open")
                    CaptureWindow(popup, Path.Combine(folder, "frames", $"{trace.Count - 1:D4}.bmp"));
                else Thread.Sleep(3);
            } while (clock.ElapsedMilliseconds < end);
            // A DPI-unaware process gets virtualized window coordinates, while
            // CopyFromScreen reads physical pixels. Only record at native DPI.
            if (mode != "--check-motion-96" && Application.HighDpiMode == HighDpiMode.PerMonitorV2)
                CaptureWindow(popup, Path.Combine(folder, phase + ".png"));
            var name = Descendants(popup).OfType<Label>().Single(x => x.Text == "华为手机");
            if (!name.Visible || name.Height < name.Font.Height || name.Width < name.PreferredWidth)
                throw new Exception($"Phone name clipped during {phase}: {name.Size}");
        }
        // Apply topmost after showing the non-activating test window, as in CheckIndicator.
        popup.TopMost = false;
        popup.ShowAnimated();
        popup.TopMost = true;
        Sample("open", 350);
        idle = popup.Bounds;
        var idleCard = card.RectangleToScreen(card.ClientRectangle);
        if (card.Controls.OfType<RouteOption>().Any(x => x.Enabled))
            throw new Exception("Paired but idle rows must not send route requests.");
        if (record) Sample("idle", 550);
        FindButton(popup, "开始共享").PerformClick();
        Sample("connect", 340);
        foreach (var stage in new[] { "authentication", "direct-wait", "phone-join", "verify-dns" })
        {
            SharingGrant.Progress(stage);
            Sample(stage, 190);
        }
        SharingGrant.WriteStatus("auto", "checking-wifi");
        Sample("checking", 270);
        SharingGrant.WriteStatus("auto");
        Sample("ready", 310);
        if (card.RectangleToScreen(card.ClientRectangle) != idleCard)
            throw new Exception("Changing the header and action buttons moved the network card.");
        SharingGrant.WriteStatus("wifi");
        Sample("wifi", 235);
        if (latest.ShowOnTaskbar || latest.Network != "wifi") throw new Exception("Wi-Fi slot not restored.");
        SharingGrant.WriteStatus("phone");
        Sample("phone", 235);
        foreach (var direction in new[] { Traffic.Upload, Traffic.Download, Traffic.None })
        {
            SharingGrant.AdvanceCounters(direction);
            Sample("transfer-" + direction, 1150);
            if (latest.Activity != direction)
                throw new Exception($"Wrong taskbar direction for {direction}.");
        }
        SharingGrant.AdvanceCounters();
        Sample("bidirectional", 1150);
        if (!latest.ShowOnTaskbar || latest.Activity != (Traffic.Upload | Traffic.Download))
            throw new Exception("Activity-only updates must reach the original network slot.");
        FindButton(popup, "停止共享").PerformClick();
        Sample("stopping", 230);
        SharingGrant.Finish();
        // The session file can be picked up on the next 180 ms refresh.
        // Allow that notification interval as well as the resize itself.
        Sample("stopped", 480);
        File.WriteAllLines(Path.Combine(folder, "frames.csv"), trace);
        Console.WriteLine($"DPI={popup.DeviceDpi}, frames={trace.Count-1}, sizes={sizes.Count}, scrolled={scrolled}, movedAfterOpen={shifted}");
        if (sizes.Count != 1 || routeBounds.Count != 1 || scrolled != 0 || shifted != 0 || popup.IsSessionActive ||
            idle != popup.Bounds || sizes.Single().Height >= idle.Value.Height ||
            card.RectangleToScreen(card.ClientRectangle) != idleCard)
            throw new Exception("The compact session must stay anchored and scroll-free, then restore the idle layout.");
        // An interrupted entrance must not leave the next popup translucent.
        popup.Hide();
        popup.ShowAnimated();
        Pump(35);
        popup.Hide();
        popup.ShowAnimated();
        Pump(250);
        if (popup.Opacity != 1 || popup.Bounds != idle)
            throw new Exception("Interrupted entrance did not settle at the intended position.");
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static Button FindButton(Control root, string text)
    {
        var pending = new Queue<Control>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var current))
        {
            if (current is Button button && button.Text == text) return button;
            foreach (Control child in current.Controls) pending.Enqueue(child);
        }
        throw new Exception($"Missing button {text}.");
    }

    private static void Pump(int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Application.DoEvents();
            Thread.Sleep(16);
        }
        Present();
    }

    // Exercise the taskbar renderer without covering a live phone connection.
    private static void CheckSignalArtwork(string path)
    {
        using var pixels = new Bitmap(176, 64);
        using (var g = Graphics.FromImage(pixels))
        {
            g.Clear(Color.FromArgb(32, 32, 32));
            Traffic[] flags = [Traffic.None, Traffic.Upload, Traffic.Download, Traffic.Upload | Traffic.Download];
            for (int i = 0; i < flags.Length; i++)
            {
                SignalArtwork.Draw(g, new Rectangle(i * 44, 0, 44, 32), Color.White, 5, "5G", true, flags[i], true);
                SignalArtwork.Draw(g, new Rectangle(i * 44, 32, 44, 32), Color.White, 5, i == 0 ? null : "4G", true, flags[i], true);
            }
        }
        pixels.Save(Path.Combine(path, "taskbar-radios.png"), System.Drawing.Imaging.ImageFormat.Png);
        int Ink(int x, int y, int width, int height) =>
            Enumerable.Range(x, width).Sum(i => Enumerable.Range(y, height).Sum(j => pixels.GetPixel(i, j).R - 32));
        if (SignalArtwork.RadioLabel("5G", true) != "5A" || SignalArtwork.RadioLabel("4G", true) != "4G" ||
            SignalArtwork.RadioLabel("3G", true) != "3G" || SignalArtwork.RadioLabel("2G", true) != "2G" ||
            SignalArtwork.RadioLabel(null, false) != null || SignalArtwork.RadioLabel("", true) != "5A" ||
            Math.Abs(Ink(0, 32, 20, 13) - Ink(0, 0, 20, 13)) > 20 || Ink(0, 0, 20, 13) <= 0 || Ink(44, 32, 20, 13) <= 0 ||
            Ink(0, 0, 20, 13) == Ink(44, 32, 20, 13))
            throw new Exception($"Signal label ink: fallback={Ink(0, 32, 20, 13)} 5A={Ink(0, 0, 20, 13)} 4G={Ink(44, 32, 20, 13)}.");
        for (int i = 0; i < 4; i++)
        {
            int x = i * 44;
            if ((Ink(x, 20, 5, 12) > 2 * Ink(0, 20, 5, 12)) != ((i & 1) != 0) ||
                (Ink(x + 5, 20, 5, 12) > 2 * Ink(5, 20, 5, 12)) != ((i & 2) != 0))
                throw new Exception("The two traffic arrows must brighten independently.");
        }
    }

    private static void CheckRouteHover(SharingWindow popup, string outDir)
    {
        var card = Descendants(popup).OfType<SurfaceCard>().Single();
        var rows = card.Controls.OfType<RouteOption>().OrderBy(row => row.Top).ToArray();
        int y = 0;
        foreach (var row in rows)
        {
            if (row.Left != 0 || row.Right != card.Width || row.Top != y)
                throw new Exception("The route hit area does not reach the card edges.");
            y = row.Bottom;
            // Deliver an enter/leave to our own control without moving the desktop cursor.
            void Hover(string method) => typeof(RouteOption).GetMethod(method,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(row, [EventArgs.Empty]);
            Hover("OnMouseEnter");
            try
            {
                row.Refresh();
                DwmFlush();
                var path = Path.Combine(outDir, $"hover-{row.Route}.png");
                CaptureWindow(popup, path);
                using var pixels = new Bitmap(path);
                var box = popup.RectangleToClient(row.RectangleToScreen(row.ClientRectangle));
                int mid = box.Top + box.Height / 2;
                int fill = pixels.GetPixel(box.Left + 3, mid).ToArgb();
                if (fill == card.Theme.Card.ToArgb() || fill == card.Theme.Canvas.ToArgb() ||
                    pixels.GetPixel(box.Right - 4, mid).ToArgb() != fill ||
                    pixels.GetPixel(box.Left + box.Width / 2, box.Top + 3).ToArgb() != fill ||
                    pixels.GetPixel(box.Left + box.Width / 2, box.Bottom - 4).ToArgb() != fill)
                    throw new Exception($"Inset hover background for {row.Route}.");
            }
            finally { Hover("OnMouseLeave"); }
        }
        if (y != card.Height) throw new Exception("Bottom route does not reach the end of the card.");
    }

    private static void CaptureWindow(Control popup, string path)
    {
        if (Application.HighDpiMode != HighDpiMode.PerMonitorV2 || !popup.Visible || popup is Form { Opacity: < 1 })
            throw new InvalidOperationException("Screenshot requires an opaque native-DPI popup.");
        var screen = SystemInformation.VirtualScreen;
        var rect = popup.Bounds;
        rect.Intersect(screen);
        int inset = popup.LogicalToDeviceUnits(10);
        foreach (int x in new[] { rect.Left + inset, rect.Left + rect.Width / 2, rect.Right - inset })
        foreach (int y in new[] { rect.Top + inset, rect.Top + rect.Height / 2, rect.Bottom - inset })
            if (GetAncestor(WindowFromPoint(new Point(x, y)), 2) != popup.Handle)
                throw new InvalidOperationException($"The popup must be fully visible before capture of {Path.GetFileName(path)}. " +
                    $"Point {x}, {y} in {rect} is covered. Popup={popup.Handle}, top window={GetAncestor(WindowFromPoint(new Point(x, y)), 2)}.");
        using var bmp = new Bitmap(rect.Width, rect.Height);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(rect.Location, Point.Empty, rect.Size);
        bmp.Save(path, path.EndsWith(".bmp") ? System.Drawing.Imaging.ImageFormat.Bmp : System.Drawing.Imaging.ImageFormat.Png);
    }

    private static void Present()
    {
        Application.DoEvents();
        DwmFlush();
        Application.DoEvents();
        DwmFlush();
    }

    private static void CheckFrame(SharingWindow popup, PopupTheme theme)
    {
        var page = popup.Controls[0].Controls[0];
        var header = page.Controls[0];
        var area = header.RectangleToScreen(header.ClientRectangle);
        var center = new Point(area.Left + area.Width / 2, area.Top + area.Height / 2);
        if (!popup.Bounds.Contains(area) || GetAncestor(WindowFromPoint(center), 2) != popup.Handle)
            throw new Exception("The desktop must fully expose the popup header.");
        // Check the painted title, including the padding on both sides.
        using var pixels = new Bitmap(area.Width, area.Height);
        using (var graphics = Graphics.FromImage(pixels))
            graphics.CopyFromScreen(area.Location, Point.Empty, area.Size);
        int text = 0, canvas = 0, left = pixels.Width, right = 0;
        for (int y = 0; y < pixels.Height; ++y)
        for (int x = 0; x < pixels.Width; ++x)
        {
            var color = pixels.GetPixel(x, y);
            float difference = Math.Abs(color.GetBrightness() - theme.Canvas.GetBrightness());
            if (difference < .02f) canvas++;
            if (difference <= .32f) continue;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
            text++;
        }
        if (canvas < area.Width * area.Height / 2 || text < popup.LogicalToDeviceUnits(30))
            throw new Exception("Missing popup background or title.");
        if (left > popup.LogicalToDeviceUnits(6) || right >= pixels.Width / 2)
            throw new Exception("The connected title should sit alone at the left edge.");
    }

    [DllImport("user32.dll")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(nint hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
}
