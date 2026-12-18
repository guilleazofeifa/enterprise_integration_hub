using System.Net;
using System.Text.Json.Nodes;
using Hub.Messaging.Outbox;
using Hub.Common.Persistence;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Options;

namespace OrderService.Orders;

/// <summary>Orders container, partitioned by /customerId (PLAN.md section 10).</summary>
public sealed class CosmosOrderRepository : IOrderRepository
{
    public const string ContainerName = "Orders";

    private readonly CosmosClient _client;
    private readonly string _database;
    private readonly bool _createResources;
    private readonly Lazy<Task<Container>> _container;

    public CosmosOrderRepository(CosmosClient client, IOptions<CosmosSettings> settings)
    {
        _client = client;
        _database = settings.Value.Database;
        _createResources = settings.Value.CreateResources;
        _container = new Lazy<Task<Container>>(EnsureContainerAsync);
    }

    private static Order WithETag(Order order, string etag) => order with { ETag = etag };

    /// <summary>The Cosmos container, shared with the outbox relay (<see cref="CosmosOutboxSource"/>).</summary>
    public Task<Container> GetContainerAsync() => _container.Value;

    public async Task<Order> CreateAsync(Order order, IReadOnlyList<OutboxEvent> events, CancellationToken ct)
    {
        var container = await _container.Value;
        await container.CreateItemAsync(OutboxDocuments.NewDocument(order, events), new PartitionKey(order.CustomerId), cancellationToken: ct);
        return OutboxDocuments.WithCreatedETag(order, WithETag);
    }

    public async Task<Order?> GetAsync(string customerId, string id, CancellationToken ct)
    {
        var container = await _container.Value;
        try
        {
            var response = await container.ReadItemAsync<JsonObject>(id, new PartitionKey(customerId), cancellationToken: ct);
            return OutboxDocuments.FromDocument<Order>(response.Resource, WithETag);
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<Order>> ListByCustomerAsync(string customerId, CancellationToken ct)
    {
        var container = await _container.Value;
        var query = new QueryDefinition("SELECT * FROM c WHERE c.customerId = @customerId ORDER BY c.createdAt DESC")
            .WithParameter("@customerId", customerId);
        var options = new QueryRequestOptions { PartitionKey = new PartitionKey(customerId) };

        var results = new List<Order>();
        using var iterator = container.GetItemQueryIterator<JsonObject>(query, requestOptions: options);
        while (iterator.HasMoreResults)
        {
            results.AddRange((await iterator.ReadNextAsync(ct)).Select(d => OutboxDocuments.FromDocument<Order>(d, WithETag)));
        }

        return results;
    }

    /// <summary><paramref name="order"/>.ETag is the version the caller read; a concurrent update raises <see cref="VersionConflictException"/>.</summary>
    public async Task<Order?> ReplaceAsync(Order order, IReadOnlyList<OutboxEvent> events, CancellationToken ct)
    {
        var container = await _container.Value;
        return await OutboxDocuments.ReplaceAsync(
            container, order.Id, new PartitionKey(order.CustomerId), order, order.ETag, events, WithETag, ct);
    }

    private async Task<Container> EnsureContainerAsync()
    {
        if (!_createResources)
        {
            // Provisioned by Bicep (infra/aks); data-plane RBAC cannot create databases.
            return _client.GetContainer(_database, ContainerName);
        }

        var database = await _client.CreateDatabaseIfNotExistsAsync(_database);
        var container = await database.Database.CreateContainerIfNotExistsAsync(ContainerName, "/customerId");
        return container.Container;
    }
}
