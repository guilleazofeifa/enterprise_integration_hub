namespace QueryService.Queries;

public interface IQueryRepository
{
    /// <param name="status">Optional status filter (case-insensitive).</param>
    /// <param name="customerId">Optional customer filter.</param>
    Task<IReadOnlyList<OrderView>> SearchOrdersAsync(string? status, string? customerId, int limit, CancellationToken ct);

    Task<IReadOnlyList<CustomerView>> ListCustomersAsync(int limit, CancellationToken ct);

    Task<OperationalSummary> GetSummaryAsync(CancellationToken ct);
}
