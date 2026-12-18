using Hub.Messaging.Outbox;
using Microsoft.Extensions.Logging;

namespace Hub.Messaging;

/// <summary>Used when Service Bus is not configured (local development): direct events are logged and dropped, and outbox events are never reported as published.</summary>
public sealed partial class NoOpEventPublisher(ILogger<NoOpEventPublisher> logger) : IEventPublisher
{
    public Task PublishAsync<T>(string destination, string eventType, T payload, CancellationToken ct)
    {
        LogDropped(eventType, destination);
        return Task.CompletedTask;
    }

    public Task PublishStoredAsync(OutboxEvent outboxEvent, CancellationToken ct)
    {
        // Never report an outbox event as delivered when there is no broker: it must stay pending until Service Bus is configured.
        throw new InvalidOperationException("Service Bus is not configured; outbox events cannot be published.");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Service Bus is not configured; dropping {EventType} for {Destination}.")]
    private partial void LogDropped(string eventType, string destination);
}
