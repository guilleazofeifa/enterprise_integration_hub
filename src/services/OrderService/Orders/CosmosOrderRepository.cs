using System.Net;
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

    public async Task<Order> CreateAsync(Order order, CancellationToken ct)
    {
        var container = await _container.Value;
        var response = await container.CreateItemAsync(order, new PartitionKey(order.CustomerId), cancellationToken: ct);
        return response.Resource;
    }

    public async Task<Order?> GetAsync(string customerId, string id, CancellationToken ct)
    {
        var container = await _container.Value;
        try
        {
            var response = await container.ReadItemAsync<Order>(id, new PartitionKey(customerId), cancellationToken: ct);
            return response.Resource;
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
        using var iterator = container.GetItemQueryIterator<Order>(query, requestOptions: options);
        while (iterator.HasMoreResults)
        {
            results.AddRange(await iterator.ReadNextAsync(ct));
        }

        return results;
    }

    public async Task<Order?> ReplaceAsync(Order order, CancellationToken ct)
    {
        var container = await _container.Value;
        try
        {
            var response = await container.ReplaceItemAsync(order, order.Id, new PartitionKey(order.CustomerId), cancellationToken: ct);
            return response.Resource;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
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
