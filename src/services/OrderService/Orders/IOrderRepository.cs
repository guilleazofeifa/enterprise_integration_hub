using Hub.Messaging.Outbox;

namespace OrderService.Orders;

public interface IOrderRepository
{
    /// <param name="events">Recorded in the same document write (Transactional Outbox) and published later by the relay.</param>
    Task<Order> CreateAsync(Order order, IReadOnlyList<OutboxEvent> events, CancellationToken ct);

    Task<Order?> GetAsync(string customerId, string id, CancellationToken ct);

    Task<IReadOnlyList<Order>> ListByCustomerAsync(string customerId, CancellationToken ct);

    /// <returns>The stored order, or null when it does not exist.</returns>
    Task<Order?> ReplaceAsync(Order order, IReadOnlyList<OutboxEvent> events, CancellationToken ct);
}
