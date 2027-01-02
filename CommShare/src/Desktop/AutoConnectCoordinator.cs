using System.Net.NetworkInformation;
using HwCommShare.Independent;
using Microsoft.Win32;
using Windows.Networking.Connectivity;

namespace CommShare.Desktop;

internal sealed class AutoConnectCoordinator : IDisposable
{
    private readonly AutoConnectPolicy policy;
    private readonly Func<bool> canUseSavedPhone;
    private readonly Func<bool> grantReady;
    private readonly Func<bool> hasActiveSession;
    private readonly Action startAutoSharing;
    private readonly Action<Action> invokeUi;
    private readonly Func<CancellationToken, Task<WifiReadiness>> ensureWifi;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? pending;
    private bool recheck, wakePending, suspended, lidClosed;
    private bool started;
    private bool disposed;

    internal AutoConnectCoordinator(
        AutoConnectMode mode,
        Func<bool> canUseSavedPhone,
        Func<bool> grantReady,
        Func<bool> hasActiveSession,
        Action startAutoSharing,
        Action<Action> invokeUi,
        Func<CancellationToken, Task<WifiReadiness>> ensureWifi)
    {
        policy = new(mode);
        this.canUseSavedPhone = canUseSavedPhone;
        this.grantReady = grantReady;
        this.hasActiveSession = hasActiveSession;
        this.startAutoSharing = startAutoSharing;
        this.invokeUi = invokeUi;
        this.ensureWifi = ensureWifi;
    }

    internal AutoConnectMode Mode => policy.Mode;

    internal void NotifyGrantReady() => RequestCheck();

    internal void SetMode(AutoConnectMode mode)
    {
        CancelCheck();
        policy.SetMode(mode);
        RequestCheck();
    }

    internal void Start()
    {
        if (started || disposed) return;
        started = true;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        try { NetworkInformation.NetworkStatusChanged += OnNetworkStatusChanged; }
        catch (System.Runtime.InteropServices.COMException) { } // Address and power notifications remain available.
        RequestCheck(waking: Mode == AutoConnectMode.Offline);
        _ = TrimAfterStartupAsync();
    }

    private async Task TrimAfterStartupAsync()
    {
        try
        {
            await Task.Delay(3000, lifetime.Token);
            MemoryTrimmer.TrimWorkingSet(compactLoh: true);
        }
        catch (OperationCanceledException) { }
    }

    internal void NotifyConnected()
    {
        CancelCheck();
        policy.RecordConnected();
    }

    internal void NotifyManualStop()
    {
        CancelCheck();
        policy.RecordManualStop();
    }

    internal void NotifyManualStart()
    {
        CancelCheck();
        policy.RecordManualStart();
    }

    internal void NotifyPairingCompleted()
    {
        NotifyManualStart();
        RequestCheck();
    }

    internal void NotifySessionEnd(string? failedAt, bool needsPairing, bool cancelled)
    {
        CancelCheck();
        int? retry = policy.RecordSessionEnd(failedAt, needsPairing, cancelled, Environment.TickCount64);
        if (retry.HasValue) RequestCheck(delayMs: retry.Value);
    }

    internal void NotifyLidChanged(bool open)
    {
        lidClosed = !open;
        if (open) Resume();
        else CancelCheck();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) invokeUi(Resume);
        else if (e.Mode == PowerModes.Suspend) invokeUi(() =>
        {
            suspended = true;
            CancelCheck();
        });
    }

    private void Resume()
    {
        suspended = false;
        RequestCheck(waking: true);
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e) =>
        invokeUi(() => RequestCheck(delayMs: 250));

    private void OnNetworkStatusChanged(object sender) => invokeUi(() =>
    {
        // NCSI can change from Internet to local-only without an address change.
        if (Mode == AutoConnectMode.Offline) RequestCheck(delayMs: 250);
    });

    private void CancelCheck()
    {
        var previous = pending;
        pending = null;
        recheck = wakePending = false;
        previous?.Cancel();
    }

    private void RequestCheck(bool waking = false, int delayMs = 0)
    {
        if (!started || disposed || suspended || lidClosed || hasActiveSession() || policy.Paused ||
            Mode == AutoConnectMode.Off) return;
        if (pending is not null)
        {
            recheck = true;
            wakePending |= waking;
            return;
        }
        if (waking) delayMs = Math.Max(delayMs, policy.RemainingRetryMs(Environment.TickCount64));
        pending = new CancellationTokenSource();
        _ = CheckAsync(pending, waking, delayMs);
    }

    private async Task CheckAsync(CancellationTokenSource check, bool waking, int delayMs)
    {
        var token = check.Token;
        bool CanStart() => !token.IsCancellationRequested && policy.CanAutoConnect(canUseSavedPhone(),
            grantReady(), hasActiveSession(), Environment.TickCount64, waking);
        try
        {
            long due = Environment.TickCount64 + delayMs;
            while (delayMs > 0)
            {
                await Task.Delay(delayMs, token);
                delayMs = (int)(due - Environment.TickCount64);
            }
            if (!CanStart()) return;
            if (!await OfflineCheck.ConfirmAsync(waking, WindowsUplink.ReadAsync, token)) return;
            if (!CanStart()) return;
            var wifi = await ensureWifi(token);
            if (wifi == WifiReadiness.Blocked || !CanStart()) return;
            if (wifi == WifiReadiness.Enabled)
            {
                // The newly enabled station may reconnect to a saved network.
                await Task.Delay(3000, token);
                if (!await OfflineCheck.ConfirmAsync(false, WindowsUplink.ReadAsync, token)) return;
            }

            // Remain on the UI thread from the last guard through session creation.
            if (!CanStart()) return;
            policy.RecordAttempt(Environment.TickCount64);
            startAutoSharing();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { } // Radio or uplink unavailable. Wait for the next network event.
        finally
        {
            check.Dispose();
            if (pending == check)
            {
                pending = null;
                bool again = recheck, wake = wakePending;
                recheck = wakePending = false;
                if (again) RequestCheck(waking: wake);
            }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        try { NetworkInformation.NetworkStatusChanged -= OnNetworkStatusChanged; }
        catch (System.Runtime.InteropServices.COMException) { }
        CancelCheck();
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
