using System.Net;
using Hub.Common.Persistence;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Options;

namespace QueryService.Queries;

/// <summary>
/// Read-only access to the Orders and Customers containers. Until the projection function
/// (Sprint 6+) maintains a dedicated read model, queries run against the command-side containers.
/// Never creates containers or writes: a missing container simply reads as empty.
/// </summary>
public sealed class CosmosQueryRepository : IQueryRepository
{
    private readonly Database _database;

    public CosmosQueryRepository(CosmosClient client, IOptions<CosmosSettings> settings)
    {
        _database = client.GetDatabase(settings.Value.Database);
    }

    public async Task<IReadOnlyList<OrderView>> SearchOrdersAsync(string? status, string? customerId, int limit, CancellationToken ct)
    {
        var sql = "SELECT * FROM c WHERE 1 = 1";
        if (!string.IsNullOrWhiteSpace(status))
        {
            sql += " AND LOWER(c.status) = @status";
        }

        if (!string.IsNullOrWhiteSpace(customerId))
        {
            sql += " AND c.customerId = @customerId";
        }

        sql += " ORDER BY c.createdAt DESC OFFSET 0 LIMIT @limit";

        var query = new QueryDefinition(sql).WithParameter("@limit", limit);
        if (!string.IsNullOrWhiteSpace(status))
        {
            query.WithParameter("@status", status.Trim().ToLowerInvariant());
        }

        if (!string.IsNullOrWhiteSpace(customerId))
        {
            query.WithParameter("@customerId", customerId);
        }

        return await RunAsync<OrderView>("Orders", query, ct);
    }

    public async Task<IReadOnlyList<CustomerView>> ListCustomersAsync(int limit, CancellationToken ct)
    {
        var query = new QueryDefinition("SELECT * FROM c ORDER BY c.createdAt DESC OFFSET 0 LIMIT @limit")
            .WithParameter("@limit", limit);
        return await RunAsync<CustomerView>("Customers", query, ct);
    }

    public async Task<OperationalSummary> GetSummaryAsync(CancellationToken ct)
    {
        var byStatus = await RunAsync<StatusAggregate>(
            "Orders",
            new QueryDefinition("SELECT c.status AS status, COUNT(1) AS count, SUM(c.amount) AS amount FROM c GROUP BY c.status"),
            ct);

        var customers = await RunAsync<int>("Customers", new QueryDefinition("SELECT VALUE COUNT(1) FROM c"), ct);

        return new OperationalSummary(
            customers.Sum(),
            byStatus.Sum(s => s.Count),
            byStatus.Sum(s => s.Amount ?? 0m),
            byStatus.Select(s => new StatusCount(s.Status, s.Count)).OrderBy(s => s.Status, StringComparer.Ordinal).ToList());
    }

    private async Task<IReadOnlyList<T>> RunAsync<T>(string containerName, QueryDefinition query, CancellationToken ct)
    {
        var results = new List<T>();
        try
        {
            using var iterator = _database.GetContainer(containerName).GetItemQueryIterator<T>(query);
            while (iterator.HasMoreResults)
            {
                results.AddRange(await iterator.ReadNextAsync(ct));
            }
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Container (or database) not created yet: nothing has been written.
        }

        return results;
    }

    private sealed record StatusAggregate(string Status, int Count, decimal? Amount);
}
