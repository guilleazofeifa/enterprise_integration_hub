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

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task EveryServiceExposesKubernetesProbes(string path)
    {
        await AssertHealthyAsync<OrderSvc::Program>(path);
        await AssertHealthyAsync<CustomerSvc::Program>(path);
        await AssertHealthyAsync<QuerySvc::Program>(path);
        await AssertHealthyAsync<IntegrationSvc::Program>(path);
        await AssertHealthyAsync<ErpMockSvc::Program>(path);
    }

    private static async Task AssertHealthyAsync<T>(string path = "/health") where T : class
    {
        await using var factory = new WebApplicationFactory<T>();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative));
        response.EnsureSuccessStatusCode();
    }
}

public class CorrelationEchoTests
{
    [Fact]
    public async Task QueryServiceEchoesTheCallersCorrelationIdLikeTheOtherServices()
    {
        using var factory = new WebApplicationFactory<QuerySvc::Program>();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("X-Correlation-Id", "corr-abc-123");

        using var response = await client.SendAsync(request);

        Assert.Equal("corr-abc-123", response.Headers.GetValues("X-Correlation-Id").Single());
    }
}
