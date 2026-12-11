using System.Threading.Channels;
using MobyGuard.Helpers;

namespace MobyGuard.Services;

public sealed record OutboundWebhookEvent(string EventKind, string Actor, string RepositoryName, string ReferenceOrDetail);

/// <summary>
/// Hands Slack, Discord and Teams notifications to <see cref="OutboundWebhookWorker"/> so they are sent after the
/// request that caused them has answered. The registry waits for MobyGuard's reply to every notification it sends
/// (2s in the README's config) and resends the batch when it times out, so delivering to a slow chat endpoint
/// inline produced duplicate audit rows and duplicate messages.
/// </summary>
public sealed class OutboundWebhookQueue(ILogger<OutboundWebhookQueue> logger)
{
    internal const int Capacity = 1000;

    private readonly Channel<OutboundWebhookEvent> _channel = Channel.CreateBounded<OutboundWebhookEvent>(
        new BoundedChannelOptions(Capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    private int _pending;

    internal ChannelReader<OutboundWebhookEvent> Reader => _channel.Reader;

    /// <summary>Queues a notification. Never waits: when the queue is full the notification is dropped and logged.</summary>
    public void Enqueue(string eventKind, string actor, string repositoryName, string referenceOrDetail)
    {
        Interlocked.Increment(ref _pending);
        if (_channel.Writer.TryWrite(new OutboundWebhookEvent(eventKind, actor, repositoryName, referenceOrDetail)))
        {
            return;
        }

        Interlocked.Decrement(ref _pending);
        logger.LogWarning(
            "Outbound webhook queue is full ({Capacity} notifications waiting); dropped the {EventKind} notification for {Repository}.",
            Capacity, LogSanitizer.Clean(eventKind), LogSanitizer.Clean(repositoryName));
    }

    internal void MarkDelivered() => Interlocked.Decrement(ref _pending);

    /// <summary>Waits until every queued notification has been handled. For tests and diagnostics.</summary>
    internal async Task WaitUntilIdleAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (Volatile.Read(ref _pending) > 0)
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"{Volatile.Read(ref _pending)} outbound webhook notification(s) still pending after {timeout}.");
            }

            await Task.Delay(10);
        }
    }
}

public sealed class OutboundWebhookWorker(
    OutboundWebhookQueue queue,
    IServiceScopeFactory scopeFactory,
    ILogger<OutboundWebhookWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var item in queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var dispatcher = scope.ServiceProvider.GetRequiredService<OutboundWebhookDispatcher>();
                    await dispatcher.DispatchEventAsync(item.EventKind, item.Actor, item.RepositoryName, item.ReferenceOrDetail);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Unexpected error while delivering the {EventKind} notification for {Repository}.",
                        LogSanitizer.Clean(item.EventKind),
                        LogSanitizer.Clean(item.RepositoryName));
                }
                finally
                {
                    queue.MarkDelivered();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
