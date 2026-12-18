namespace Hub.Messaging;

public interface IEventPublisher
{
    /// <summary>
    /// Publishes <paramref name="payload"/> as JSON to a topic or queue. The message id is unique per call (the
    /// idempotency key consumers dedupe on, Sprint 9), <c>Subject</c> and the <c>eventType</c> property carry
    /// <paramref name="eventType"/>, and the current correlation id travels as <c>CorrelationId</c>.
    /// </summary>
    Task PublishAsync<T>(string destination, string eventType, T payload, CancellationToken ct);
}
