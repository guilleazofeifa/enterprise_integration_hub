extern alias OrderSvc;
extern alias CustomerSvc;
extern alias QuerySvc;
extern alias IntegrationSvc;
extern alias ErpMockSvc;

using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Hub.Services.IntegrationTests;

public class HealthEndpointTests
{
    [Fact]
    public Task OrderServiceHealthReturnsOk() => AssertHealthyAsync<OrderSvc::Program>();

    [Fact]
    public Task CustomerServiceHealthReturnsOk() => AssertHealthyAsync<CustomerSvc::Program>();

    [Fact]
    public Task QueryServiceHealthReturnsOk() => AssertHealthyAsync<QuerySvc::Program>();

    [Fact]
    public Task IntegrationServiceHealthReturnsOk() => AssertHealthyAsync<IntegrationSvc::Program>();

    [Fact]
    public Task ErpMockHealthReturnsOk() => AssertHealthyAsync<ErpMockSvc::Program>();

    private static async Task AssertHealthyAsync<T>() where T : class
    {
        await using var factory = new WebApplicationFactory<T>();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri("/health", UriKind.Relative));
        response.EnsureSuccessStatusCode();
    }
}
