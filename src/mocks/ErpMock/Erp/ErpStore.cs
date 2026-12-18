namespace ErpMock.Erp;

/// <summary>
/// In-memory stand-in for the ERP's order table. Upserts are atomic and idempotent: replaying a request changes
/// nothing, and a request older than the stored state (by <c>OccurredAt</c>) is ignored.
/// </summary>
public sealed class ErpStore
{
    private readonly Dictionary<string, ErpOrderRecord> _orders = [];
    private readonly Lock _gate = new();

    public ErpOrderRecord? Get(string orderId)
    {
        lock (_gate)
        {
            return _orders.GetValueOrDefault(orderId);
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _orders.Count;
            }
        }
    }

    public (ErpOrderRecord Record, UpsertOutcome Outcome) Upsert(string orderId, ErpOrderRequest request, DateTimeOffset now)
    {
        var eventAt = request.OccurredAt ?? now;

        lock (_gate)
        {
            if (!_orders.TryGetValue(orderId, out var existing))
            {
                var created = new ErpOrderRecord(orderId, $"ERP-{Guid.NewGuid():N}"[..16].ToUpperInvariant(),
                    request.CustomerId!, request.Status!, request.Amount, 1, now, now, eventAt);
                _orders[orderId] = created;
                return (created, UpsertOutcome.Created);
            }

            if (eventAt < existing.EventAt)
            {
                return (existing, UpsertOutcome.Stale);
            }

            if (existing.CustomerId == request.CustomerId && existing.Status == request.Status && existing.Amount == request.Amount)
            {
                return (existing, UpsertOutcome.Unchanged);
            }

            var updated = existing with
            {
                CustomerId = request.CustomerId!,
                Status = request.Status!,
                Amount = request.Amount,
                Revision = existing.Revision + 1,
                UpdatedAt = now,
                EventAt = eventAt,
            };
            _orders[orderId] = updated;
            return (updated, UpsertOutcome.Updated);
        }
    }
}

public sealed class FaultState
{
    private FaultSettings _current = new();

    public FaultSettings Current
    {
        get => Volatile.Read(ref _current);
        set => Volatile.Write(ref _current, value);
    }
}
