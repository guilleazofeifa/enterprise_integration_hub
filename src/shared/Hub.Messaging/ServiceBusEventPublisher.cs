using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Hub.Common;

namespace Hub.Messaging;

public sealed class ServiceBusEventPublisher(ServiceBusClient client, ICorrelationAccessor correlation) : IEventPublisher, IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Dictionary<string, ServiceBusSender> _senders = [];
    private readonly Lock _gate = new();

    public async Task PublishAsync<T>(string destination, string eventType, T payload, CancellationToken ct)
    {
        var message = BuildMessage(eventType, payload, correlation.Current);
        await GetSender(destination).SendMessageAsync(message, ct);
    }

    public static ServiceBusMessage BuildMessage<T>(string eventType, T payload, string? correlationId)
    {
        var message = new ServiceBusMessage(BinaryData.FromObjectAsJson(payload, Json))
        {
            MessageId = Guid.NewGuid().ToString("N"),
            Subject = eventType,
            ContentType = "application/json",
            CorrelationId = correlationId ?? Common.CorrelationId.Resolve(null),
        };
        message.ApplicationProperties[MessageProperties.EventType] = eventType;
        message.ApplicationProperties[MessageProperties.CorrelationId] = message.CorrelationId;
        return message;
    }

    private ServiceBusSender GetSender(string destination)
    {
        lock (_gate)
        {
            if (!_senders.TryGetValue(destination, out var sender))
            {
                sender = client.CreateSender(destination);
                _senders[destination] = sender;
            }

            return sender;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var sender in _senders.Values)
        {
            await sender.DisposeAsync();
        }

        await client.DisposeAsync();
    }
}
