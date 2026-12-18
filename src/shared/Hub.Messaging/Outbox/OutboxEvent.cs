using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hub.Messaging.Outbox;

/// <summary>
/// An event waiting in an entity's document until the relay publishes it. <see cref="Id"/> becomes the Service Bus
/// <c>MessageId</c>, so republishing after a crash is a duplicate that the broker's duplicate detection drops and
/// that consumers recognise (idempotency).
/// </summary>
public sealed record OutboxEvent(
    string Id,
    string Destination,
    string EventType,
    string CorrelationId,
    DateTimeOffset CreatedAt,
    JsonElement Payload)
{
    public const string PropertyName = "pendingEvents";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static OutboxEvent Create<T>(string destination, string eventType, string? correlationId, T payload, DateTimeOffset now) =>
        new(Guid.NewGuid().ToString("N"), destination, eventType,
            string.IsNullOrWhiteSpace(correlationId) ? Hub.Common.CorrelationId.Resolve(null) : correlationId,
            now, JsonSerializer.SerializeToElement(payload, Json));

    public JsonNode ToNode() => JsonSerializer.SerializeToNode(this, Json)!;

    /// <summary>Returns <paramref name="document"/> with <paramref name="events"/> appended to its pending list.</summary>
    public static JsonObject AppendTo(JsonObject document, IEnumerable<OutboxEvent> events)
    {
        var pending = document[PropertyName] as JsonArray ?? [];
        foreach (var e in events)
        {
            pending.Add(e.ToNode());
        }

        document[PropertyName] = pending;
        return document;
    }
}
