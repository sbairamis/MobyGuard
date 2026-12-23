namespace MobyGuard.Services;

/// <summary>
/// Lets only one live retention run (manual or scheduled) modify the registry at a time. Overlapping runs would
/// act on stale snapshots of each other's deletions, and a retried request (double click, or a client that timed
/// out while the server kept deleting) would otherwise start a second pass over the same repositories.
/// </summary>
public sealed class RetentionRunGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    /// <summary>Returns a lease that must be disposed to let the next run in, or null when a run is in progress.</summary>
    public IDisposable? TryEnter() => _semaphore.Wait(0) ? new Lease(_semaphore) : null;

    private sealed class Lease(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }
}
