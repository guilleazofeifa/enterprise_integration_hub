using System.Security.Claims;
using System.Net;
using Hub.Common.Security;
using Microsoft.Azure.Cosmos;

namespace OrderService.Orders;

public static class OrderEndpoints
{
    public static IEndpointRouteBuilder MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var orders = app.MapGroup("/orders");

        orders.MapPost("/", CreateAsync).RequireAuthorization(Scopes.OrdersWrite);
        orders.MapGet("/", ListAsync).RequireAuthorization(Scopes.OrdersRead);
        orders.MapGet("/{id}", GetAsync).RequireAuthorization(Scopes.OrdersRead);
        orders.MapPut("/{id}", UpdateAsync).RequireAuthorization(Scopes.OrdersWrite);

        return app;
    }

    private static async Task<IResult> CreateAsync(CreateOrderRequest request, IOrderRepository repository, CancellationToken ct)
    {
        var errors = Validate(request.CustomerId, request.Amount);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var now = DateTimeOffset.UtcNow;
        var order = new Order(
            $"ORD-{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            request.CustomerId!,
            OrderStatus.Pending,
            request.Amount,
            now,
            now);

        Order created;
        try
        {
            created = await repository.CreateAsync(order, ct);
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            return Results.Conflict(new { error = "An order with this id already exists; retry." });
        }

        return Results.Created($"/orders/{created.Id}?customerId={created.CustomerId}", created);
    }

    private static async Task<IResult> GetAsync(string id, string? customerId, IOrderRepository repository, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(customerId))
        {
            return CustomerIdRequired();
        }

        var order = await repository.GetAsync(customerId, id, ct);
        return order is null ? Results.NotFound() : Results.Ok(order);
    }

    private static async Task<IResult> ListAsync(string? customerId, IOrderRepository repository, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(customerId))
        {
            return CustomerIdRequired();
        }

        return Results.Ok(await repository.ListByCustomerAsync(customerId, ct));
    }

    private static async Task<IResult> UpdateAsync(string id, UpdateOrderRequest request, IOrderRepository repository, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.CustomerId))
        {
            return CustomerIdRequired();
        }

        if (request.Amount is <= 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["amount"] = ["Amount must be greater than zero."] });
        }

        var existing = await repository.GetAsync(request.CustomerId, id, ct);
        if (existing is null)
        {
            return Results.NotFound();
        }

        if (existing.IsTerminal)
        {
            return Results.Conflict(new { error = $"Order is {existing.Status} and can no longer change." });
        }

        var updated = existing with
        {
            Status = request.Status ?? existing.Status,
            Amount = request.Amount ?? existing.Amount,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        var stored = await repository.ReplaceAsync(updated, ct);
        return stored is null ? Results.NotFound() : Results.Ok(stored);
    }

    private static Dictionary<string, string[]> Validate(string? customerId, decimal amount)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(customerId))
        {
            errors["customerId"] = ["CustomerId is required."];
        }

        if (amount <= 0)
        {
            errors["amount"] = ["Amount must be greater than zero."];
        }

        return errors;
    }

    private static IResult CustomerIdRequired() =>
        Results.ValidationProblem(new Dictionary<string, string[]> { ["customerId"] = ["CustomerId is required."] });
}
