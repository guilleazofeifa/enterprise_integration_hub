extern alias CustomerSvc;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using CustomerSvc::CustomerService.Customers;
using Hub.Messaging;
using Hub.Messaging.Contracts;
using Hub.Messaging.Outbox;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Hub.Services.IntegrationTests;

public sealed class CustomerEndpointTests : IDisposable
{
    private const string Issuer = "https://test-issuer.example";
    private const string Audience = "8ea7d8b2-a2f9-45ac-b57a-aa66171a2b95";

    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("integration-test-signing-key-0123456789"));

    private readonly InMemoryCustomerRepository _repository;
    private readonly RecordingEventPublisher _events = new();
    private readonly WebApplicationFactory<CustomerSvc::Program> _factory;

    public CustomerEndpointTests()
    {
        _repository = new InMemoryCustomerRepository(_events);
        var repository = _repository;
        _factory = new WebApplicationFactory<CustomerSvc::Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ICustomerRepository>();
                services.AddSingleton<ICustomerRepository>(repository);
                services.RemoveAll<IEventPublisher>();
                services.AddSingleton<IEventPublisher>(_events);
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
    public async Task CreateReturnsCustomer()
    {
        var response = await SendAsync(HttpMethod.Post, "/customers", "customers.write", new { name = " Ada Lovelace ", email = "ada@example.com" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var customer = await response.Content.ReadFromJsonAsync<Customer>();
        Assert.NotNull(customer);
        Assert.StartsWith("CUS-", customer.Id, StringComparison.Ordinal);
        Assert.Equal("Ada Lovelace", customer.Name);
        Assert.Equal("ada@example.com", customer.Email);
    }

    [Theory]
    [InlineData(null, "ada@example.com")]
    [InlineData("  ", "ada@example.com")]
    [InlineData("Ada", null)]
    [InlineData("Ada", "not-an-email")]
    [InlineData("Ada", "Ada <ada@example.com>")]
    public async Task CreateRejectsInvalidInput(string? name, string? email)
    {
        var response = await SendAsync(HttpMethod.Post, "/customers", "customers.write", new { name, email });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task GetReturnsCustomerOrNotFound()
    {
        var created = await CreateAsync("Ada", "ada@example.com");

        var found = await SendAsync(HttpMethod.Get, $"/customers/{created.Id}", "customers.read");
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);

        var missing = await SendAsync(HttpMethod.Get, "/customers/CUS-NOPE", "customers.read");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task ListReturnsAllCustomers()
    {
        await CreateAsync("Ada", "ada@example.com");
        await CreateAsync("Grace", "grace@example.com");

        var response = await SendAsync(HttpMethod.Get, "/customers", "customers.read");

        var customers = await response.Content.ReadFromJsonAsync<List<Customer>>();
        Assert.NotNull(customers);
        Assert.Equal(2, customers.Count);
    }

    [Fact]
    public async Task UpdateChangesOnlySuppliedFields()
    {
        var created = await CreateAsync("Ada", "ada@example.com");

        var response = await SendAsync(HttpMethod.Put, $"/customers/{created.Id}", "customers.write", new { email = "ada@new.example.com" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = await response.Content.ReadFromJsonAsync<Customer>();
        Assert.NotNull(updated);
        Assert.Equal("Ada", updated.Name);
        Assert.Equal("ada@new.example.com", updated.Email);
        Assert.True(updated.UpdatedAt >= created.UpdatedAt);
    }

    [Fact]
    public async Task UpdateRejectsInvalidEmail()
    {
        var created = await CreateAsync("Ada", "ada@example.com");
        var response = await SendAsync(HttpMethod.Put, $"/customers/{created.Id}", "customers.write", new { email = "nope" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task UpdateOfMissingCustomerIsNotFound()
    {
        var response = await SendAsync(HttpMethod.Put, "/customers/CUS-NOPE", "customers.write", new { name = "X" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task CreateRequiresWriteScope()
    {
        var response = await SendAsync(HttpMethod.Post, "/customers", "customers.read", new { name = "Ada", email = "ada@example.com" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("Viewer")]
    [InlineData("Auditor")]
    [InlineData(null)]
    public async Task CreateIsForbiddenWithoutAWriterRole(string? role)
    {
        var response = await SendAsync(HttpMethod.Post, "/customers", "customers.write", new { name = "Ada", email = "ada@example.com" }, role);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ViewerCanRead()
    {
        var response = await SendAsync(HttpMethod.Get, "/customers", "customers.read", roles: "Viewer");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task EndpointsRequireAuthentication()
    {
        using var client = _factory.CreateClient();
        var response = await client.GetAsync(new Uri("/customers", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task CreateUsesLongCollisionResistantId()
    {
        var created = await CreateAsync("Ada", "ada@example.com");
        Assert.Equal(20, created.Id.Length);
    }

    [Fact]
    public async Task CreateIdCollisionIsConflictNotServerError()
    {
        _repository.ConflictOnCreate = true;
        var response = await SendAsync(HttpMethod.Post, "/customers", "customers.write", new { name = "Ada", email = "ada@example.com" });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task UpdateWithStaleIfMatchIsPreconditionFailed()
    {
        var created = await CreateAsync("Ada", "ada@example.com");
        var first = await SendAsync(HttpMethod.Put, $"/customers/{created.Id}", "customers.write", new { name = "Ada L." }, ifMatch: created.ETag);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        // created.ETag is now stale: a concurrent writer already changed the document.
        var stale = await SendAsync(HttpMethod.Put, $"/customers/{created.Id}", "customers.write", new { email = "x@example.com" }, ifMatch: created.ETag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
    }

    [Fact]
    public async Task CreatePublishesCustomerCreated()
    {
        var customer = await CreateAsync("Ada", "ada@example.com");

        var published = Assert.Single(_events.Events);
        Assert.Equal(Topics.Customers, published.Destination);
        Assert.Equal(EventTypes.CustomerCreated, published.EventType);
        Assert.Equal(customer.Id, RecordingEventPublisher.As<CustomerEvent>(published.Payload).CustomerId);
    }

    [Fact]
    public async Task UpdatePublishesCustomerUpdated()
    {
        var customer = await CreateAsync("Ada", "ada@example.com");
        await SendAsync(HttpMethod.Put, $"/customers/{customer.Id}", "customers.write", new { name = "Ada L." });

        Assert.Equal(EventTypes.CustomerUpdated, _events.Events[^1].EventType);
        Assert.Equal("Ada L.", RecordingEventPublisher.As<CustomerEvent>(_events.Events[^1].Payload).Name);
    }

    [Fact]
    public async Task BrokerFailureDoesNotFailTheRequest()
    {
        _events.Fail = true;
        var response = await SendAsync(HttpMethod.Post, "/customers", "customers.write", new { name = "Ada", email = "ada@example.com" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private async Task<Customer> CreateAsync(string name, string email)
    {
        var response = await SendAsync(HttpMethod.Post, "/customers", "customers.write", new { name, email });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Customer>())!;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string uri, string scope, object? body = null, string? roles = "Operator", string? ifMatch = null)
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(method, new Uri(uri, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(scope, roles));
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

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

    private sealed class InMemoryCustomerRepository(RecordingEventPublisher relay) : ICustomerRepository
    {
        private readonly ConcurrentDictionary<string, Customer> _customers = new();

        public bool ConflictOnCreate { get; set; }

        private void RelayAll(IReadOnlyList<OutboxEvent> events)
        {
            foreach (var e in events)
            {
                relay.PublishStoredAsync(e, CancellationToken.None).GetAwaiter().GetResult();
            }
        }

        public Task<Customer> CreateAsync(Customer customer, IReadOnlyList<OutboxEvent> events, CancellationToken ct)
        {
            if (ConflictOnCreate)
            {
                throw Cosmos(HttpStatusCode.Conflict);
            }

            var stored = customer with { ETag = NewEtag() };
            _customers[customer.Id] = stored;
            RelayAll(events);
            return Task.FromResult(stored);
        }

        public Task<Customer?> GetAsync(string id, CancellationToken ct) =>
            Task.FromResult(_customers.GetValueOrDefault(id));

        public Task<IReadOnlyList<Customer>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Customer>>(_customers.Values.ToList());

        public Task<Customer?> ReplaceAsync(Customer customer, IReadOnlyList<OutboxEvent> events, CancellationToken ct)
        {
            if (!_customers.TryGetValue(customer.Id, out var current))
            {
                return Task.FromResult<Customer?>(null);
            }

            if (OutboxDocuments.NormalizeETag(customer.ETag) is { } expected && expected != OutboxDocuments.NormalizeETag(current.ETag))
            {
                throw new VersionConflictException();
            }

            var stored = customer with { ETag = NewEtag() };
            _customers[customer.Id] = stored;
            RelayAll(events);
            return Task.FromResult<Customer?>(stored);
        }

        private static string NewEtag() => $"\"{Guid.NewGuid()}\"";

        private static CosmosException Cosmos(HttpStatusCode status) => new("simulated", status, 0, string.Empty, 0);
    }
}
