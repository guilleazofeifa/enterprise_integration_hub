using System.Text.Json.Serialization;

namespace CustomerService.Customers;

public sealed record Customer(
    string Id,
    string Name,
    string Email,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>Cosmos concurrency token; sent back as the <c>If-Match</c> precondition on replace.</summary>
    [JsonPropertyName("_etag")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ETag { get; init; }
}

public sealed record CreateCustomerRequest(string? Name, string? Email);

public sealed record UpdateCustomerRequest(string? Name, string? Email);
