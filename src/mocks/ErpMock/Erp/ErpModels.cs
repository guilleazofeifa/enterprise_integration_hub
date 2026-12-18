namespace ErpMock.Erp;

/// <param name="OccurredAt">When the change happened at the source. The ERP ignores writes older than what it holds,
/// so a redelivered or out-of-order event can never roll an order back. Null means "now".</param>
public sealed record ErpOrderRequest(string? CustomerId, string? Status, decimal Amount, DateTimeOffset? OccurredAt = null);

public sealed record ErpOrderRecord(
    string OrderId,
    string ErpReference,
    string CustomerId,
    string Status,
    decimal Amount,
    int Revision,
    DateTimeOffset ReceivedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset EventAt);

public enum UpsertOutcome
{
    Created,
    Updated,
    Unchanged,

    /// <summary>The request is older than the stored state and was ignored.</summary>
    Stale,
}

/// <summary>Fault injection for resilience work (circuit breaker, backoff: Sprint 8). Applies to order writes.</summary>
public sealed record FaultSettings(double FailureRate = 0, int LatencyMs = 0, int FailureStatus = 503);
