namespace Hub.Messaging.Contracts;

public sealed record OrderEvent(
    string OrderId,
    string CustomerId,
    string Status,
    decimal Amount,
    DateTimeOffset OccurredAt);

public sealed record CustomerEvent(
    string CustomerId,
    string Name,
    string Email,
    DateTimeOffset OccurredAt);
