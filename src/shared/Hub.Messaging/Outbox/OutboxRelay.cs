using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Hub.Messaging.Outbox;

/// <summary>A batch of pending events from one entity document, with what is needed to clear them.</summary>
public sealed record PendingOutbox(string DocumentId, string PartitionKey, string ETag, IReadOnlyList<OutboxEvent> Events);

public interface IOutboxSource
{
    Task<IReadOnlyList<PendingOutbox>> GetPendingAsync(int limit, CancellationToken ct);

    /// <summary>Removes the published events from the document. Returns false when the document changed meanwhile (retried next poll).</summary>
    Task<bool> CompleteAsync(PendingOutbox pending, IReadOnlyCollection<string> publishedIds, CancellationToken ct);
}

public sealed class OutboxRelayOptions
{
    public const string SectionName = "Outbox";

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    public int BatchSize { get; set; } = 50;
}

/// <summary>
/// Publishes events recorded in the same write as the data change (Transactional Outbox, PLAN.md section 13). Delivery is
/// at-least-once: a crash between publishing and clearing republishes with the same message id, which duplicate
/// detection and idempotent consumers absorb. Events of one document go out in the order they were recorded.
/// </summary>
public sealed partial class OutboxRelay(IOutboxSource source, IEventPublisher publisher, OutboxRelayOptions options, ILogger<OutboxRelay> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var published = 0;
            try
            {
                published = await RelayOnceAsync(stoppingToken);
            }
#pragma warning disable CA1031 // The relay must survive any single failure (Cosmos, broker, credentials) and try again.
            catch (Exception e) when (e is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogFailed(e);
            }

            // Keep draining while there is work; sleep only when idle or failing.
            if (published == 0)
            {
                await Task.Delay(options.PollInterval, stoppingToken);
            }
        }
    }

    /// <summary>
    /// One pass. A document that cannot be published (rejected event, broker error) is logged and skipped so it cannot block the
    /// others; its unsent events stay pending and are retried on the next pass.
    /// </summary>
    /// <returns>The number of events published in this pass.</returns>
    public async Task<int> RelayOnceAsync(CancellationToken ct)
    {
        var total = 0;
        foreach (var pending in await source.GetPendingAsync(options.BatchSize, ct))
        {
            var done = new List<string>();
            try
            {
                foreach (var e in pending.Events)
                {
                    await publisher.PublishStoredAsync(e, ct);
                    done.Add(e.Id);
                }
            }
#pragma warning disable CA1031 // Isolate the failing document; the rest of the batch must still go out.
            catch (Exception e) when (e is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogDocumentFailed(pending.DocumentId, e);
            }

            // Clear what did go out even if a later event failed, so only the unsent tail is retried. A failure here only means
            // those events are republished next pass (same message ids), so it must not hide the publish failure above.
            if (done.Count > 0)
            {
                try
                {
                    if (!await source.CompleteAsync(pending, done, ct))
                    {
                        LogContended(pending.DocumentId);
                    }
                }
#pragma warning disable CA1031
                catch (Exception e) when (e is not OperationCanceledException)
#pragma warning restore CA1031
                {
                    LogClearFailed(pending.DocumentId, e);
                }
            }

            total += done.Count;
        }

        return total;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox document {DocumentId} could not be fully published; its remaining events stay pending.")]
    private partial void LogDocumentFailed(string documentId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox document {DocumentId}: published events could not be cleared; they will be re-sent (duplicates are dropped by message id).")]
    private partial void LogClearFailed(string documentId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox relay pass failed; will retry.")]
    private partial void LogFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Outbox document {DocumentId} changed while publishing; its events will be re-sent (duplicates are dropped by message id).")]
    private partial void LogContended(string documentId);
}
