namespace CleanShare.Desktop;

// A lock, suspend or receiver restart invalidates offers queued before the change.
internal sealed class ReceiverSession
{
    private int generation;
    private bool locked, suspended;

    internal int Generation => Volatile.Read(ref generation);
    internal bool Blocked => locked || suspended;
    internal bool CanReceive(int started, bool receiving, bool paused) =>
        started == Generation && !Blocked && receiving && !paused;

    internal void ReceiverChanging() => Interlocked.Increment(ref generation);

    internal void SetSession(bool? isLocked = null, bool? isSuspended = null)
    {
        locked = isLocked ?? locked;
        suspended = isSuspended ?? suspended;
        ReceiverChanging();
    }
}
