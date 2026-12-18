extern alias QuerySvc;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using QuerySvc::QueryService.Queries;
using Xunit;

namespace Hub.Services.IntegrationTests;

public sealed class QueryEndpointTests : IDisposable
{
    private const string Issuer = "https://test-issuer.example";
    private const string Audience = "8ea7d8b2-a2f9-45ac-b57a-aa66171a2b95";

    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("integration-test-signing-key-0123456789"));

    private readonly FakeQueryRepository _repository = new();
    private readonly WebApplicationFactory<QuerySvc::Program> _factory;

    public QueryEndpointTests()
    {
        _factory = new WebApplicationFactory<QuerySvc::Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IQueryRepository>();
                services.AddSingleton<IQueryRepository>(_repository);
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    var configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
                    configuration.SigningKeys.Add(SigningKey);
                    options.ConfigurationManager =
                        new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                });
            }));
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task OrdersPassFiltersToTheRepository()
    {
        var response = await GetAsync("/query/orders?status=pending&customerId=CUS-001&limit=10", "orders.read");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(("pending", "CUS-001", 10), _repository.LastOrderSearch);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(100000, 200)]
    [InlineData(null, 50)]
    public async Task LimitIsClamped(int? requested, int expected)
    {
        var uri = requested is null ? "/query/orders" : $"/query/orders?limit={requested}";
        await GetAsync(uri, "orders.read");
        Assert.Equal(expected, _repository.LastOrderSearch.Limit);
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("1")]
    [InlineData("Pending,Failed")]
    public async Task InvalidStatusIsBadRequest(string status)
    {
        var response = await GetAsync($"/query/orders?status={Uri.EscapeDataString(status)}", "orders.read");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CustomersAreReadable()
    {
        var response = await GetAsync("/query/customers", "customers.read");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var customers = await response.Content.ReadFromJsonAsync<List<CustomerView>>();
        Assert.Single(customers!);
    }

    [Fact]
    public async Task SummaryRequiresBothReadScopes()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("/query/summary", "orders.read")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("/query/summary", "customers.read")).StatusCode);

        var both = await GetAsync("/query/summary", "orders.read customers.read");
        Assert.Equal(HttpStatusCode.OK, both.StatusCode);
        var summary = await both.Content.ReadFromJsonAsync<OperationalSummary>();
        Assert.Equal(3, summary!.Orders);
    }

    [Fact]
    public async Task OrdersRequireOrdersReadScope()
    {
        var response = await GetAsync("/query/orders", "customers.read");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("Auditor")]
    [InlineData(null)]
    public async Task ReadsAreForbiddenWithoutAReaderRole(string? role)
    {
        var response = await GetAsync("/query/orders", "orders.read", role);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ViewerCanRead()
    {
        var response = await GetAsync("/query/orders", "orders.read", "Viewer");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ServiceIsReadOnly()
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/query/orders", UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("orders.write", "Operator"));
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    private async Task<HttpResponseMessage> GetAsync(string uri, string scope, string? roles = "Operator")
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(uri, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(scope, roles));
        return await client.SendAsync(request);
    }

    private static string CreateToken(string scope, string? roles)
    {
        var claims = new List<Claim> { new("sub", "user-1"), new("scp", scope) };
        if (roles is not null)
        {
            claims.Add(new Claim("roles", roles));
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Subject = new ClaimsIdentity(claims),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        });
    }

    private sealed class FakeQueryRepository : IQueryRepository
    {
        public (string? Status, string? CustomerId, int Limit) LastOrderSearch { get; private set; }

        public Task<IReadOnlyList<OrderView>> SearchOrdersAsync(string? status, string? customerId, int limit, CancellationToken ct)
        {
            LastOrderSearch = (status, customerId, limit);
            return Task.FromResult<IReadOnlyList<OrderView>>([]);
        }

        public Task<IReadOnlyList<CustomerView>> ListCustomersAsync(int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CustomerView>>(
                [new CustomerView("CUS-001", "Ada", "ada@example.com", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]);

        public Task<OperationalSummary> GetSummaryAsync(CancellationToken ct) =>
            Task.FromResult(new OperationalSummary(1, 3, 60m, [new StatusCount("Pending", 3)]));
    }
}
