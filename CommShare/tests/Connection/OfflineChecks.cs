using System.Text.Json;
using CommShare.Desktop;
using static CommShare.Desktop.UplinkState;

internal static class OfflineChecks
{
    internal static async Task RunAsync()
    {
        static AutoConnectMode Read(object settings) => CommShareSettings.ReadMode(JsonSerializer.SerializeToElement(settings));
        if (CommShareSettings.ReadMode(null) != AutoConnectMode.Off ||
            Read(new { autoConnectSameAccount = false }) != AutoConnectMode.Off ||
            Read(new { autoConnectSameAccount = true }) != AutoConnectMode.Off ||
            Read(new { autoConnectWhenOffline = "true" }) == AutoConnectMode.Offline ||
            Read(new { autoConnectWhenOffline = true }) != AutoConnectMode.Offline)
            throw new Exception("Saved-phone fallback requires explicit opt-in.");

        static bool Login(object settings) => CommShareSettings.ReadLoginConsent(JsonSerializer.SerializeToElement(settings));
        var legacy = new { autoConnectSameAccount = true, autoConnectWhenOffline = false };
        if (CommShareSettings.ReadLoginConsent(null) || Login(legacy) ||
            Login(new { autoConnectSameAccount = false }) ||
            !Login(legacy with { autoConnectSameAccount = false }) ||
            Login(new { autoConnectWhenOffline = true, connectAtLogin = true }) ||
            Login(new { autoConnectSameAccount = false, autoConnectWhenOffline = false, connectAtLogin = false }) ||
            !Login(new { connectAtLogin = true }))
            throw new Exception("Startup must not turn conditional or missing settings into an unconditional connection.");

        await Check(true, 800, Disconnected, Disconnected);
        await Check(false, 800, Disconnected, Online);
        await Check(false, 4800, Disconnected, WifiPending, Online);
        await Check(true, 4000, WifiPending, WifiPending);
        await Check(false, 4000, WifiPending, Unknown);
        await Check(false, 1000, Online, Online);
        await Check(false, 1000, Unknown, Unknown);
        await Check(true, 1800, Online, Disconnected, Disconnected);

        using var stop = new CancellationTokenSource();
        try
        {
            await OfflineCheck.ConfirmAsync(true, _ => Task.FromResult(Disconnected), stop.Token,
                (_, token) => { stop.Cancel(); return Task.FromCanceled(token); });
            throw new Exception("A cancelled wake check continued.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        var policy = new AutoConnectPolicy(AutoConnectMode.Offline);
        policy.RecordConnected();
        if (policy.RecordSessionEnd("wifi-direct-lost", false, false, 1000) != 0)
            throw new Exception("A lost live link should check Wi-Fi immediately.");
        policy.RecordManualStart();
        if (policy.RecordSessionEnd("bluetooth", false, false, 1000) != 3000 ||
            policy.RemainingRetryMs(1500) != 2500 || policy.RemainingRetryMs(4500) != 0 ||
            policy.CanAutoConnect(true, true, false, 3999) || !policy.CanAutoConnect(true, true, false, 4000) ||
            policy.RecordSessionEnd("wifi-direct-lost", false, false, 5000) != 12000 ||
            policy.RecordSessionEnd("mobile-timeout", false, false, 20000) != null)
            throw new Exception("Offline retries must back off and stop without further events.");
        foreach (string stage in new[] { "trust", "identity-mismatch", "mobile-rejected", "direct-rejected", "firewall" })
        {
            policy.RecordManualStart();
            if (policy.RecordSessionEnd(stage, false, false, 1000) != null ||
                policy.CanAutoConnect(true, true, false, 900000, true))
                throw new Exception($"Wake ignored a permanent failure at {stage}.");
        }
        policy.RecordManualStart();
        policy.RecordManualStop();
        policy.SetMode(AutoConnectMode.Offline);
        if (policy.CanAutoConnect(true, true, false, 900000, true))
            throw new Exception("A mode change overrode manual stop.");
        Console.WriteLine("Passed: opt-in, login consent migration, wake and Wi-Fi recovery, cancellation, limited Wi-Fi and bounded offline retries.");
    }

    private static async Task Check(bool expected, int expectedMs, params UplinkState[] samples)
    {
        var observations = new Queue<UplinkState>(samples);
        int elapsed = 0;
        bool connect = await OfflineCheck.ConfirmAsync(true, _ => Task.FromResult(observations.Dequeue()),
            CancellationToken.None, (ms, _) => { elapsed += ms; return Task.CompletedTask; });
        if (observations.Count != 0 || connect != expected || elapsed != expectedMs)
            throw new Exception($"Unexpected offline decision for {string.Join(", ", samples)}.");
    }
}
