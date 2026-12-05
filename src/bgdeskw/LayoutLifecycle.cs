namespace BgDesk;

// A resize holds the write lease across the host's RDP request. Normal area
// operations take read leases so a resize cannot race an admitted action.
static class LayoutLifecycle
{
    static readonly ReaderWriterLockSlim Gate = new(LockRecursionPolicy.SupportsRecursion);
    static volatile bool _uncertain;

    public static IDisposable Enter(int timeoutMs = 3000)
    {
        if (!Gate.TryEnterReadLock(timeoutMs)) throw new InvalidOperationException("The desktop is changing resolution; try again.");
        if (_uncertain) { Gate.ExitReadLock(); throw new InvalidOperationException("The desktop resolution could not be verified. Restart the background session before continuing."); }
        return new Lease(false);
    }
    public static IDisposable Begin(int timeoutMs = 3000)
    {
        if (!Gate.TryEnterWriteLock(timeoutMs)) throw new InvalidOperationException("A work area is busy. Wait for its current action and retry.");
        return new Lease(true);
    }
    public static void Verified() => _uncertain = false;
    public static void Uncertain() => _uncertain = true;

    sealed class Lease(bool write) : IDisposable
    {
        bool disposed;
        public void Dispose() { if (disposed) return; disposed = true; if (write) Gate.ExitWriteLock(); else Gate.ExitReadLock(); }
    }
}
