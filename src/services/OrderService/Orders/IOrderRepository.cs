namespace OrderService.Orders;

public interface IOrderRepository
{
    Task<Order> CreateAsync(Order order, CancellationToken ct);

    Task<Order?> GetAsync(string customerId, string id, CancellationToken ct);

    Task<IReadOnlyList<Order>> ListByCustomerAsync(string customerId, CancellationToken ct);

    /// <returns>The stored order, or null when it does not exist.</returns>
    Task<Order?> ReplaceAsync(Order order, CancellationToken ct);
}
