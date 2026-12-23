namespace MobyGuard.Tests;

/// <summary>The system clock, until a test freezes it to control how much time passes.</summary>
public sealed class TestClock : TimeProvider
{
    private DateTimeOffset? _frozenAt;

    public override DateTimeOffset GetUtcNow() => _frozenAt ?? base.GetUtcNow();

    public void Freeze() => _frozenAt = base.GetUtcNow();

    public void Advance(TimeSpan by) => _frozenAt = GetUtcNow() + by;

    public void Reset() => _frozenAt = null;
}
