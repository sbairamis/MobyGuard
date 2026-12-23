using MobyGuard.Auth;
using Microsoft.Extensions.Logging;

namespace MobyGuard.Tests;

public class SetupTokenServiceTests
{
    [Fact]
    public void EnsureTokenGenerated_LogsTheTokenAloneOnTheLineAfterItsLabel_InsideAFrame()
    {
        var logger = new CapturingLogger();
        var token = new SetupTokenService(logger).EnsureTokenGenerated();

        var entry = Assert.Single(logger.Messages);
        var lines = entry.Split('\n');
        var label = Array.IndexOf(lines, "Setup token:");
        Assert.True(label >= 0, entry);
        Assert.Equal(token, lines[label + 1]);
        Assert.Single(lines, line => line.Contains("Setup token", StringComparison.Ordinal));
        Assert.StartsWith("=====", lines[0]);
        Assert.StartsWith("=====", lines[^1]);
    }

    [Fact]
    public void EnsureTokenGenerated_LogsOnlyOnce_WhileTheTokenIsUnused()
    {
        var logger = new CapturingLogger();
        var service = new SetupTokenService(logger);

        var first = service.EnsureTokenGenerated();
        var second = service.EnsureTokenGenerated();

        Assert.Equal(first, second);
        Assert.Single(logger.Messages);
    }

    private sealed class CapturingLogger : ILogger<SetupTokenService>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
