extern alias ErpMockSvc;

using System.Net;
using System.Net.Http.Json;
using ErpMockSvc::ErpMock.Erp;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Hub.Services.IntegrationTests;

public sealed class ErpMockEndpointTests : IDisposable
{
    private readonly WebApplicationFactory<ErpMockSvc::Program> _factory = new();

    public void Dispose() => _factory.Dispose();

    private static object Order(string status = "Pending", decimal amount = 100) =>
        new { customerId = "CUS-1", status, amount };

    [Fact]
    public async Task FirstPutCreatesAndReplayIsIdempotent()
    {
        using var client = _factory.CreateClient();

        var first = await client.PutAsJsonAsync("/erp/orders/ORD-1", Order());
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var created = await first.Content.ReadFromJsonAsync<ErpOrderRecord>();

        var replay = await client.PutAsJsonAsync("/erp/orders/ORD-1", Order());
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var again = await replay.Content.ReadFromJsonAsync<ErpOrderRecord>();

        Assert.Equal(created!.ErpReference, again!.ErpReference);
        Assert.Equal(1, again.Revision);
    }

    [Fact]
    public async Task ChangedPayloadBumpsTheRevisionButKeepsTheReference()
    {
        using var client = _factory.CreateClient();
        var created = await (await client.PutAsJsonAsync("/erp/orders/ORD-2", Order())).Content.ReadFromJsonAsync<ErpOrderRecord>();

        var updated = await (await client.PutAsJsonAsync("/erp/orders/ORD-2", Order("Completed"))).Content.ReadFromJsonAsync<ErpOrderRecord>();

        Assert.Equal(created!.ErpReference, updated!.ErpReference);
        Assert.Equal(2, updated.Revision);
        Assert.Equal("Completed", updated.Status);
    }

    [Fact]
    public async Task GetReturnsTheOrderOrNotFound()
    {
        using var client = _factory.CreateClient();
        await client.PutAsJsonAsync("/erp/orders/ORD-3", Order());

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/erp/orders/ORD-3", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(new Uri("/erp/orders/ORD-NOPE", UriKind.Relative))).StatusCode);
    }

    [Fact]
    public async Task StaleWritesAreAcknowledgedButNotApplied()
    {
        using var client = _factory.CreateClient();
        await client.PutAsJsonAsync("/erp/orders/ORD-6", new { customerId = "CUS-1", status = "Completed", amount = 10, occurredAt = "2026-01-01T10:00:00Z" });

        var stale = await client.PutAsJsonAsync("/erp/orders/ORD-6", new { customerId = "CUS-1", status = "Pending", amount = 10, occurredAt = "2026-01-01T09:00:00Z" });

        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        var record = await stale.Content.ReadFromJsonAsync<ErpOrderRecord>();
        Assert.Equal("Completed", record!.Status);
        Assert.Equal(1, record.Revision);
    }

    [Fact]
    public void ConcurrentFirstWritesCreateExactlyOnce()
    {
        var store = new ErpStore();
        var request = new ErpOrderRequest("CUS-1", "Pending", 10m);
        var outcomes = new System.Collections.Concurrent.ConcurrentBag<UpsertOutcome>();

        Parallel.For(0, 64, _ => outcomes.Add(store.Upsert("ORD-RACE", request, DateTimeOffset.UtcNow).Outcome));

        Assert.Equal(1, outcomes.Count(o => o == UpsertOutcome.Created));
        Assert.Equal(1, store.Count);
        Assert.Equal(1, store.Get("ORD-RACE")!.Revision);
    }

    [Theory]
    [InlineData(null, "Pending", 10)]
    [InlineData("CUS-1", "Bogus", 10)]
    [InlineData("CUS-1", null, 10)]
    [InlineData("CUS-1", "Pending", 0)]
    public async Task InvalidOrdersAreRejected(string? customerId, string? status, decimal amount)
    {
        using var client = _factory.CreateClient();
        var response = await client.PutAsJsonAsync("/erp/orders/ORD-4", new { customerId, status, amount });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(503)]
    [InlineData(429)]
    public async Task FaultInjectionMakesWritesFailWithTheConfiguredStatus(int status)
    {
        using var client = _factory.CreateClient();
        var set = await client.PutAsJsonAsync("/erp/_faults", new { failureRate = 1, failureStatus = status });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);

        var response = await client.PutAsJsonAsync("/erp/orders/ORD-5", Order());
        Assert.Equal(status, (int)response.StatusCode);

        await client.PutAsJsonAsync("/erp/_faults", new { failureRate = 0 });
        Assert.Equal(HttpStatusCode.Created, (await client.PutAsJsonAsync("/erp/orders/ORD-5", Order())).StatusCode);
    }

    [Theory]
    [InlineData(2, 0, 503)]
    [InlineData(0.5, -1, 503)]
    [InlineData(0.5, 0, 200)]
    public async Task InvalidFaultSettingsAreRejected(double failureRate, int latencyMs, int failureStatus)
    {
        using var client = _factory.CreateClient();
        var response = await client.PutAsJsonAsync("/erp/_faults", new { failureRate, latencyMs, failureStatus });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
