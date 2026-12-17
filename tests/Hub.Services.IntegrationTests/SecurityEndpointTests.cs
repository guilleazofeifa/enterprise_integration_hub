extern alias OrderSvc;
extern alias CustomerSvc;
extern alias QuerySvc;

using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Hub.Services.IntegrationTests;

public class SecurityEndpointTests
{
    [Fact]
    public Task OrderServiceWhoamiRejectsAnonymousRequests() => AssertUnauthorizedAsync<OrderSvc::Program>();

    [Fact]
    public Task CustomerServiceWhoamiRejectsAnonymousRequests() => AssertUnauthorizedAsync<CustomerSvc::Program>();

    [Fact]
    public Task QueryServiceWhoamiRejectsAnonymousRequests() => AssertUnauthorizedAsync<QuerySvc::Program>();

    private static async Task AssertUnauthorizedAsync<T>() where T : class
    {
        await using var factory = new WebApplicationFactory<T>();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri("/whoami", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
