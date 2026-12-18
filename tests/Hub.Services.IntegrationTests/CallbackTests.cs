extern alias CallbackFn;
extern alias ErpMockSvc;
extern alias OrderSvc;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Azure.Core;
using CallbackFn::CallbackFunction.Callbacks;
using Hub.Common.Security;
using Hub.Messaging;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using OrderSvc::OrderService.Orders;
using Xunit;

namespace Hub.Services.IntegrationTests;

internal sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class StubOrders(OrderUpdateOutcome outcome) : IOrderServiceClient
{
    public List<(string OrderId, string CustomerId, string Status, string CorrelationId)> Calls { get; } = [];

    public Task<OrderUpdateOutcome> UpdateStatusAsync(string orderId, string customerId, string status, string correlationId, CancellationToken ct)
    {
        Calls.Add((orderId, customerId, status, correlationId));
        return Task.FromResult(outcome);
    }
}

public class ErpCallbackHandlerTests
{
    private const string Secret = "0123456789abcdef0123456789abcdef";
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static readonly string ValidBody =
        """{"eventId":"evt-1","orderId":"ORD-1","customerId":"CUS-1","status":"Completed","occurredAt":"2026-12-17T11:59:00Z"}""";

    private static (ErpCallbackHandler Handler, StubOrders Orders) Create(OrderUpdateOutcome outcome = OrderUpdateOutcome.Applied, string? previous = null)
    {
        var orders = new StubOrders(outcome);
        var options = new CallbackOptions { SigningSecret = Secret, PreviousSigningSecret = previous };
        return (new ErpCallbackHandler(options, orders, new FixedTime(Now), NullLogger<ErpCallbackHandler>.Instance), orders);
    }

    private static Task<CallbackResult> SendAsync(
        ErpCallbackHandler handler, string body, string secret = Secret, long? timestamp = null, string? signature = null, string? correlationId = null)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var ts = timestamp ?? Now.ToUnixTimeSeconds();
        return handler.HandleAsync(bytes, ts.ToString(System.Globalization.CultureInfo.InvariantCulture),
            signature ?? WebhookSignature.Sign(secret, ts, bytes), correlationId, CancellationToken.None);
    }

    [Fact]
    public async Task AValidCallbackIsForwardedToTheOrderService()
    {
        var (handler, orders) = Create();

        var result = await SendAsync(handler, ValidBody);

        Assert.Equal(200, result.StatusCode);
        var call = Assert.Single(orders.Calls);
        Assert.Equal(("ORD-1", "CUS-1", "Completed"), (call.OrderId, call.CustomerId, call.Status));
        Assert.Equal("evt-1", call.CorrelationId); // no correlation header: the event id traces it
    }

    [Fact]
    public async Task TheCallersCorrelationIdIsKept()
    {
        var (handler, orders) = Create();

        await SendAsync(handler, ValidBody, correlationId: "trace-7");

        Assert.Equal("trace-7", orders.Calls.Single().CorrelationId);
    }

    [Fact]
    public async Task ASignatureFromTheOldSecretIsAcceptedDuringRotation()
    {
        var (handler, orders) = Create(previous: "old-secret-0123456789abcdef012345");

        var result = await SendAsync(handler, ValidBody, secret: "old-secret-0123456789abcdef012345");

        Assert.Equal(200, result.StatusCode);
        Assert.Single(orders.Calls);
    }

    [Theory]
    [InlineData("wrong-signature")]
    [InlineData("")]
    public async Task ABadOrMissingSignatureIsUnauthorizedAndNothingIsForwarded(string signature)
    {
        var (handler, orders) = Create();

        var result = await SendAsync(handler, ValidBody, signature: signature);

        Assert.Equal(401, result.StatusCode);
        Assert.Empty(orders.Calls);
    }

    [Fact]
    public async Task ABodySignedWithAnotherSecretIsUnauthorized()
    {
        var (handler, orders) = Create();

        var result = await SendAsync(handler, ValidBody, secret: "another-secret-0123456789abcdef0123");

        Assert.Equal(401, result.StatusCode);
        Assert.Empty(orders.Calls);
    }

    [Theory]
    [InlineData(-600)]
    [InlineData(600)]
    public async Task AReplayedOrFutureTimestampIsUnauthorized(int offsetSeconds)
    {
        var (handler, orders) = Create();

        // Correctly signed, but for a time outside the allowed skew: a captured request cannot be replayed later.
        var result = await SendAsync(handler, ValidBody, timestamp: Now.ToUnixTimeSeconds() + offsetSeconds);

        Assert.Equal(401, result.StatusCode);
        Assert.Empty(orders.Calls);
    }

    [Theory]
    [InlineData("9000000000000000000")]
    [InlineData("99999999999999999999")]
    public async Task AnAbsurdTimestampIsUnauthorizedNotAServerError(string timestamp)
    {
        var (handler, orders) = Create();
        var body = Encoding.UTF8.GetBytes(ValidBody);

        var result = await handler.HandleAsync(body, timestamp, "sha256=00", null, CancellationToken.None);

        Assert.Equal(401, result.StatusCode);
        Assert.Empty(orders.Calls);
    }

    [Theory]
    [InlineData("bad\r\nheader")]
    [InlineData("<script>")]
    [InlineData("")]
    public async Task AnInvalidCorrelationIdFallsBackToTheEventId(string correlation)
    {
        var (handler, orders) = Create();

        await SendAsync(handler, ValidBody, correlationId: correlation);

        Assert.Equal("evt-1", orders.Calls.Single().CorrelationId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("abc")]
    [InlineData("-5")]
    public async Task AMissingOrMalformedTimestampIsUnauthorized(string? timestamp)
    {
        var (handler, _) = Create();
        var body = Encoding.UTF8.GetBytes(ValidBody);

        var result = await handler.HandleAsync(body, timestamp, WebhookSignature.Sign(Secret, 0, body), null, CancellationToken.None);

        Assert.Equal(401, result.StatusCode);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("""{"eventId":"e","orderId":"ORD-1","customerId":"CUS-1","status":"Pending"}""")]
    [InlineData("""{"eventId":"e","orderId":"ORD-1","customerId":"CUS-1"}""")]
    [InlineData("""{"eventId":"e","orderId":"../../admin","customerId":"CUS-1","status":"Completed"}""")]
    [InlineData("""{"eventId":"e","orderId":"ORD-1","status":"Completed"}""")]
    [InlineData("""{"orderId":"ORD-1","customerId":"CUS-1","status":"Completed"}""")]
    public async Task AnInvalidPayloadIsBadRequestAndNothingIsForwarded(string body)
    {
        var (handler, orders) = Create();

        var result = await SendAsync(handler, body);

        Assert.Equal(400, result.StatusCode);
        Assert.Empty(orders.Calls);
    }

    [Fact]
    public async Task AnOversizedBodyIsRejectedBeforeAnythingElse()
    {
        var (handler, orders) = Create();

        var result = await SendAsync(handler, new string('x', 70_000));

        Assert.Equal(413, result.StatusCode);
        Assert.Empty(orders.Calls);
    }

    [Theory]
    [InlineData(OrderUpdateOutcome.Applied, 200, null)]
    [InlineData(OrderUpdateOutcome.NotFound, 404, null)]
    [InlineData(OrderUpdateOutcome.Conflict, 409, null)]
    [InlineData(OrderUpdateOutcome.Rejected, 502, null)]
    [InlineData(OrderUpdateOutcome.Unavailable, 503, 30)]
    public async Task OrderServiceOutcomesBecomeStatusCodesTheErpCanActOn(OrderUpdateOutcome outcome, int status, int? retryAfter)
    {
        var (handler, _) = Create(outcome);

        var result = await SendAsync(handler, ValidBody);

        Assert.Equal(status, result.StatusCode);
        Assert.Equal(retryAfter, result.RetryAfterSeconds);
    }

    [Theory]
    [InlineData("short")]
    public void WeakSigningSecretsAreRefusedAtStartup(string secret) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new CallbackOptions { SigningSecret = secret }.Validate());
}

public class OrderServiceClientTests
{
    private static (OrderServiceClient Client, StubHandler Handler) Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new StubHandler(respond);
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://orders.test/") };
        return (new OrderServiceClient(http, NullLogger<OrderServiceClient>.Instance), handler);
    }

    [Fact]
    public async Task SendsAPutWithTheStatusAndTheCorrelationId()
    {
        var (client, handler) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var outcome = await client.UpdateStatusAsync("ORD-1", "CUS-1", "Completed", "trace-1", CancellationToken.None);

        Assert.Equal(OrderUpdateOutcome.Applied, outcome);
        var (request, body) = Assert.Single(handler.Calls);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal("http://orders.test/orders/ORD-1", request.RequestUri!.ToString());
        Assert.Equal("trace-1", request.Headers.GetValues("X-Correlation-Id").Single());
        Assert.Contains("\"status\":\"Completed\"", body, StringComparison.Ordinal);
        Assert.Contains("\"customerId\":\"CUS-1\"", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, OrderUpdateOutcome.NotFound)]
    [InlineData(HttpStatusCode.Conflict, OrderUpdateOutcome.Conflict)]
    [InlineData(HttpStatusCode.BadRequest, OrderUpdateOutcome.Rejected)]
    [InlineData(HttpStatusCode.Unauthorized, OrderUpdateOutcome.Rejected)]
    [InlineData(HttpStatusCode.Forbidden, OrderUpdateOutcome.Rejected)]
    [InlineData(HttpStatusCode.InternalServerError, OrderUpdateOutcome.Unavailable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, OrderUpdateOutcome.Unavailable)]
    [InlineData(HttpStatusCode.TooManyRequests, OrderUpdateOutcome.Unavailable)]
    public async Task MapsStatusCodesToOutcomes(HttpStatusCode status, OrderUpdateOutcome expected)
    {
        var (client, _) = Create(_ => new HttpResponseMessage(status));

        Assert.Equal(expected, await client.UpdateStatusAsync("ORD-1", "CUS-1", "Completed", "t", CancellationToken.None));
    }

    [Fact]
    public async Task AConflictIsAskedAgainSoARacingDuplicateIsNotReportedAsFinal()
    {
        var responses = new Queue<HttpStatusCode>([HttpStatusCode.Conflict, HttpStatusCode.OK]);
        var (client, handler) = Create(_ => new HttpResponseMessage(responses.Dequeue()));

        var outcome = await client.UpdateStatusAsync("ORD-1", "CUS-1", "Completed", "t", CancellationToken.None);

        Assert.Equal(OrderUpdateOutcome.Applied, outcome);
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task AConflictThatPersistsIsReported()
    {
        var (client, handler) = Create(_ => new HttpResponseMessage(HttpStatusCode.Conflict));

        Assert.Equal(OrderUpdateOutcome.Conflict, await client.UpdateStatusAsync("ORD-1", "CUS-1", "Failed", "t", CancellationToken.None));
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task ANetworkFailureIsUnavailable()
    {
        var (client, _) = Create(_ => throw new HttpRequestException("connection refused"));

        Assert.Equal(OrderUpdateOutcome.Unavailable, await client.UpdateStatusAsync("ORD-1", "CUS-1", "Completed", "t", CancellationToken.None));
    }

    [Fact]
    public async Task OrderIdsAreEscapedInThePath()
    {
        var (client, handler) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK));

        await client.UpdateStatusAsync("a/b?c", "CUS-1", "Completed", "t", CancellationToken.None);

        Assert.Equal("/orders/a%2Fb%3Fc", handler.Calls.Single().Request.RequestUri!.AbsolutePath);
    }
}

/// <summary>ERP mock -> signed webhook -> Callback handler -> real Order Service pipeline (app token, no scp claim).</summary>
public sealed class CallbackFlowTests : IDisposable
{
    private const string Issuer = "https://test-issuer.example";
    private const string Audience = "8ea7d8b2-a2f9-45ac-b57a-aa66171a2b95";
    private const string Secret = "0123456789abcdef0123456789abcdef";
    private static readonly SymmetricSecurityKey SigningKey = new(Encoding.UTF8.GetBytes("integration-test-signing-key-0123456789"));

    private readonly RecordingEventPublisher _events = new();
    private readonly WebApplicationFactory<OrderSvc::Program> _orders;
    private readonly WebApplicationFactory<ErpMockSvc::Program> _erp;

    public CallbackFlowTests()
    {
        _orders = new WebApplicationFactory<OrderSvc::Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IOrderRepository>();
                services.AddSingleton<IOrderRepository>(new OrderEndpointTests.InMemoryOrderRepository(_events));
                services.RemoveAll<IEventPublisher>();
                services.AddSingleton<IEventPublisher>(_events);
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    var configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
                    configuration.SigningKeys.Add(SigningKey);
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                });
            }));

        // What the function does in Azure: call the Order Service with its own (application) token.
        var orderClient = new HttpClient(new BearerTokenHandler(new TestCredential(), "api://eih/.default") { InnerHandler = _orders.Server.CreateHandler() })
        {
            BaseAddress = new Uri("http://orders.test/"),
        };
        var handler = new ErpCallbackHandler(
            new CallbackOptions { SigningSecret = Secret },
            new OrderServiceClient(orderClient, NullLogger<OrderServiceClient>.Instance),
            TimeProvider.System,
            NullLogger<ErpCallbackHandler>.Instance);

        _erp = new WebApplicationFactory<ErpMockSvc::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Callback:Url", "http://callback.test/api/erp/callback");
            builder.UseSetting("Callback:SigningSecret", Secret);
            builder.ConfigureTestServices(services =>
                services.AddHttpClient("callback").ConfigurePrimaryHttpMessageHandler(() => new FunctionHandler(handler)));
        });
    }

    public void Dispose()
    {
        _erp.Dispose();
        _orders.Dispose();
    }

    private sealed class TestCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => Token();

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => new(Token());

        private static AccessToken Token() => new(
            new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = Issuer,
                Audience = Audience,
                Expires = DateTime.UtcNow.AddMinutes(5),
                // An application token: app roles only, no "scp".
                Subject = new ClaimsIdentity([new Claim("sub", "callback-function"), new Claim("roles", "Operator")]),
                SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
            }),
            DateTimeOffset.UtcNow.AddMinutes(5));
    }

    /// <summary>Plays the Azure Functions host: turns the HTTP request into a call to the handler.</summary>
    private sealed class FunctionHandler(ErpCallbackHandler handler) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            var result = await handler.HandleAsync(
                body,
                request.Headers.GetValues(WebhookSignature.TimestampHeader).FirstOrDefault(),
                request.Headers.GetValues(WebhookSignature.SignatureHeader).FirstOrDefault(),
                null,
                cancellationToken);
            return new HttpResponseMessage((HttpStatusCode)result.StatusCode);
        }
    }

    private async Task<Order> CreateOrderAsync()
    {
        using var client = _orders.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/orders", UriKind.Relative)) { Content = JsonContent.Create(new { customerId = "CUS-1", amount = 25 }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new TestCredential().GetToken(default, default).Token);
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var order = (await response.Content.ReadFromJsonAsync<Order>())!;

        using var erp = _erp.CreateClient();
        (await erp.PutAsJsonAsync($"/erp/orders/{order.Id}", new { customerId = "CUS-1", status = "Pending", amount = 25 })).EnsureSuccessStatusCode();
        return order;
    }

    private async Task<int> CallbackAsync(string orderId, string status)
    {
        using var erp = _erp.CreateClient();
        var response = await erp.PostAsJsonAsync($"/erp/orders/{orderId}/callback", new { status });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("receiverStatus").GetInt32();
    }

    private async Task<Order> GetOrderAsync(string id)
    {
        using var client = _orders.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"/orders/{id}?customerId=CUS-1", UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new TestCredential().GetToken(default, default).Token);
        return (await (await client.SendAsync(request)).Content.ReadFromJsonAsync<Order>())!;
    }

    [Fact]
    public async Task AnErpCallbackCompletesTheOrderAndEmitsOneEvent()
    {
        var order = await CreateOrderAsync();
        var eventsBefore = _events.Events.Count;

        Assert.Equal(200, await CallbackAsync(order.Id, "Completed"));

        Assert.Equal(OrderStatus.Completed, (await GetOrderAsync(order.Id)).Status);
        Assert.Equal(eventsBefore + 1, _events.Events.Count);
    }

    [Fact]
    public async Task ADuplicateCallbackIsHarmlessAndEmitsNothingNew()
    {
        var order = await CreateOrderAsync();
        await CallbackAsync(order.Id, "Completed");
        var eventsAfterFirst = _events.Events.Count;

        Assert.Equal(200, await CallbackAsync(order.Id, "Completed")); // webhook redelivery

        Assert.Equal(eventsAfterFirst, _events.Events.Count);
    }

    [Fact]
    public async Task AContradictoryLaterCallbackIsRefused()
    {
        var order = await CreateOrderAsync();
        await CallbackAsync(order.Id, "Completed");

        Assert.Equal(409, await CallbackAsync(order.Id, "Failed"));
        Assert.Equal(OrderStatus.Completed, (await GetOrderAsync(order.Id)).Status);
    }

    [Fact]
    public async Task ACallbackForAnOrderTheHubDoesNotKnowIsNotFound()
    {
        using var erp = _erp.CreateClient();
        (await erp.PutAsJsonAsync("/erp/orders/ORD-GHOST", new { customerId = "CUS-1", status = "Pending", amount = 5 })).EnsureSuccessStatusCode();

        Assert.Equal(404, await CallbackAsync("ORD-GHOST", "Completed"));
    }
}
