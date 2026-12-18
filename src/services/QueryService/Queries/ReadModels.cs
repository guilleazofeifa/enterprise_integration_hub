namespace QueryService.Queries;

// Read-side shapes. Deliberately independent of the command services' types (CQRS):
// they only mirror the stored JSON documents.
public sealed record OrderView(
    string Id,
    string CustomerId,
    string Status,
    decimal Amount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CustomerView(
    string Id,
    string Name,
    string Email,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record StatusCount(string Status, int Count);

public sealed record OperationalSummary(
    int Customers,
    int Orders,
    decimal OrdersAmount,
    IReadOnlyList<StatusCount> OrdersByStatus);
