using Hub.Common.Security;

namespace QueryService.Queries;

/// <summary>CQRS read side: every endpoint is a GET and contains no business logic.</summary>
public static class QueryEndpoints
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 200;

    public static IEndpointRouteBuilder MapQueryEndpoints(this IEndpointRouteBuilder app)
    {
        var query = app.MapGroup("/query");

        query.MapGet("/orders", SearchOrdersAsync).RequireAuthorization(Scopes.OrdersRead);
        query.MapGet("/customers", ListCustomersAsync).RequireAuthorization(Scopes.CustomersRead);
        // The summary mixes both domains, so it needs both read scopes.
        query.MapGet("/summary", SummaryAsync).RequireAuthorization(Scopes.OrdersRead, Scopes.CustomersRead);

        return app;
    }

    private static async Task<IResult> SearchOrdersAsync(string? status, string? customerId, int? limit, IQueryRepository repository, CancellationToken ct)
    {
        if (status is not null && !Enum.GetNames<KnownStatus>().Contains(status.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["status"] = [$"Status must be one of: {string.Join(", ", Enum.GetNames<KnownStatus>())}."],
            });
        }

        return Results.Ok(await repository.SearchOrdersAsync(status, customerId, ClampLimit(limit), ct));
    }

    private static async Task<IResult> ListCustomersAsync(int? limit, IQueryRepository repository, CancellationToken ct) =>
        Results.Ok(await repository.ListCustomersAsync(ClampLimit(limit), ct));

    private static async Task<IResult> SummaryAsync(IQueryRepository repository, CancellationToken ct) =>
        Results.Ok(await repository.GetSummaryAsync(ct));

    private static int ClampLimit(int? limit) => Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

    private enum KnownStatus
    {
        Pending,
        Completed,
        Failed,
    }
}
