extern alias OrderSvc;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Hub.Messaging;
using Hub.Messaging.Contracts;
using Hub.Messaging.Outbox;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using OrderSvc::OrderService.Orders;
using Xunit;

namespace Hub.Services.IntegrationTests;

public sealed class OrderEndpointTests : IDisposable
{
    private const string Issuer = "https://test-issuer.example";
    private const string Audience = "8ea7d8b2-a2f9-45ac-b57a-aa66171a2b95";

    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("integration-test-signing-key-0123456789"));

    private readonly InMemoryOrderRepository _repository;
    private readonly RecordingEventPublisher _events = new();
    private readonly WebApplicationFactory<OrderSvc::Program> _factory;

    public OrderEndpointTests()
    {
        _repository = new InMemoryOrderRepository(_events);
        _factory = new WebApplicationFactory<OrderSvc::Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IOrderRepository>();
                services.AddSingleton<IOrderRepository>(_repository);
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
    public async Task CreateReturnsPendingOrder()
    {
        var response = await SendAsync(HttpMethod.Post, "/orders", "orders.write", new { customerId = "CUS-001", amount = 100 });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var order = await response.Content.ReadFromJsonAsync<Order>();
        Assert.NotNull(order);
        Assert.StartsWith("ORD-", order.Id, StringComparison.Ordinal);
        Assert.Equal("CUS-001", order.CustomerId);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(100m, order.Amount);
    }

    [Theory]
    [InlineData(null, 100)]
    [InlineData("CUS-001", 0)]
    [InlineData("CUS-001", -5)]
    public async Task CreateRejectsInvalidInput(string? customerId, decimal amount)
    {
        var response = await SendAsync(HttpMethod.Post, "/orders", "orders.write", new { customerId, amount });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateRequiresWriteScope()
    {
        var response = await SendAsync(HttpMethod.Post, "/orders", "orders.read", new { customerId = "CUS-001", amount = 10 });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task GetReturnsOrderAndNotFoundForOtherCustomer()
    {
        var created = await CreateAsync("CUS-001", 50);

        var found = await SendAsync(HttpMethod.Get, $"/orders/{created.Id}?customerId=CUS-001", "orders.read");
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);

        var wrongPartition = await SendAsync(HttpMethod.Get, $"/orders/{created.Id}?customerId=CUS-999", "orders.read");
        Assert.Equal(HttpStatusCode.NotFound, wrongPartition.StatusCode);
    }

    [Fact]
    public async Task GetWithoutCustomerIdIsBadRequest()
    {
        var response = await SendAsync(HttpMethod.Get, "/orders/ORD-1", "orders.read");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ListReturnsOnlyTheCustomersOrders()
    {
        await CreateAsync("CUS-001", 10);
        await CreateAsync("CUS-001", 20);
        await CreateAsync("CUS-002", 30);

        var response = await SendAsync(HttpMethod.Get, "/orders?customerId=CUS-001", "orders.read");

        var orders = await response.Content.ReadFromJsonAsync<List<Order>>();
        Assert.NotNull(orders);
        Assert.Equal(2, orders.Count);
        Assert.All(orders, o => Assert.Equal("CUS-001", o.CustomerId));
    }

    [Fact]
    public async Task UpdateChangesStatusAndAmount()
    {
        var created = await CreateAsync("CUS-001", 10);

        var response = await SendAsync(HttpMethod.Put, $"/orders/{created.Id}", "orders.write",
            new { customerId = "CUS-001", status = "Completed", amount = 15 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = await response.Content.ReadFromJsonAsync<Order>();
        Assert.NotNull(updated);
        Assert.Equal(OrderStatus.Completed, updated.Status);
        Assert.Equal(15m, updated.Amount);
    }

    [Fact]
    public async Task UpdateOfFinishedOrderIsConflict()
    {
        var created = await CreateAsync("CUS-001", 10);
        await SendAsync(HttpMethod.Put, $"/orders/{created.Id}", "orders.write", new { customerId = "CUS-001", status = "Failed" });

        var response = await SendAsync(HttpMethod.Put, $"/orders/{created.Id}", "orders.write", new { customerId = "CUS-001", amount = 99 });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task ConcurrentUpdateIsConflictAndPublishesNothing()
    {
        var created = await CreateAsync("CUS-001", 10);
        var before = _events.Events.Count;
        _repository.ConflictOnReplace = true;

        var response = await SendAsync(HttpMethod.Put, $"/orders/{created.Id}", "orders.write", new { customerId = "CUS-001", amount = 99 });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(before, _events.Events.Count);
    }

    [Fact]
    public async Task UpdateOfMissingOrderIsNotFound()
    {
        var response = await SendAsync(HttpMethod.Put, "/orders/ORD-NOPE", "orders.write", new { customerId = "CUS-001", status = "Failed" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("Viewer")]
    [InlineData("Auditor")]
    [InlineData(null)]
    public async Task CreateIsForbiddenWithoutAWriterRole(string? role)
    {
        var response = await SendAsync(HttpMethod.Post, "/orders", "orders.write", new { customerId = "CUS-001", amount = 10 }, role);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AdministratorCanWrite()
    {
        var response = await SendAsync(HttpMethod.Post, "/orders", "orders.write", new { customerId = "CUS-001", amount = 10 }, "Administrator");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task ViewerCannotUpdateButCanRead()
    {
        var created = await CreateAsync("CUS-001", 10);

        var update = await SendAsync(HttpMethod.Put, $"/orders/{created.Id}", "orders.write", new { customerId = "CUS-001", status = "Completed" }, "Viewer");
        Assert.Equal(HttpStatusCode.Forbidden, update.StatusCode);

        var read = await SendAsync(HttpMethod.Get, $"/orders/{created.Id}?customerId=CUS-001", "orders.read", roles: "Viewer");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
    }

    [Fact]
    public async Task CreatePublishesOrderCreatedToTheOrdersTopic()
    {
        var order = await CreateAsync("CUS-001", 25);

        var published = Assert.Single(_events.Events);
        Assert.Equal(Topics.Orders, published.Destination);
        Assert.Equal(EventTypes.OrderCreated, published.EventType);
        var payload = RecordingEventPublisher.As<OrderEvent>(published.Payload);
        Assert.Equal(order.Id, payload.OrderId);
        Assert.Equal("CUS-001", payload.CustomerId);
        Assert.Equal("Pending", payload.Status);
        Assert.Equal(25m, payload.Amount);
    }

    [Theory]
    [InlineData("Completed", EventTypes.OrderCompleted)]
    [InlineData("Failed", EventTypes.OrderFailed)]
    public async Task StatusTransitionPublishesItsOwnEvent(string status, string expectedEvent)
    {
        var order = await CreateAsync("CUS-001", 10);
        await SendAsync(HttpMethod.Put, $"/orders/{order.Id}", "orders.write", new { customerId = "CUS-001", status });

        Assert.Equal(expectedEvent, _events.Events[^1].EventType);
    }

    [Fact]
    public async Task AmountChangeWithoutStatusChangePublishesOrderUpdated()
    {
        var order = await CreateAsync("CUS-001", 10);
        await SendAsync(HttpMethod.Put, $"/orders/{order.Id}", "orders.write", new { customerId = "CUS-001", amount = 12 });

        Assert.Equal(EventTypes.OrderUpdated, _events.Events[^1].EventType);
    }

    [Fact]
    public async Task RejectedRequestsPublishNothing()
    {
        await SendAsync(HttpMethod.Post, "/orders", "orders.write", new { customerId = "CUS-001", amount = 0 });
        await SendAsync(HttpMethod.Put, "/orders/ORD-NOPE", "orders.write", new { customerId = "CUS-001", status = "Failed" });

        Assert.Empty(_events.Events);
    }

    [Fact]
    public async Task BrokerFailureDoesNotFailTheRequest()
    {
        _events.Fail = true;

        var response = await SendAsync(HttpMethod.Post, "/orders", "orders.write", new { customerId = "CUS-001", amount = 10 });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task CorrelationIdIsEchoedOrGenerated()
    {
        using var client = _factory.CreateClient();
        using var withId = new HttpRequestMessage(HttpMethod.Get, new Uri("/health", UriKind.Relative));
        withId.Headers.Add("X-Correlation-Id", "trace-42");
        using var echoed = await client.SendAsync(withId);
        Assert.Equal("trace-42", echoed.Headers.GetValues("X-Correlation-Id").Single());

        using var generated = await client.GetAsync(new Uri("/health", UriKind.Relative));
        Assert.Equal(32, generated.Headers.GetValues("X-Correlation-Id").Single().Length);

        using var malicious = new HttpRequestMessage(HttpMethod.Get, new Uri("/health", UriKind.Relative));
        malicious.Headers.TryAddWithoutValidation("X-Correlation-Id", "<script>");
        using var replaced = await client.SendAsync(malicious);
        Assert.NotEqual("<script>", replaced.Headers.GetValues("X-Correlation-Id").Single());
    }

    private async Task<Order> CreateAsync(string customerId, decimal amount)
    {
        var response = await SendAsync(HttpMethod.Post, "/orders", "orders.write", new { customerId, amount });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Order>())!;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string uri, string scope, object? body = null, string? roles = "Operator")
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(method, new Uri(uri, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(scope, roles));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await client.SendAsync(request);
    }

    private static List<Claim> BuildClaims(string scope, string? roles)
    {
        var claims = new List<Claim> { new("sub", "user-1"), new("scp", scope) };
        if (roles is not null)
        {
            claims.Add(new Claim("roles", roles));
        }

        return claims;
    }

    private static string CreateToken(string scope, string? roles) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Subject = new ClaimsIdentity(BuildClaims(scope, roles)),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        });

    internal sealed class InMemoryOrderRepository(RecordingEventPublisher relay) : IOrderRepository
    {
        private readonly ConcurrentDictionary<(string CustomerId, string Id), Order> _orders = new();

        /// <summary>Simulates another writer changing the order between the endpoint's read and write.</summary>
        public bool ConflictOnReplace { get; set; }

        // The real relay publishes after the write commits; here it happens immediately.
        private void RelayAll(IReadOnlyList<OutboxEvent> events)
        {
            foreach (var e in events)
            {
                relay.PublishStoredAsync(e, CancellationToken.None).GetAwaiter().GetResult();
            }
        }

        public Task<Order> CreateAsync(Order order, IReadOnlyList<OutboxEvent> events, CancellationToken ct)
        {
            _orders[(order.CustomerId, order.Id)] = order;
            RelayAll(events);
            return Task.FromResult(order);
        }

        public Task<Order?> GetAsync(string customerId, string id, CancellationToken ct) =>
            Task.FromResult(_orders.GetValueOrDefault((customerId, id)));

        public Task<IReadOnlyList<Order>> ListByCustomerAsync(string customerId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Order>>(_orders.Values.Where(o => o.CustomerId == customerId).ToList());

        public Task<Order?> ReplaceAsync(Order order, IReadOnlyList<OutboxEvent> events, CancellationToken ct)
        {
            if (ConflictOnReplace)
            {
                throw new VersionConflictException();
            }

            if (!_orders.ContainsKey((order.CustomerId, order.Id)))
            {
                return Task.FromResult<Order?>(null);
            }

            _orders[(order.CustomerId, order.Id)] = order;
            RelayAll(events);
            return Task.FromResult<Order?>(order);
        }
    }
}
