extern alias IntegrationSvc;
extern alias ErpMockSvc;

using System.Net;
using System.Net.Http.Json;
using Hub.Messaging;
using Hub.Messaging.Contracts;
using IntegrationSvc::IntegrationService.Erp;
using IntegrationSvc::IntegrationService.Messaging;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using MockRecord = ErpMockSvc::ErpMock.Erp.ErpOrderRecord;

namespace Hub.Services.IntegrationTests;

internal sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string Body)> Calls { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls.Add((request, request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
        return respond(request);
    }
}

internal sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => client;
}

public class ErpClientTests
{
    private static (ErpClient Client, StubHandler Handler) Create(Func<HttpRequestMessage, HttpResponseMessage> respond, string baseUrl = "http://erp.test/")
    {
        var handler = new StubHandler(respond);
        var http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl) };
        return (new ErpClient(new SingleClientFactory(http), new ErpResilienceOptions()), handler);
    }

    private static readonly ErpOrderRequest Request = new("CUS-1", "Pending", 10m, DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task PutsTheOrderWithCorrelationIdAndEscapedId()
    {
        var (client, handler) = Create(_ => new HttpResponseMessage(HttpStatusCode.Created));

        await client.SyncOrderAsync("ORD/1 x", Request, "corr-9", CancellationToken.None);

        var (request, body) = Assert.Single(handler.Calls);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.EndsWith("/erp/orders/ORD%2F1%20x", request.RequestUri!.AbsoluteUri, StringComparison.Ordinal);
        Assert.Equal("corr-9", request.Headers.GetValues("X-Correlation-Id").Single());
        Assert.Contains("\"customerId\":\"CUS-1\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeepsAPathPrefixOnTheBaseAddress()
    {
        var (client, handler) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK), "https://gateway.test/erp-api/v1/");

        await client.SyncOrderAsync("ORD-1", Request, "c", CancellationToken.None);

        Assert.Equal("https://gateway.test/erp-api/v1/erp/orders/ORD-1", handler.Calls.Single().Request.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task SendsWhenTheChangeHappenedSoTheErpCanIgnoreStaleWrites()
    {
        var (client, handler) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK));

        await client.SyncOrderAsync("ORD-1", Request, "c", CancellationToken.None);

        Assert.Contains("\"occurredAt\":\"1970-01-01T00:00:00+00:00\"", handler.Calls.Single().Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.Locked)]
    public async Task AuthRoutingAndConflictErrorsAreRetriedNotDeadLettered(HttpStatusCode status)
    {
        var (client, _) = Create(_ => new HttpResponseMessage(status));
        await Assert.ThrowsAsync<TransientIntegrationException>(() =>
            client.SyncOrderAsync("ORD-1", Request, "c", CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    public async Task ServerSideAndThrottlingFailuresAreTransient(HttpStatusCode status)
    {
        var (client, _) = Create(_ => new HttpResponseMessage(status));
        await Assert.ThrowsAsync<TransientIntegrationException>(() =>
            client.SyncOrderAsync("ORD-1", Request, "c", CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.UnsupportedMediaType)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    public async Task ClientErrorsAboutTheRequestArePermanent(HttpStatusCode status)
    {
        var (client, _) = Create(_ => new HttpResponseMessage(status));
        await Assert.ThrowsAsync<PermanentIntegrationException>(() =>
            client.SyncOrderAsync("ORD-1", Request, "c", CancellationToken.None));
    }

    [Fact]
    public async Task UnreachableErpIsTransient()
    {
        var (client, _) = Create(_ => throw new HttpRequestException("connection refused"));
        await Assert.ThrowsAsync<TransientIntegrationException>(() =>
            client.SyncOrderAsync("ORD-1", Request, "c", CancellationToken.None));
    }

    [Fact]
    public async Task CallerCancellationIsNotTreatedAsATimeout()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var (client, _) = Create(_ => throw new TaskCanceledException());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.SyncOrderAsync("ORD-1", Request, "c", cts.Token));
    }
}

public sealed class ErpIntegrationHandlerTests : IDisposable
{
    private readonly WebApplicationFactory<ErpMockSvc::Program> _erpMock = new();

    public void Dispose() => _erpMock.Dispose();

    private ErpIntegrationHandler CreateHandler() =>
        new(new ErpClient(new SingleClientFactory(_erpMock.CreateClient()), new ErpResilienceOptions()), NullLogger<ErpIntegrationHandler>.Instance);

    private static IntegrationMessage Message(string eventType, object? body, string id = "m-1") =>
        new(id, eventType, "corr-1", 1, BinaryData.FromObjectAsJson(body, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));

    private static OrderEvent Order(string status = "Pending", decimal amount = 50, int minutes = 0) =>
        new("ORD-1", "CUS-1", status, amount, DateTimeOffset.UnixEpoch.AddMinutes(minutes));

    private async Task<MockRecord?> GetFromErpAsync(string orderId)
    {
        using var client = _erpMock.CreateClient();
        var response = await client.GetAsync(new Uri($"/erp/orders/{orderId}", UriKind.Relative));
        return response.StatusCode == HttpStatusCode.NotFound ? null : await response.Content.ReadFromJsonAsync<MockRecord>();
    }

    [Fact]
    public async Task OrderCreatedIsSyncedToTheErp()
    {
        await CreateHandler().HandleAsync(Message(EventTypes.OrderCreated, Order()), CancellationToken.None);

        var record = await GetFromErpAsync("ORD-1");
        Assert.NotNull(record);
        Assert.Equal("CUS-1", record.CustomerId);
        Assert.Equal(50m, record.Amount);
    }

    [Fact]
    public async Task RedeliveryIsHarmless()
    {
        var handler = CreateHandler();
        var message = Message(EventTypes.OrderCreated, Order());

        await handler.HandleAsync(message, CancellationToken.None);
        await handler.HandleAsync(message, CancellationToken.None);

        Assert.Equal(1, (await GetFromErpAsync("ORD-1"))!.Revision);
    }

    [Theory]
    [InlineData(EventTypes.OrderCompleted, "Completed")]
    [InlineData(EventTypes.OrderFailed, "Failed")]
    public async Task StatusEventsUpdateTheErpRecord(string eventType, string status)
    {
        var handler = CreateHandler();
        await handler.HandleAsync(Message(EventTypes.OrderCreated, Order()), CancellationToken.None);
        await handler.HandleAsync(Message(eventType, Order(status)), CancellationToken.None);

        var record = await GetFromErpAsync("ORD-1");
        Assert.Equal(status, record!.Status);
        Assert.Equal(2, record.Revision);
    }

    [Fact]
    public async Task ErpOutageIsTransientSoTheMessageIsRetried()
    {
        using (var admin = _erpMock.CreateClient())
        {
            await admin.PutAsJsonAsync("/erp/_faults", new { failureRate = 1, failureStatus = 503 });
        }

        await Assert.ThrowsAsync<TransientIntegrationException>(() =>
            CreateHandler().HandleAsync(Message(EventTypes.OrderCreated, Order()), CancellationToken.None));
    }

    [Fact]
    public async Task ErpRejectionIsPermanentSoTheMessageIsDeadLettered()
    {
        // Passes local validation but the ERP rejects the status with 400.
        await Assert.ThrowsAsync<PermanentIntegrationException>(() =>
            CreateHandler().HandleAsync(Message(EventTypes.OrderCreated, Order(status: "Bogus")), CancellationToken.None));
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData(null)]
    public async Task UnreadableBodiesArePermanent(string? raw)
    {
        var body = raw is null ? new IntegrationMessage("m", EventTypes.OrderCreated, "c", 1, BinaryData.FromString("null"))
                               : new IntegrationMessage("m", EventTypes.OrderCreated, "c", 1, BinaryData.FromString(raw));
        await Assert.ThrowsAsync<PermanentIntegrationException>(() => CreateHandler().HandleAsync(body, CancellationToken.None));
    }

    [Fact]
    public async Task OrderWithoutIdsIsPermanent() =>
        await Assert.ThrowsAsync<PermanentIntegrationException>(() =>
            CreateHandler().HandleAsync(Message(EventTypes.OrderCreated, new OrderEvent("", "", "Pending", 1, DateTimeOffset.UtcNow)), CancellationToken.None));

    [Fact]
    public async Task UnknownEventTypesAreDeadLetteredNotSilentlyDropped() =>
        await Assert.ThrowsAsync<PermanentIntegrationException>(() =>
            CreateHandler().HandleAsync(Message("OrderCancelled", Order()), CancellationToken.None));

    [Theory]
    [InlineData("", 10)]
    [InlineData("  ", 10)]
    [InlineData("Pending", 0)]
    [InlineData("Pending", -1)]
    public async Task InvalidOrdersAreRejectedLocallyWithoutCallingTheErp(string status, decimal amount)
    {
        await Assert.ThrowsAsync<PermanentIntegrationException>(() =>
            CreateHandler().HandleAsync(Message(EventTypes.OrderCreated, Order(status, amount)), CancellationToken.None));

        Assert.Null(await GetFromErpAsync("ORD-1"));
    }

    [Fact]
    public async Task RedeliveredOlderEventDoesNotRollTheErpBack()
    {
        var handler = CreateHandler();
        // OrderCreated fails once and is redelivered after OrderCompleted has already been processed.
        await handler.HandleAsync(Message(EventTypes.OrderCompleted, Order("Completed", minutes: 5)), CancellationToken.None);
        await handler.HandleAsync(Message(EventTypes.OrderCreated, Order("Pending", minutes: 0)), CancellationToken.None);

        var record = await GetFromErpAsync("ORD-1");
        Assert.Equal("Completed", record!.Status);
        Assert.Equal(1, record.Revision);
    }

    [Theory]
    [InlineData(EventTypes.CustomerCreated)]
    [InlineData(EventTypes.CustomerUpdated)]
    public async Task CustomerEventsDoNotTouchTheErp(string eventType)
    {
        await CreateHandler().HandleAsync(Message(eventType, new { any = 1 }), CancellationToken.None);
        Assert.Null(await GetFromErpAsync("ORD-1"));
    }
}
