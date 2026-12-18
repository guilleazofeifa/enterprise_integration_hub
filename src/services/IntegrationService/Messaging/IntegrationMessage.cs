namespace IntegrationService.Messaging;

/// <summary>Transport-independent view of a message taken from <c>integration-queue</c>.</summary>
public sealed record IntegrationMessage(
    string MessageId,
    string EventType,
    string CorrelationId,
    int DeliveryCount,
    BinaryData Body);

public interface IIntegrationHandler
{
    /// <summary>
    /// Handle one message. Throwing abandons it: Service Bus redelivers until the queue's max delivery count, then
    /// moves it to the dead-letter queue (integration-dlq, PLAN.md section 12).
    /// </summary>
    Task HandleAsync(IntegrationMessage message, CancellationToken ct);
}
