extern alias OrderSvc;
extern alias CustomerSvc;
extern alias QuerySvc;
extern alias ErpMockSvc;

using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Hub.Services.IntegrationTests;

/// <summary>
/// The web app calls these services straight from the browser, so each one must answer the preflight for the Angular
/// dev server (the test host runs in Development) and only for the methods it serves.
/// </summary>
public class CorsTests
{
    private const string Origin = "http://localhost:4200";

    [Fact]
    public Task OrderServiceAllowsWritesFromTheWebApp() =>
        AssertPreflightAsync<OrderSvc::Program>("/orders/ORD-1", "PUT", allowed: true);

    [Fact]
    public Task CustomerServiceAllowsEditsWithIfMatch() =>
        AssertPreflightAsync<CustomerSvc::Program>("/customers/CUS-1", "PUT", allowed: true);

    [Fact]
    public Task QueryServiceAllowsReads() =>
        AssertPreflightAsync<QuerySvc::Program>("/query/orders", "GET", allowed: true);

    [Fact]
    public Task QueryServiceDoesNotAllowWrites() =>
        AssertPreflightAsync<QuerySvc::Program>("/query/orders", "PUT", allowed: false);

    [Fact]
    public Task ErpMockAllowsSettingFaults() =>
        AssertPreflightAsync<ErpMockSvc::Program>("/erp/_faults", "PUT", allowed: true);

    private static async Task AssertPreflightAsync<TProgram>(string path, string method, bool allowed)
        where TProgram : class
    {
        await using var factory = new WebApplicationFactory<TProgram>();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.Add("Origin", Origin);
        request.Headers.Add("Access-Control-Request-Method", method);
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type,if-match");

        var response = await client.SendAsync(request);

        Assert.Equal(Origin, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        // The service answers the preflight but lists only the methods it serves; the browser refuses any other.
        var methods = string.Join(",", response.Headers.GetValues("Access-Control-Allow-Methods")).Split(',');
        Assert.Equal(allowed, methods.Contains(method));
    }
}
