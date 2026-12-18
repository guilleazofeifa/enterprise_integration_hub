using Microsoft.Extensions.Logging;

namespace Hub.Messaging;

/// <summary>Used when Service Bus is not configured (local development): events are logged and dropped.</summary>
public sealed partial class NoOpEventPublisher(ILogger<NoOpEventPublisher> logger) : IEventPublisher
{
    public Task PublishAsync<T>(string destination, string eventType, T payload, CancellationToken ct)
    {
        LogDropped(eventType, destination);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Service Bus is not configured; dropping {EventType} for {Destination}.")]
    private partial void LogDropped(string eventType, string destination);
}
