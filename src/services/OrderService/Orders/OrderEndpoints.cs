using System.Security.Claims;
using System.Net;
using Hub.Common.Security;
using Hub.Common;
using Hub.Messaging;
using Hub.Messaging.Outbox;
using Hub.Messaging.Contracts;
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

    private static async Task<IResult> CreateAsync(
        CreateOrderRequest request, IOrderRepository repository, ICorrelationAccessor correlation, CancellationToken ct)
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
            // The event is stored in the same document write as the order: both commit or neither does.
            created = await repository.CreateAsync(order, [OutboxEvent.Create(Topics.Orders, EventTypes.OrderCreated, correlation.Current, ToEvent(order), now)], ct);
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

    private static async Task<IResult> UpdateAsync(
        string id, UpdateOrderRequest request, IOrderRepository repository, ICorrelationAccessor correlation, CancellationToken ct)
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
            // Repeating the status the order already has is a no-op, not an error: webhooks and retries deliver the same update
            // more than once. Nothing is written and no event is emitted.
            if (request.Status == existing.Status && request.Amount is null)
            {
                return Results.Ok(existing);
            }

            return Results.Conflict(new { error = $"Order is {existing.Status} and can no longer change." });
        }

        var updated = existing with
        {
            Status = request.Status ?? existing.Status,
            Amount = request.Amount ?? existing.Amount,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        Order? stored;
        try
        {
            stored = await repository.ReplaceAsync(
                updated,
                [OutboxEvent.Create(Topics.Orders, UpdateEventType(existing, updated), correlation.Current, ToEvent(updated), updated.UpdatedAt)],
                ct);
        }
        catch (VersionConflictException)
        {
            return Results.Conflict(new { error = "The order was modified concurrently; reload and retry." });
        }

        return stored is null ? Results.NotFound() : Results.Ok(stored);
    }

    private static OrderEvent ToEvent(Order order) =>
        new(order.Id, order.CustomerId, order.Status.ToString(), order.Amount, order.UpdatedAt);

    /// <summary>A transition into a terminal status is its own event; anything else is a plain update.</summary>
    private static string UpdateEventType(Order before, Order after) =>
        before.Status == after.Status
            ? EventTypes.OrderUpdated
            : after.Status switch
            {
                OrderStatus.Completed => EventTypes.OrderCompleted,
                OrderStatus.Failed => EventTypes.OrderFailed,
                _ => EventTypes.OrderUpdated,
            };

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
