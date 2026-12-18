using System.Text.Json;
using Hub.Messaging;
using Hub.Messaging.Contracts;
using IntegrationService.Erp;

namespace IntegrationService.Messaging;

/// <summary>
/// ERP integration: every order event is mirrored to the ERP with an idempotent upsert, so redelivery (Service Bus is
/// at-least-once) and out-of-band replays are harmless. Customer events are for the CRM adapter, which does not exist yet.
/// </summary>
public sealed partial class ErpIntegrationHandler(IErpClient erp, ProcessingGate gate, ILogger<ErpIntegrationHandler> logger) : IIntegrationHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task HandleAsync(IntegrationMessage message, CancellationToken ct)
    {
        switch (message.EventType)
        {
            case EventTypes.OrderCreated or EventTypes.OrderUpdated or EventTypes.OrderCompleted or EventTypes.OrderFailed:
                var order = Parse(message);
                await SyncAsync(order, message.CorrelationId, ct);
                LogSynced(message.EventType, order.OrderId, message.CorrelationId);
                break;

            case EventTypes.CustomerCreated or EventTypes.CustomerUpdated:
                LogSkipped(message.EventType, message.MessageId);
                break;

            default:
                // A producer/consumer contract mismatch: park it for a human instead of silently dropping the event.
                throw new PermanentIntegrationException($"Unknown event type {message.EventType} (message {message.MessageId}).");
        }
    }

    /// <summary>
    /// The only place that knows whether the ERP really answered. A reply, even a rejection (permanent 4xx), proves it is reachable, so the
    /// gate may leave probation. A duplicate that never reaches the ERP, or a failure before the call, proves nothing and must not.
    /// </summary>
    private async Task SyncAsync(OrderEvent order, string correlationId, CancellationToken ct)
    {
        try
        {
            await erp.SyncOrderAsync(order.OrderId, new ErpOrderRequest(order.CustomerId, order.Status, order.Amount, order.OccurredAt), correlationId, ct);
        }
        catch (PermanentIntegrationException)
        {
            gate.MarkHealthy();
            throw;
        }

        gate.MarkHealthy();
    }

    private static OrderEvent Parse(IntegrationMessage message)
    {
        try
        {
            var order = message.Body.ToObjectFromJson<OrderEvent>(Json);
            if (order is null
                || string.IsNullOrWhiteSpace(order.OrderId)
                || string.IsNullOrWhiteSpace(order.CustomerId)
                || string.IsNullOrWhiteSpace(order.Status)
                || order.Amount <= 0)
            {
                throw new PermanentIntegrationException($"{message.EventType} {message.MessageId} is missing an order id, customer id or status, or has a non-positive amount.");
            }

            return order;
        }
        catch (JsonException e)
        {
            throw new PermanentIntegrationException($"{message.EventType} {message.MessageId} has an unreadable body.", e);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Synced {EventType} for order {OrderId} to the ERP (correlation {CorrelationId}).")]
    private partial void LogSynced(string eventType, string orderId, string correlationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "No CRM adapter yet; skipping {EventType} (message {MessageId}).")]
    private partial void LogSkipped(string eventType, string messageId);

}
