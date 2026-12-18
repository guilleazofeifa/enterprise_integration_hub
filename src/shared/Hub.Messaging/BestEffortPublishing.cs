using Microsoft.Extensions.Logging;

namespace Hub.Messaging;

public static partial class BestEffortPublishing
{
    /// <summary>
    /// Publishes without letting a broker failure fail the caller's request. The database write is the source of
    /// truth; the gap this leaves (a committed change whose event is lost) is exactly what the Transactional
    /// Outbox closes in Sprint 9, at which point callers switch to writing an outbox message instead.
    /// </summary>
    public static async Task<bool> TryPublishAsync<T>(
        this IEventPublisher publisher, ILogger logger, string destination, string eventType, T payload, CancellationToken ct)
    {
        try
        {
            await publisher.PublishAsync(destination, eventType, payload, ct);
            return true;
        }
#pragma warning disable CA1031 // Best effort by design: any broker/credential failure is logged, never thrown.
        catch (Exception e) when (e is not OperationCanceledException)
#pragma warning restore CA1031
        {
            LogPublishFailed(logger, e, eventType, destination);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to publish {EventType} to {Destination}; the change is saved but the event was not sent.")]
    private static partial void LogPublishFailed(ILogger logger, Exception exception, string eventType, string destination);
}
