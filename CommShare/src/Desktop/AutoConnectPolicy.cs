namespace CommShare.Desktop;

internal enum AutoConnectMode { Off, Offline }

// All transitions run on the tray thread, including the final decision after
// asynchronous network checks have completed.
internal sealed class AutoConnectPolicy(AutoConnectMode mode)
{
    internal AutoConnectMode Mode { get; private set; } = mode;
    internal bool Paused { get; private set; }
    private int transientFailures;
    private long lastAttemptMs;
    private long nextAllowedMs;
    private bool retryScheduled;

    internal void SetMode(AutoConnectMode value)
    {
        Mode = value;
        ResetBackoff();
    }

    internal bool CanAutoConnect(bool canUseSavedPhone, bool grantReady, bool hasActiveSession,
        long nowMs, bool waking = false)
    {
        if (Mode == AutoConnectMode.Off || Paused || !canUseSavedPhone || !grantReady || hasActiveSession)
            return false;
        return nowMs >= nextAllowedMs || (waking && lastAttemptMs > 0 && nowMs - lastAttemptMs >= 15000);
    }

    internal void RecordAttempt(long nowMs)
    {
        retryScheduled = false;
        lastAttemptMs = nowMs;
        nextAllowedMs = nowMs + 15000;
    }

    private void ResetBackoff()
    {
        retryScheduled = false;
        transientFailures = 0;
        lastAttemptMs = nextAllowedMs = 0;
    }

    internal void RecordManualStop() => Paused = true;

    internal void RecordManualStart()
    {
        Paused = false;
        ResetBackoff();
    }

    internal void RecordConnected() => ResetBackoff();

    // Closing the lid cancels the timer. Reopening it must still deliver the
    // retry if the deadline has not passed yet.
    internal int RemainingRetryMs(long nowMs) =>
        retryScheduled ? (int)Math.Max(0, nextAllowedMs - nowMs) : 0;

    internal int? RecordSessionEnd(string? failedAt, bool needsPairing, bool cancelled, long nowMs)
    {
        retryScheduled = false;
        if (cancelled) return null;
        if (needsPairing || failedAt is "trust" or "identity-mismatch" or "local-binding" or "proof-failed"
            or "group-unavailable" or "mobile-rejected" or "direct-rejected" or "firewall")
        {
            Paused = true;
            return null;
        }
        if (Paused || Mode == AutoConnectMode.Off) return null;
        transientFailures = Math.Min(transientFailures + 1, 3);
        if (Mode == AutoConnectMode.Offline && transientFailures <= 2 &&
            failedAt is "bluetooth" or "bluetooth-lost" or "bluetooth-busy" or "direct-setup" or "direct-busy"
                or "interface-timeout" or "interface-exchange" or "phone-join" or "mobile-timeout" or "data-channel"
                or "wifi-direct-lost" or "AuthenticationDeadline" or "PeerClosed" or "BrControlStoppedAuthentication")
        {
            // If a live link dropped during sleep, the uplink check already
            // gives Wi-Fi time to recover. Do not add a startup failure delay.
            int retryMs = transientFailures == 2 ? 12000 :
                failedAt is "wifi-direct-lost" or "bluetooth-lost" ? 0 : 3000;
            retryScheduled = true;
            nextAllowedMs = nowMs + retryMs;
            return retryMs;
        }
        nextAllowedMs = nowMs + (transientFailures switch { 1 => 20000, 2 => 40000, _ => 90000 });
        return null;
    }
}
