using System.Net;
using System.Threading.RateLimiting;
using MobyGuard.Helpers;

namespace MobyGuard.Auth;

/// <summary>
/// Limits how many passwords are checked at the same time, because each check keeps one processor core busy, also
/// for a name that does not exist. Checks over a limit wait for their turn without occupying a thread.
/// <list type="bullet">
/// <item>One client address gets at most half of the cores, so that it cannot hold up everybody else.</item>
/// <item>All sign-ins that are new to the server together get at most half of the cores, so that a flood from many
/// addresses cannot use up the processor.</item>
/// <item>Sign-ins that worked before from the same address do not share that half, so CI jobs go on during a flood.</item>
/// </list>
/// Half of the cores means at least two checks at a time.
/// </summary>
public sealed class PasswordCheckLimiter : IDisposable
{
    /// <summary>
    /// Checks that may wait, for one client address and for all new sign-ins together. A CI server starting many jobs
    /// stays far below it. It is this long because after a restart every sign-in is new: during a flood they should
    /// get through after a wait, not be refused.
    /// </summary>
    internal const int MaxWaiting = 1_000;

    private readonly PartitionedRateLimiter<(string Client, bool KnownSignIn)> _limiter;

    public PasswordCheckLimiter() : this(Environment.ProcessorCount)
    {
    }

    internal PasswordCheckLimiter(int processorCount)
    {
        var halfOfTheCores = Math.Max(2, processorCount / 2);

        _limiter = PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<(string Client, bool KnownSignIn), string>(check =>
                RateLimitPartition.GetConcurrencyLimiter(check.Client, _ => Options(halfOfTheCores, MaxWaiting))),
            PartitionedRateLimiter.Create<(string Client, bool KnownSignIn), bool>(check =>
                RateLimitPartition.GetConcurrencyLimiter(check.KnownSignIn, known => known
                    ? Options(processorCount, int.MaxValue)
                    : Options(halfOfTheCores, MaxWaiting))));
    }

    /// <summary>
    /// Waits for a turn to check a password. Dispose the lease after the check. It is not acquired when too many
    /// checks are waiting already.
    /// </summary>
    public ValueTask<RateLimitLease> WaitForTurnAsync(IPAddress? clientAddress, bool knownSignIn)
        => _limiter.AcquireAsync((SessionCacheService.NormalizeIpAddress(clientAddress), knownSignIn));

    public void Dispose() => _limiter.Dispose();

    private static ConcurrencyLimiterOptions Options(int permits, int queueLimit) => new()
    {
        PermitLimit = permits,
        QueueLimit = queueLimit,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    };
}
