using Hub.Messaging;
using Microsoft.Extensions.Logging;

namespace IntegrationService.Messaging;

/// <summary>
/// Placeholder until the ERP/CRM/Inventory adapters arrive (Sprint 7): it proves the queue pattern end to end by
/// recognising the event and logging it with its correlation id.
/// </summary>
public sealed partial class LoggingIntegrationHandler(ILogger<LoggingIntegrationHandler> logger) : IIntegrationHandler
{
    private static readonly HashSet<string> Known =
    [
        EventTypes.OrderCreated, EventTypes.OrderUpdated, EventTypes.OrderCompleted, EventTypes.OrderFailed,
        EventTypes.CustomerCreated, EventTypes.CustomerUpdated,
    ];

    public Task HandleAsync(IntegrationMessage message, CancellationToken ct)
    {
        if (Known.Contains(message.EventType))
        {
            LogHandled(message.EventType, message.MessageId, message.CorrelationId);
        }
        else
        {
            LogUnknown(message.EventType, message.MessageId);
        }

        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Handled {EventType} (message {MessageId}, correlation {CorrelationId}).")]
    private partial void LogHandled(string eventType, string messageId, string correlationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ignoring unknown event type {EventType} (message {MessageId}).")]
    private partial void LogUnknown(string eventType, string messageId);
}
