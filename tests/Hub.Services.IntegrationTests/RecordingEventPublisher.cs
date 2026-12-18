using System.Collections.Concurrent;
using System.Text.Json;
using Hub.Messaging;
using Hub.Messaging.Outbox;

namespace Hub.Services.IntegrationTests;

/// <summary>
/// Stands in for "outbox + relay + broker": the in-memory repositories hand it the events recorded with each write, as the
/// relay would publish them. Fails on demand to prove requests never depend on the broker.
/// </summary>
public sealed class RecordingEventPublisher : IEventPublisher
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentQueue<Published> _published = new();

    public bool Fail { get; set; }

    /// <summary>Makes <see cref="PublishStoredAsync"/> (the outbox/queue path) fail; <see cref="Fail"/> only affects direct publishing.</summary>
    public bool FailStored { get; set; }

    public IReadOnlyList<Published> Events => [.. _published];

    public Task PublishAsync<T>(string destination, string eventType, T payload, CancellationToken ct)
    {
        if (Fail)
        {
            throw new InvalidOperationException("broker down");
        }

        _published.Enqueue(new Published(destination, eventType, payload!));
        return Task.CompletedTask;
    }

    public Task PublishStoredAsync(OutboxEvent outboxEvent, CancellationToken ct)
    {
        if (FailStored)
        {
            throw new InvalidOperationException("broker down");
        }

        _published.Enqueue(new Published(outboxEvent.Destination, outboxEvent.EventType, outboxEvent.Payload, outboxEvent.Id, outboxEvent.CorrelationId));
        return Task.CompletedTask;
    }

    /// <summary>Payloads are recorded as typed objects (direct publish) or JSON (stored events): read either as <typeparamref name="T"/>.</summary>
    public static T As<T>(object payload) =>
        payload is T typed ? typed : ((JsonElement)payload).Deserialize<T>(Web)!;

    public sealed record Published(string Destination, string EventType, object Payload, string MessageId = "", string CorrelationId = "");
}
