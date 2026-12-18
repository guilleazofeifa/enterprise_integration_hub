namespace ErpMock.Erp;

public static class ErpEndpoints
{
    private static readonly HashSet<string> Statuses = new(StringComparer.Ordinal) { "Pending", "Completed", "Failed" };

    public static IEndpointRouteBuilder MapErpEndpoints(this IEndpointRouteBuilder app)
    {
        var erp = app.MapGroup("/erp");

        erp.MapPut("/orders/{orderId}", UpsertAsync);
        erp.MapGet("/orders/{orderId}", (string orderId, ErpStore store) =>
            store.Get(orderId) is { } order ? Results.Ok(order) : Results.NotFound());

        // Test hooks (a mock only: there is no auth here, so it must never be exposed outside the cluster).
        erp.MapGet("/_faults", (FaultState faults) => Results.Ok(faults.Current));
        erp.MapPut("/_faults", (FaultSettings settings, FaultState faults) =>
        {
            if (settings.FailureRate is < 0 or > 1 || settings.LatencyMs is < 0 or > 60_000 || settings.FailureStatus is < 400 or > 599)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["faults"] = ["failureRate must be 0..1, latencyMs 0..60000, failureStatus 400..599."],
                });
            }

            faults.Current = settings;
            return Results.Ok(settings);
        });

        return app;
    }

    private static async Task<IResult> UpsertAsync(
        string orderId, ErpOrderRequest request, ErpStore store, FaultState faults, TimeProvider time, CancellationToken ct)
    {
        var fault = faults.Current;
        if (fault.LatencyMs > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(fault.LatencyMs), time, ct);
        }

        if (fault.FailureRate > 0 && Random.Shared.NextDouble() < fault.FailureRate)
        {
            return Results.StatusCode(fault.FailureStatus);
        }

        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request.CustomerId))
        {
            errors["customerId"] = ["CustomerId is required."];
        }

        if (request.Status is null || !Statuses.Contains(request.Status))
        {
            errors["status"] = [$"Status must be one of: {string.Join(", ", Statuses)}."];
        }

        if (request.Amount <= 0)
        {
            errors["amount"] = ["Amount must be greater than zero."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var (record, outcome) = store.Upsert(orderId, request, time.GetUtcNow());
        // Stale writes are acknowledged (200) but not applied: the sender must not retry an outdated event forever.
        return outcome == UpsertOutcome.Created ? Results.Created($"/erp/orders/{orderId}", record) : Results.Ok(record);
    }
}
