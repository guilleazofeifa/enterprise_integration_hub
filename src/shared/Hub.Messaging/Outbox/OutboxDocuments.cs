using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Azure.Cosmos;

namespace Hub.Messaging.Outbox;

/// <summary>The caller's version (If-Match, or the one it read) no longer matches the stored entity.</summary>
public sealed class VersionConflictException() : Exception("The entity was modified concurrently.");

/// <summary>
/// Entity documents that carry a <c>pendingEvents</c> outbox. Clients get an ETag derived from a <c>version</c> field that only
/// entity writes change. Cosmos' own <c>_etag</c> also changes when the relay clears published events, which would make a
/// client's If-Match fail although nobody else edited the entity.
/// </summary>
public static class OutboxDocuments
{
    public const string VersionProperty = "version";
    private const int MaxAttempts = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string ToETag(long version) => $"v{version}";

    /// <summary>Accepts the value with or without quotes, as HTTP clients send it.</summary>
    public static string? NormalizeETag(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().Trim('"');

    public static JsonObject NewDocument<T>(T entity, IEnumerable<OutboxEvent> events)
    {
        var document = Serialize(entity, 1);
        return OutboxEvent.AppendTo(document, events);
    }

    public static T FromDocument<T>(JsonObject document, Func<T, string, T> withETag) =>
        withETag(document.Deserialize<T>(Json)!, ToETag(VersionOf(document)));

    public static T WithCreatedETag<T>(T entity, Func<T, string, T> withETag) => withETag(entity, ToETag(1));

    /// <summary>
    /// Replaces the entity, keeping events the relay has not published and appending <paramref name="events"/>. Returns null when
    /// the entity does not exist. Throws <see cref="VersionConflictException"/> when <paramref name="expectedETag"/> is stale.
    /// </summary>
    public static async Task<T?> ReplaceAsync<T>(
        Container container, string id, PartitionKey partition, T entity, string? expectedETag,
        IReadOnlyList<OutboxEvent> events, Func<T, string, T> withETag, CancellationToken ct)
        where T : class
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            JsonObject current;
            string etag;
            try
            {
                var read = await container.ReadItemAsync<JsonObject>(id, partition, cancellationToken: ct);
                current = read.Resource;
                etag = read.ETag;
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            var version = VersionOf(current);
            if (expectedETag is not null && expectedETag != ToETag(version))
            {
                throw new VersionConflictException();
            }

            var document = Serialize(entity, version + 1);
            if (current[OutboxEvent.PropertyName] is JsonArray pending)
            {
                document[OutboxEvent.PropertyName] = JsonNode.Parse(pending.ToJsonString());
            }

            OutboxEvent.AppendTo(document, events);
            try
            {
                await container.ReplaceItemAsync(document, id, partition, new ItemRequestOptions { IfMatchEtag = etag }, ct);
                return withETag(entity, ToETag(version + 1));
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                // Something changed the document since we read it: the relay clearing events (harmless, re-read and retry)
                // or another writer (the version check on the next pass reports it).
            }
        }

        throw new VersionConflictException();
    }

    private static JsonObject Serialize<T>(T entity, long version)
    {
        var document = (JsonObject)JsonSerializer.SerializeToNode(entity, Json)!;
        document.Remove("_etag"); // Cosmos' system field; the API's ETag is the entity version.
        document[VersionProperty] = version;
        return document;
    }

    private static long VersionOf(JsonObject document) =>
        document[VersionProperty] is JsonValue v && (v.TryGetValue<long>(out var n) || (v.TryGetValue<int>(out var i) && (n = i) >= 0)) ? n : 0;
}
