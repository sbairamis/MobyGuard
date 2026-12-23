using MobyGuard.Services;

namespace MobyGuard.Tests;

public class RetentionRunTrackerTests
{
    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public void FinishedRuns_AreForgottenAnHourAfterTheyFinish_WhileRunningOnesAreKept()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var tracker = new RetentionRunTracker(clock);

        var finished = tracker.Start(1, "nightly", dryRun: false, startedBy: "Admin");
        var running = tracker.Start(2, "weekly", dryRun: true, startedBy: "Admin");
        Assert.Equal(clock.GetUtcNow().UtcDateTime, finished.StartedAt);

        finished.Fail("_internalServerError");

        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.NotNull(tracker.Get(finished.Id));

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(tracker.Get(finished.Id));
        Assert.NotNull(tracker.Get(running.Id));
    }
}
