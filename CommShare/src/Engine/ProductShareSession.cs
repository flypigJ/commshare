using System.Diagnostics;
using System.Security.Cryptography;
using HwCommShare.Independent;

internal static class ProductShareSession
{
    private const string WintunHash = "E5DA8447DC2C320EDC0FC52FA01885C103DE8C118481F683643CACC3220DAFCE";

    internal static FileStream? TryPreVerifyWintun()
    {
        try
        {
            string wintun = Path.Combine(AppContext.BaseDirectory, "wintun.dll");
            var stream = new FileStream(wintun, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(WintunHash, StringComparison.Ordinal))
                {
                    stream.Dispose();
                    return null;
                }
                return stream;
            }
            catch { stream.Dispose(); return null; }
        }
        catch { return null; }
    }

    internal static async Task<int> RunAsync(Guid id, Func<string[], CancellationToken, Task<int>> run,
        string? sessionDirectory = null, bool wintunPreVerified = false)
    {
        long startTick = Environment.TickCount64;
        var startedAt = DateTimeOffset.UtcNow;
        sessionDirectory ??= ProductStorage.Session;
        Directory.CreateDirectory(sessionDirectory);
        string current = Path.Combine(sessionDirectory, "current.json");
        string status = Path.Combine(sessionDirectory, $"{id:N}.status.json");
        string stop = Path.Combine(sessionDirectory, $"{id:N}.stop");
        string report = Path.Combine(sessionDirectory, $"{id:N}.report.json");
        using var sessionLock = LockSession(sessionDirectory);
        if (sessionLock is null) return 4;

        using var process = Process.GetCurrentProcess();
        void WriteState(string phase, int? exitCode = null, string? action = null, string? recovery = null) =>
            ProductStorage.WriteJson(current, new
            {
                id = id.ToString("N"), phase, exitCode, action, recovery, pid = process.Id,
                started = startedAt, updated = DateTimeOffset.UtcNow
            });

        WriteState("starting");
        using var cancellation = new CancellationTokenSource();
        using var finished = new CancellationTokenSource();
        Task<bool> stopMonitor = WatchStopAsync(stop, status, cancellation, finished.Token);
        Task<WlanStationLease.RecoveryProfile?>? wifiProfile = null;
        string action = "dependencies";
        string? recovery = null;
        int exit = 3;
        try
        {
            var radioState = WifiAvailability.IsOffAsync();
            wifiProfile = Task.Run(WlanStationLease.CaptureRecoveryProfile);
            string wintun = Path.Combine(AppContext.BaseDirectory, "wintun.dll");
            FileStream? dll = null;
            try
            {
                if (!wintunPreVerified)
                {
                    dll = File.OpenRead(wintun);
                    if (!Convert.ToHexString(SHA256.HashData(dll)).Equals(WintunHash, StringComparison.Ordinal))
                        throw new InvalidDataException("The installed Wintun DLL does not match the packaged release.");
                }
                // Loading Npcap before the install dialog could fail its native
                // type initializer for the entire lifetime of the approved engine.
                HwCommShare.RawIp.NpcapSession.RequireInstalled();

                // Overlap radio check and WLAN profile capture with session startup instead of
                // blocking t=0 Bluetooth/Wintun/Wi-Fi Direct preparation (~580ms saved).
                if (radioState.IsCompletedSuccessfully && radioState.Result)
                {
                    action = "wifi-off";
                    return exit;
                }
                bool radioOffDetected = false;
                _ = radioState.ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result)
                    {
                        radioOffDetected = true;
                        cancellation.Cancel();
                    }
                }, TaskScheduler.Default);

                action = "sharing";
                exit = await run(
                [
                    "--state", ProductStorage.Pairing, "--target-file", ProductStorage.TargetFile,
                    "--start-tick", startTick.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--output", report, "--progress", Path.Combine(sessionDirectory, $"{id:N}.progress.json"),
                    "--network", "true", "--phone-route", "true", "--p2p-profile", "true",
                    "--fast-link", "true", "--wintun-dll", wintun,
                    "--internet-sharing", "true", "--internet-status", status, "--internet-stop-file", stop,
                    "--seconds", "86400", "--connectivity-host", "www.microsoft.com"
                ], cancellation.Token);
                if (radioOffDetected) action = "wifi-off";
            }
            finally { dll?.Dispose(); }
        }
        catch (Exception error)
        {
            ProductStorage.WriteJson(report, new { action, error = error.GetType().Name, error.HResult, site = error.TargetSite?.Name });
        }
        finally
        {
            finished.Cancel();
            bool startupTimedOut = await stopMonitor;
            bool userStopped = File.Exists(stop);
            if (!userStopped && action == "sharing" && exit != 0 && await WifiAvailability.IsOffAsync())
                action = "wifi-off";
            else if (!userStopped && ProductStorage.ReadJson(status) is { } last &&
                last.TryGetProperty("linkLost", out var lost) && lost.ValueKind == System.Text.Json.JsonValueKind.True &&
                last.TryGetProperty("removed", out var removed) && removed.ValueKind == System.Text.Json.JsonValueKind.True)
                action = "wifi-direct-lost";
            if (File.Exists(status) && action is not ("wifi-off" or "wifi-direct-lost"))
            {
                WriteState("recovering", exit);
                try
                {
                    var captured = wifiProfile is not null ? await wifiProfile : null;
                    recovery = await WlanStationLease.RecoverAsync(captured);
                }
                catch (Exception error) { recovery = error.GetType().Name; }
            }
            if (startupTimedOut && action != "wifi-off") action = "startup-timeout";
            WriteState(startupTimedOut ? "failed" : File.Exists(stop) && ProductStorage.ReadJson(status)?.GetProperty("phase").GetString() != "failed" ? "stopped" :
                exit == 0 ? "stopped" : "failed", exit, action, recovery);
            File.Delete(stop);
        }
        return exit;
    }

    private static FileStream? LockSession(string sessionDirectory)
    {
        try
        {
            return new FileStream(Path.Combine(sessionDirectory, "worker.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
        {
            return null;
        }
    }

    private static async Task<bool> WatchStopAsync(string path, string status, CancellationTokenSource cancellation, CancellationToken done)
    {
        var startup = Stopwatch.StartNew();
        bool started = false;
        try
        {
            while (true)
            {
                if (File.Exists(path))
                {
                    if (started) await Task.Delay(TimeSpan.FromSeconds(4), done);
                    cancellation.Cancel();
                    return false;
                }
                started |= File.Exists(status);
                if (!started && startup.Elapsed >= TimeSpan.FromSeconds(90))
                {
                    cancellation.Cancel();
                    return true;
                }
                await Task.Delay(250, done);
            }
        }
        catch (OperationCanceledException) when (done.IsCancellationRequested) { }
        return false;
    }
}
