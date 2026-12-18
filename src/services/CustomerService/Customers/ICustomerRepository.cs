namespace CustomerService.Customers;

public interface ICustomerRepository
{
    Task<Customer> CreateAsync(Customer customer, CancellationToken ct);

    Task<Customer?> GetAsync(string id, CancellationToken ct);

    Task<IReadOnlyList<Customer>> ListAsync(CancellationToken ct);

    /// <returns>The stored customer, or null when it does not exist.</returns>
    Task<Customer?> ReplaceAsync(Customer customer, CancellationToken ct);
}
