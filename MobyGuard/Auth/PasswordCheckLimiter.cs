using System.Net;
using System.Threading.RateLimiting;
using MobyGuard.Helpers;

namespace MobyGuard.Auth;

/// <summary>
/// Limits how many passwords are checked at the same time to one per processor core, because each check keeps a core
/// busy. Checks over the limit wait for their turn without occupying a thread. One client address gets at most half
/// of the cores, but at least two checks at a time, so that it cannot hold up everybody else.
/// </summary>
public sealed class PasswordCheckLimiter : IDisposable
{
    /// <summary>Checks of one client address that may wait. A CI server starting many jobs stays far below it.</summary>
    private const int MaxWaitingPerClient = 1_000;

    private readonly PartitionedRateLimiter<string> _limiter;

    public PasswordCheckLimiter() : this(Environment.ProcessorCount)
    {
    }

    internal PasswordCheckLimiter(int processorCount)
    {
        _limiter = PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<string, string>(client =>
                RateLimitPartition.GetConcurrencyLimiter(client, _ => Options(Math.Max(2, processorCount / 2), MaxWaitingPerClient))),
            PartitionedRateLimiter.Create<string, string>(_ =>
                RateLimitPartition.GetConcurrencyLimiter(string.Empty, _ => Options(processorCount, int.MaxValue))));
    }

    /// <summary>
    /// Waits for a turn to check a password. Dispose the lease after the check. It is not acquired when too many
    /// checks of this client are waiting already.
    /// </summary>
    public ValueTask<RateLimitLease> WaitForTurnAsync(IPAddress? clientAddress)
        => _limiter.AcquireAsync(SessionCacheService.NormalizeIpAddress(clientAddress));

    public void Dispose() => _limiter.Dispose();

    private static ConcurrencyLimiterOptions Options(int permits, int queueLimit) => new()
    {
        PermitLimit = permits,
        QueueLimit = queueLimit,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    };
}
