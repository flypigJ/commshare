using System.Runtime.InteropServices;
using HwCommShare.Independent;

namespace CommShare.Desktop;

internal static class WindowsUplink
{
    internal static UplinkState State { get; set; } = UplinkState.Online;
    internal static Task<UplinkState> ReadAsync(CancellationToken token) => Task.FromResult(State);
}

internal static class WakeChecks
{
    internal static void Run(SharingWindow popup)
    {
        popup.PrepareSharingAsync().GetAwaiter().GetResult();
        SharingGrant.DelayConnection = true;
        var notices = new List<NetworkNotice>();
        popup.NetworkChanged += notices.Add;
        int starts = 0, radioChecks = 0;
        using var coordinator = new AutoConnectCoordinator(AutoConnectMode.Offline,
            () => popup.CanUseSavedPhone, () => popup.IsGrantReady, () => popup.IsSessionActive,
            () =>
            {
                starts++;
                popup.StartAutoSharing();
            }, action => popup.BeginInvoke(action), _ =>
            {
                radioChecks++;
                return Task.FromResult(WifiReadiness.Unchanged);
            });
        popup.LidChanged += coordinator.NotifyLidChanged;
        popup.SessionReady += coordinator.NotifyConnected;
        popup.SessionEnded += coordinator.NotifySessionEnd;
        popup.ManualStopRequested += coordinator.NotifyManualStop;
        popup.CheckNetworkBeforeRetry = true;
        coordinator.Start();
        Pump(1150);
        if (starts != 0 || radioChecks != 0) throw new Exception("Online startup touched the radio or connected a phone.");

        WindowsUplink.State = UplinkState.Disconnected;
        Lid(popup, false);
        Lid(popup, true);
        Pump(100);
        Lid(popup, false);
        Pump(900);
        if (starts != 0) throw new Exception("Closing the lid did not cancel pending fallback.");

        for (int i = 0; i < 4; i++) Lid(popup, true);
        Pump(1200);
        if (starts != 1 || !popup.IsSessionActive || popup.Visible)
            throw new Exception("A burst of lid events should start one silent, paired session.");
        if (radioChecks != 1 || notices.Count != 0) throw new Exception("Premature ready notice or duplicate radio request.");
        SharingGrant.WriteStatus("auto", "no-default");
        Pump(240);
        SharingGrant.WriteStatus("auto", "wifi-limited");
        Pump(240);
        if (!notices.SequenceEqual([NetworkNotice.Connected | NetworkNotice.Fallback]))
            throw new Exception("Expected one combined notice after the hidden session actually switched.");
        SharingGrant.WriteStatus("auto", "wifi-online");
        Pump(240);
        SharingGrant.WriteStatus("auto", "wifi-limited");
        Pump(240);
        if (notices.Count != 2 || notices[1] != NetworkNotice.Fallback)
            throw new Exception("Recovery failed to rearm a subsequent genuine outage.");
        string current = Path.Combine(ProductStorage.PreparedSession, "current.json");
        void Finish(string phase)
        {
            var id = ProductStorage.ReadJson(current)!.Value.GetProperty("id").GetString();
            ProductStorage.WriteJson(current, new { id, phase, action = "wifi-direct-lost" });
        }
        Finish("failed");
        Pump(300);
        if (popup.IsSessionActive || starts != 1) throw new Exception("Link loss skipped the network recheck.");
        Pump(1500);
        if (!popup.IsSessionActive || starts != 2) throw new Exception("Transient failure required another OS event.");
        popup.StopSharing();
        Finish("stopped");
        Pump(600);
        Lid(popup, false);
        Lid(popup, true);
        Pump(1200);
        if (popup.IsSessionActive || starts != 2) throw new Exception("Wake overrode manual stop.");
        Console.WriteLine("Passed: online startup, lid events, radio checks, hidden session, notices, retry and manual stop.");
    }

    private static void Pump(int ms)
    {
        long end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
    }

    private static void Lid(SharingWindow popup, bool open)
    {
        nint value = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.StructureToPtr(new Guid("BA3E0F4D-B817-4094-A2D1-D56379E6A0F3"), value, false);
            Marshal.WriteInt32(value, 16, 4);
            Marshal.WriteInt32(value, 20, open ? 1 : 0);
            SendMessage(popup.Handle, 0x218, 0x8013, value);
        }
        finally { Marshal.FreeHGlobal(value); }
    }

    [DllImport("user32.dll")] private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);
}
