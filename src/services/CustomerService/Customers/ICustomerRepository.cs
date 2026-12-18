using Hub.Messaging.Outbox;

namespace CustomerService.Customers;

public interface ICustomerRepository
{
    /// <param name="events">Recorded in the same document write (Transactional Outbox) and published later by the relay.</param>
    Task<Customer> CreateAsync(Customer customer, IReadOnlyList<OutboxEvent> events, CancellationToken ct);

    Task<Customer?> GetAsync(string id, CancellationToken ct);

    Task<IReadOnlyList<Customer>> ListAsync(CancellationToken ct);

    /// <returns>The stored customer, or null when it does not exist.</returns>
    Task<Customer?> ReplaceAsync(Customer customer, IReadOnlyList<OutboxEvent> events, CancellationToken ct);
}
