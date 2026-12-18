using System.Net;
using Hub.Common.Persistence;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Options;

namespace CustomerService.Customers;

/// <summary>Customers container, partitioned by /id (PLAN.md section 10).</summary>
public sealed class CosmosCustomerRepository : ICustomerRepository
{
    public const string ContainerName = "Customers";

    private readonly CosmosClient _client;
    private readonly string _database;
    private readonly bool _createResources;
    private readonly Lazy<Task<Container>> _container;

    public CosmosCustomerRepository(CosmosClient client, IOptions<CosmosSettings> settings)
    {
        _client = client;
        _database = settings.Value.Database;
        _createResources = settings.Value.CreateResources;
        _container = new Lazy<Task<Container>>(EnsureContainerAsync);
    }

    public async Task<Customer> CreateAsync(Customer customer, CancellationToken ct)
    {
        var container = await _container.Value;
        var response = await container.CreateItemAsync(customer, new PartitionKey(customer.Id), cancellationToken: ct);
        return response.Resource;
    }

    public async Task<Customer?> GetAsync(string id, CancellationToken ct)
    {
        var container = await _container.Value;
        try
        {
            var response = await container.ReadItemAsync<Customer>(id, new PartitionKey(id), cancellationToken: ct);
            return response.Resource;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<Customer>> ListAsync(CancellationToken ct)
    {
        var container = await _container.Value;
        var query = new QueryDefinition("SELECT * FROM c ORDER BY c.createdAt DESC");

        var results = new List<Customer>();
        using var iterator = container.GetItemQueryIterator<Customer>(query);
        while (iterator.HasMoreResults)
        {
            results.AddRange(await iterator.ReadNextAsync(ct));
        }

        return results;
    }

    public async Task<Customer?> ReplaceAsync(Customer customer, CancellationToken ct)
    {
        var container = await _container.Value;
        try
        {
            var options = customer.ETag is null ? null : new ItemRequestOptions { IfMatchEtag = customer.ETag };
            var response = await container.ReplaceItemAsync(customer, customer.Id, new PartitionKey(customer.Id), options, ct);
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
        var container = await database.Database.CreateContainerIfNotExistsAsync(ContainerName, "/id");
        return container.Container;
    }
}
