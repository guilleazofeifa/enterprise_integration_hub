using System.Text.Json.Serialization;

namespace OrderService.Orders;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OrderStatus
{
    Pending,
    Completed,
    Failed,
}

public sealed record Order(
    string Id,
    string CustomerId,
    OrderStatus Status,
    decimal Amount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    [JsonIgnore]
    public bool IsTerminal => Status is OrderStatus.Completed or OrderStatus.Failed;
}

public sealed record CreateOrderRequest(string? CustomerId, decimal Amount);

public sealed record UpdateOrderRequest(string? CustomerId, OrderStatus? Status, decimal? Amount);
