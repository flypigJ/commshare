using CommShare.Desktop;
using HwCommShare.Independent;
using System.Runtime.InteropServices;
using Windows.Devices.Bluetooth;

namespace CommShare;

internal static partial class PopupChecks
{
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendPopupMessage(nint hwnd, uint message, nint wParam, nint lParam);

    private sealed class TestSearch : IPhoneDiscovery
    {
        internal int Starts;
        internal NearbyDevice[] Found = [];
        internal bool Searching, Failed;
        public void Start() { Starts++; Found = []; Searching = true; Failed = false; }
        public void Stop() => Searching = false;
        public (NearbyDevice[], bool, bool) Snapshot() => (Found, Searching, Failed);
        public void Dispose() { }
    }

    private static NearbyDevice CheckNamedPhone()
    {
        const string address = "00:00:00:00:00:02";
        const ushort phone = (ushort)BluetoothMajorClass.Phone;
        const string alias = "小杰的手机";
        var renamed = PhoneDiscovery.Candidate(alias, address, phone, null, null);
        if (renamed is not { Name: alias, Address: address } ||
            PhoneDiscovery.Candidate("My phone", address, phone, "", "") is null ||
            PhoneDiscovery.Candidate("Mate 80 Pro Max", address, phone, null, null) is null)
            throw new Exception("A phone with no manufacturer or model must remain discoverable after a rename.");
        if (PhoneDiscovery.Candidate(alias, address, null, null, "HUAWEI Mate 80 Pro Max") is null ||
            PhoneDiscovery.Candidate("Pura 80 Pro", address, 31, null, null) is null ||
            PhoneDiscovery.Candidate(alias, address, null, null, null) is not null ||
            PhoneDiscovery.Candidate("Mate 80", address, (ushort)BluetoothMajorClass.AudioVideo, "Huawei", null) is not null ||
            PhoneDiscovery.Candidate(alias, address, phone, "Other brand", null) is not null ||
            PhoneDiscovery.Candidate("HONOR 90", address, phone, null, null) is not null ||
            PhoneDiscovery.Candidate(alias, "00:00:00:00:00:00", phone, null, null) is not null)
            throw new Exception("Phone discovery accepted an unrelated device or lost the model fallback.");
        return renamed;
    }

    private static void CheckDiscovery(string path, bool capture)
    {
        var two = CheckNamedPhone();
        Directory.CreateDirectory(path);
        var search = new TestSearch();
        int wifiChecks = 0;
        var power = new TaskCompletionSource<WifiReadiness>();
        using var grant = new SharingGrant();
        grant.PrepareAsync().GetAwaiter().GetResult();
        using var popup = new SharingWindow(grant, token =>
        {
            wifiChecks++;
            return power.Task.WaitAsync(token);
        }, search);
        File.WriteAllText(ProductStorage.TargetNameFile, "我的 Pura 80 Pro");
        popup.AutoDismiss = false;
        const int extendedStyle = -20, noActivate = 0x08000000;
        SetWindowLong(popup.Handle, extendedStyle, GetWindowLong(popup.Handle, extendedStyle) | noActivate);
        popup.ApplyTheme(PopupTheme.Dark);
        var work = Screen.PrimaryScreen!.WorkingArea;
        int center = work.Left + work.Width / 4;
        var trayIcon = new Rectangle(center - 16, work.Bottom + 2, 32, 32);
        popup.FitTo(work, trayIcon);
        popup.ShowAnimated();
        Pump(310);
        var bounds = popup.Bounds;
        int gap = popup.LogicalToDeviceUnits(8);
        if (!popup.Visible || bounds.Left + bounds.Width / 2 != center || bounds.Bottom != work.Bottom - gap)
            throw new Exception($"Popup placement: visible={popup.Visible}, bounds={bounds}, center={center}, bottom={work.Bottom - gap}.");
        var viewport = popup.Controls.OfType<Panel>().Single();
        var picker = Descendants(popup).OfType<DevicePicker>().Single();
        void Save(string name)
        {
            if (!capture) return;
            string file = Path.Combine(path, name + ".png");
            CaptureWindow(popup, file);
            if (name is not ("single" or "devices" or "selected")) return;
            using var image = new Bitmap(file);
            foreach (var choice in picker.Controls.OfType<CheckBox>().Where(c => c.Visible))
            {
                var cell = popup.RectangleToClient(choice.RectangleToScreen(choice.ClientRectangle));
                int Scale(int v) => popup.LogicalToDeviceUnits(v);
                // Inspect the phone above the check badge, and the caption independently.
                CheckInk(cell.Top + Scale(6), cell.Top + Scale(21));
                CheckInk(cell.Top + Scale(34), cell.Bottom - Scale(4));
                void CheckInk(int top, int bottom)
                {
                    int left = cell.Right, right = cell.Left;
                    for (int y = top; y < bottom; y++)
                    for (int x = cell.Left + Scale(3); x < cell.Right - Scale(3); x++)
                    {
                        if (image.GetPixel(x, y).GetBrightness() < .5f) continue;
                        left = Math.Min(left, x);
                        right = Math.Max(right, x);
                    }
                    if (left >= right || Math.Abs(left + right + 1 - cell.Left - cell.Right) > Scale(3))
                        throw new Exception($"Off-center phone artwork in {name}: {cell}, {left}–{right}.");
                }
                if (image.GetPixel(cell.Left + Scale(9), cell.Top + Scale(18)).ToArgb() != PopupTheme.Dark.Canvas.ToArgb())
                    throw new Exception("The device picker painted a card behind a phone.");
            }
        }
        var trace = new List<string> { "stage,elapsed,height,bottom" };
        var card = Descendants(popup).OfType<SurfaceCard>().Single();
        var status = Descendants(popup).OfType<ConnectionStatus>().Single();
        var statusBounds = status.RectangleToScreen(status.ClientRectangle);
        var overlay = popup.Controls.OfType<PopupResizeSurface>().Single();
        var cardBounds = card.RectangleToScreen(card.ClientRectangle);
        void Animate(string stage, string button)
        {
            bool confirming = stage != "searching";
            var heights = new HashSet<int> { popup.Height };
            var clock = System.Diagnostics.Stopwatch.StartNew();
            void Record(object? _, EventArgs args)
            {
                heights.Add(popup.Height);
                trace.Add($"{stage},{clock.ElapsedMilliseconds},{popup.Height},{popup.Bottom}");
            }
            popup.SizeChanged += Record;
            var action = FindButton(popup, button);
            if (!action.CanSelect || !action.Enabled || !popup.Visible)
                throw new Exception($"Action unavailable at {stage}: {action.Bounds}, {popup.Bounds}, {action.Enabled}.");
            var buttonBounds = action.RectangleToScreen(action.ClientRectangle);
            action.PerformClick();
            // The resize clock starts after WinForms measures and snapshots the target.
            long layoutMs = clock.ElapsedMilliseconds;
            bool sampled = false;
            do
            {
                Application.DoEvents();
                if (popup.Width != bounds.Width || popup.Bottom != bounds.Bottom || popup.Left != bounds.Left ||
                    viewport.HorizontalScroll.Visible || viewport.VerticalScroll.Visible)
                    throw new Exception($"Placement or scroll changed during {stage}.");
                if (confirming && (popup.Bounds != bounds || overlay.Visible || !card.Visible ||
                    card.RectangleToScreen(card.ClientRectangle) != cardBounds ||
                    status.RectangleToScreen(status.ClientRectangle) != statusBounds ||
                    action.RectangleToScreen(action.ClientRectangle) != buttonBounds ||
                    card.Controls.OfType<RouteOption>().Any(option => option.Enabled)))
                    throw new Exception($"The confirmation changed the pairing layout or enabled a route during {stage}.");
                if (!sampled && clock.ElapsedMilliseconds - layoutMs >= 100 && capture)
                {
                    sampled = true;
                    DwmFlush();
                    var center = new Point(buttonBounds.Left + buttonBounds.Width / 2, buttonBounds.Top + buttonBounds.Height / 2);
                    if (confirming && WindowFromPoint(center) != action.Handle)
                        throw new Exception($"The visible action button was covered during {stage}.");
                    Save(stage + "-mid");
                }
                Thread.Sleep(4);
            } while (clock.ElapsedMilliseconds - layoutMs < 320);
            popup.SizeChanged -= Record;
            Present();
            Save(stage);
            if (capture && confirming)
            {
                var line = popup.RectangleToClient(status.RectangleToScreen(status.ClientRectangle));
                var cardBox = popup.RectangleToClient(cardBounds);
                using var before = new Bitmap(Path.Combine(path, "paired.png"));
                using var mid = new Bitmap(Path.Combine(path, stage + "-mid.png"));
                using var end = new Bitmap(Path.Combine(path, stage + ".png"));
                for (int y = 0; y < cardBox.Bottom; ++y)
                {
                    // Only the confirmation line and action buttons should change.
                    if (y >= line.Top && y < cardBox.Top) continue;
                    for (int x = 0; x < before.Width; ++x)
                        if (before.GetPixel(x, y) != mid.GetPixel(x, y) || before.GetPixel(x, y) != end.GetPixel(x, y))
                            throw new Exception($"Unchanged content moved at {x},{y} during {stage}.");
                }
            }
            Console.WriteLine($"{stage}: {heights.Count} heights, {heights.First()} -> {popup.Height}, layout {layoutMs}ms");
            if (popup.Height != viewport.Controls[0].Height)
                throw new Exception($"Animation did not settle to the measured window height during {stage}.");
            if (confirming && heights.Count != 1)
                throw new Exception("The pairing confirmation must stay in place.");
            if (!confirming && UiMotion.Enabled && heights.Count < 4)
                throw new Exception($"Abrupt height change in {stage}. {clock.ElapsedMilliseconds} ms, {string.Join(" / ", trace.TakeLast(4))}");
        }
        Save("paired");
        Animate("confirm", "更换手机");
        Animate("cancel", "保留配对");
        if (popup.Bounds != bounds) throw new Exception("Cancel did not return to the original placement.");
        FindButton(popup, "更换手机").PerformClick();
        Pump(65);
        var keep = FindButton(popup, "保留配对");
        if (capture)
        {
            var hit = new Point(keep.Width / 2, keep.Height / 2);
            if (WindowFromPoint(keep.PointToScreen(hit)) != keep.Handle)
                throw new Exception("Cannot cancel immediately with the visible keep button.");
            nint click = (hit.Y << 16) | hit.X;
            SendPopupMessage(keep.Handle, 0x201, 1, click);
            SendPopupMessage(keep.Handle, 0x202, 0, click);
        }
        else keep.PerformClick();
        Pump(290);
        if (popup.Bounds != bounds || overlay.Visible)
            throw new Exception("A quick cancel left an overlay or incorrect bounds.");
        FindButton(popup, "更换手机").PerformClick();
        Pump(300);
        Animate("searching", "清除配对");
        if (wifiChecks != 1 || search.Starts != 0) throw new Exception("Discovery did not wait for the radio.");
        power.SetResult(WifiReadiness.Enabled);
        Pump(100);
        if (search.Starts != 1) throw new Exception("Discovery did not start after enabling Wi-Fi.");
        var pair = FindButton(popup, "开始配对");
        var retry = FindButton(popup, "重新搜索");
        var stable = (popup.Bounds, picker.Bounds, pair.Bounds, retry.Bounds);
        void Check(bool enabled, string stage)
        {
            Pump(570);
            if (!picker.Visible || !pair.Visible || pair.Enabled != enabled ||
                (popup.Bounds, picker.Bounds, pair.Bounds, retry.Bounds) != stable ||
                viewport.VerticalScroll.Visible || viewport.HorizontalScroll.Visible)
                throw new Exception($"Unexpected picker during {stage}. Visible={popup.Visible}/{picker.Visible}," +
                    $" enabled={pair.Enabled} expected={enabled}, selection={picker.SelectedItem?.Name}," +
                    $" scroll={viewport.HorizontalScroll.Visible}/{viewport.VerticalScroll.Visible}," +
                    $" geometry={(popup.Bounds, picker.Bounds, pair.Bounds, retry.Bounds)} expected={stable}.");
            Save(stage);
        }
        Check(false, "empty");
        var one = new NearbyDevice("华为 Pura 80 Pro", "00:00:00:00:00:01");
        search.Found = [one];
        Check(true, "single");
        CheckBox[] Phones() => picker.Controls.OfType<CheckBox>().Where(c => c.Visible).OrderBy(c => c.Left).ToArray();
        var single = Phones().Single();
        if (single.Enabled || single.Width != picker.Width || picker.SelectedItem != one)
            throw new Exception("A single phone must remain centered and need no selection.");
        search.Found = [one, two];
        Check(true, "devices");
        var phones = Phones();
        if (phones.Length != 2 || phones[0].Right != phones[1].Left || phones[0].Top != phones[1].Top ||
            Math.Abs(phones[0].Width - phones[1].Width) > 1 || phones[0].Left != 0 || phones[1].Right != picker.Width ||
            !phones[0].Checked || phones[1].Checked || picker.SelectedItem != one ||
            picker.Controls.OfType<Button>().Any(c => c.Visible))
            throw new Exception("Two phones should share one row with the original selection preserved.");
        if (capture)
        {
            // Hit the second device directly without moving the user's mouse.
            var point = phones[1].PointToScreen(new Point(phones[1].Width / 2, phones[1].Height / 2));
            var target = Control.FromHandle(WindowFromPoint(point));
            if (target != phones[1]) throw new Exception("The second phone is obscured.");
            var offset = target.PointToClient(point);
            nint coords = (offset.Y << 16) | offset.X;
            SendPopupMessage(target.Handle, 0x201, 1, coords);
            SendPopupMessage(target.Handle, 0x202, 0, coords);
        }
        else phones[1].AccessibilityObject.DoDefaultAction();
        search.Found = [one with { Name = "华为 Pura 80" }, two];
        Check(true, "selected");
        if (picker.SelectedItem != two || !phones[1].Checked || phones[0].Checked)
            throw new Exception("Discovery replaced the explicit selection.");
        search.Found = [one, two, .. Enumerable.Range(3, 3).Select(i =>
            new NearbyDevice($"华为 Mate {i}0", $"00:00:00:00:00:0{i}"))];
        Check(true, "paged");
        FindButton(picker, "下一页").PerformClick();
        Check(false, "page-two");
        if (picker.SelectedItem != null || Phones().Any(p => p.Checked))
            throw new Exception("A phone off the current page must not be paired.");
        FindButton(picker, "下一页").PerformClick();
        var last = search.Found[^1];
        Phones().Single().AccessibilityObject.DoDefaultAction();
        Check(true, "last");
        if (picker.SelectedItem != last || FindButton(picker, "下一页").Enabled)
            throw new Exception("Last phone was not reachable.");
        var key = Message.Create(Phones()[0].Handle, 0x100, (nint)Keys.Left, 0);
        Phones()[0].Focus();
        Phones()[0].PreProcessMessage(ref key);
        if (picker.SelectedItem != search.Found[3] || !Phones()[1].Checked)
            throw new Exception("Keyboard selection failed across a page boundary.");
        FindButton(picker, "上一页").PerformClick();
        Check(false, "previous");
        Phones()[1].AccessibilityObject.DoDefaultAction();
        search.Found = [search.Found[2], search.Found[3], two with { Name = "自定义的新名字" }, one];
        Check(true, "reordered");
        if (picker.SelectedItem?.Address != two.Address || !Phones()[0].Checked || Phones()[0].Text != "自定义的新名字")
            throw new Exception("The selected phone was lost after a move and rename.");
        popup.ApplyTheme(PopupTheme.Light);
        search.Found = [one, two];
        Check(true, "two-light");
        popup.ApplyTheme(PopupTheme.Dark);
        retry.PerformClick();
        Check(false, "rescan");
        const string sameName = "HUAWEI Mate 80 Pro Max";
        search.Found = [one with { Name = sameName }, two with { Name = sameName }];
        Check(false, "same-name");
        if (Phones()[0].AccessibleName?.Contains("00:01") != true || Phones()[1].AccessibleName?.Contains("00:02") != true)
            throw new Exception("Identically named phones must be distinguishable.");
        Phones()[1].AccessibilityObject.DoDefaultAction();
        if (picker.SelectedItem is not { Name: sameName } || picker.SelectedItem.Address != two.Address)
            throw new Exception("Disambiguation must not change the saved name or pairing target.");
        search.Found = [];
        search.Searching = false;
        search.Failed = true;
        Check(false, "disabled");
        popup.ApplyTheme(PopupTheme.Light);
        search.Found = [one];
        Check(true, "light");
        if (wifiChecks != 2 || search.Starts != 2) throw new Exception("Rescan bypassed radio checks.");
        popup.FitTo(work, new Rectangle(work.Left, work.Bottom, 16, 16));
        if (popup.Left != work.Left + gap) throw new Exception("Popup overflowed the left edge.");
        popup.FitTo(work, new Rectangle(work.Right - 16, work.Bottom, 16, 16));
        if (popup.Right != work.Right - gap) throw new Exception("Popup overflowed the right edge.");
        popup.FitTo(work, new Rectangle(center - 16, work.Top - 32, 32, 32));
        if (popup.Top != work.Top + gap || popup.Left + popup.Width / 2 != center)
            throw new Exception("Top taskbar placement failed.");
        var overflow = new Rectangle(center - 16, work.Bottom - 80, 32, 32);
        popup.FitTo(work, overflow);
        if (popup.Bottom != overflow.Top - gap || popup.Left + popup.Width / 2 != center)
            throw new Exception("Overflow icon anchor was ignored.");
        File.WriteAllLines(Path.Combine(path, "changes.csv"), trace);
        Console.WriteLine($"Passed: anchored resize and stable discovery at {popup.DeviceDpi} DPI, animation={UiMotion.Enabled}.");
        popup.Hide();
    }
}
