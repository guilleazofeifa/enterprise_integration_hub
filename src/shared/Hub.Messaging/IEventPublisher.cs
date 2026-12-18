using Hub.Messaging.Outbox;

namespace Hub.Messaging;

public interface IEventPublisher
{
    /// <summary>
    /// Publishes <paramref name="payload"/> as JSON to a topic or queue. The message id is unique per call,
    /// <c>Subject</c> and the <c>eventType</c> property carry <paramref name="eventType"/>, and the current correlation id
    /// travels as <c>CorrelationId</c>. Not atomic with any database write: use the outbox for domain events.
    /// </summary>
    Task PublishAsync<T>(string destination, string eventType, T payload, CancellationToken ct);

    /// <summary>Publishes an event recorded in the outbox: its id is the message id and its stored correlation id is kept.</summary>
    Task PublishStoredAsync(OutboxEvent outboxEvent, CancellationToken ct);
}
