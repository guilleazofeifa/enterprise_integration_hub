using System.Net;
using System.Text.Json.Nodes;
using Hub.Messaging.Outbox;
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

    private static Customer WithETag(Customer customer, string etag) => customer with { ETag = etag };

    /// <summary>The Cosmos container, shared with the outbox relay (<see cref="CosmosOutboxSource"/>).</summary>
    public Task<Container> GetContainerAsync() => _container.Value;

    public async Task<Customer> CreateAsync(Customer customer, IReadOnlyList<OutboxEvent> events, CancellationToken ct)
    {
        var container = await _container.Value;
        await container.CreateItemAsync(OutboxDocuments.NewDocument(customer, events), new PartitionKey(customer.Id), cancellationToken: ct);
        return OutboxDocuments.WithCreatedETag(customer, WithETag);
    }

    public async Task<Customer?> GetAsync(string id, CancellationToken ct)
    {
        var container = await _container.Value;
        try
        {
            var response = await container.ReadItemAsync<JsonObject>(id, new PartitionKey(id), cancellationToken: ct);
            return OutboxDocuments.FromDocument<Customer>(response.Resource, WithETag);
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
        using var iterator = container.GetItemQueryIterator<JsonObject>(query);
        while (iterator.HasMoreResults)
        {
            results.AddRange((await iterator.ReadNextAsync(ct)).Select(d => OutboxDocuments.FromDocument<Customer>(d, WithETag)));
        }

        return results;
    }

    /// <summary><paramref name="customer"/>.ETag is the version the caller read (or sent as If-Match).</summary>
    public async Task<Customer?> ReplaceAsync(Customer customer, IReadOnlyList<OutboxEvent> events, CancellationToken ct)
    {
        var container = await _container.Value;
        return await OutboxDocuments.ReplaceAsync(
            container, customer.Id, new PartitionKey(customer.Id), customer, OutboxDocuments.NormalizeETag(customer.ETag), events, WithETag, ct);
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
