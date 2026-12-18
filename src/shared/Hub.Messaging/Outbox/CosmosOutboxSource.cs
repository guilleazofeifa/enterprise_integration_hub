using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Azure.Cosmos;

namespace Hub.Messaging.Outbox;

/// <summary>
/// Reads and clears the <c>pendingEvents</c> list that services store inside their entity documents. Works for any
/// container: it only needs the partition key path (e.g. <c>customerId</c> for Orders, <c>id</c> for Customers).
/// </summary>
public sealed class CosmosOutboxSource(Func<Task<Container>> containerFactory, string partitionKeyProperty) : IOutboxSource
{

    public async Task<IReadOnlyList<PendingOutbox>> GetPendingAsync(int limit, CancellationToken ct)
    {
        var query = new QueryDefinition(
            $"SELECT TOP @limit c.id, c.{partitionKeyProperty} AS pk, c.{OutboxEvent.PropertyName} AS events, c._etag AS etag " +
            $"FROM c WHERE IS_DEFINED(c.{OutboxEvent.PropertyName}) AND ARRAY_LENGTH(c.{OutboxEvent.PropertyName}) > 0")
            .WithParameter("@limit", limit);

        var container = await containerFactory();
        var result = new List<PendingOutbox>();
        try
        {
            using var iterator = container.GetItemQueryIterator<Row>(query);
            while (iterator.HasMoreResults)
            {
                foreach (var row in await iterator.ReadNextAsync(ct))
                {
                    result.Add(new PendingOutbox(row.Id, row.Pk, row.Etag,
                        row.Events.OrderBy(e => e.CreatedAt).ToList()));
                }
            }
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Container not created yet: nothing written, nothing pending.
        }

        return result;
    }

    public async Task<bool> CompleteAsync(PendingOutbox pending, IReadOnlyCollection<string> publishedIds, CancellationToken ct)
    {
        try
        {
            var container = await containerFactory();
            // Compare-and-swap on the etag: if the entity was updated (new events appended) since we read it, we leave it alone.
            var options = new PatchItemRequestOptions { IfMatchEtag = pending.ETag };
            var remaining = pending.Events.Where(e => !publishedIds.Contains(e.Id)).ToList();
            await container.PatchItemAsync<JsonObject>(
                pending.DocumentId,
                new PartitionKey(pending.PartitionKey),
                [PatchOperation.Set($"/{OutboxEvent.PropertyName}", remaining)],
                options,
                ct);
            return true;
        }
        catch (CosmosException e) when (e.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private sealed record Row(string Id, string Pk, string Etag, List<OutboxEvent> Events);
}
