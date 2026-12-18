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
        new(new ErpClient(new SingleClientFactory(_erpMock.CreateClient()), new ErpResilienceOptions()), new ProcessingGate(TimeProvider.System), NullLogger<ErpIntegrationHandler>.Instance);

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

public class IdempotentIntegrationHandlerTests
{
    private sealed class CountingHandler : IIntegrationHandler
    {
        private int _calls;

        public int Calls => _calls;

        public bool Fail { get; set; }

        /// <summary>When set, the handler waits here so a test can send a second copy while the first is in flight.</summary>
        public TaskCompletionSource? Gate { get; set; }

        public async Task HandleAsync(IntegrationMessage message, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            if (Gate is not null)
            {
                await Gate.Task;
            }

            if (Fail)
            {
                throw new TransientIntegrationException("erp down");
            }
        }
    }

    private static IntegrationMessage Message(string id) => new(id, "OrderCreated", "c", 1, BinaryData.FromString("{}"));

    private static (IdempotentIntegrationHandler Handler, CountingHandler Inner, InMemoryProcessedMessageStore Store) Create()
    {
        var inner = new CountingHandler();
        var store = new InMemoryProcessedMessageStore();
        return (new IdempotentIntegrationHandler(inner, store, NullLogger<IdempotentIntegrationHandler>.Instance), inner, store);
    }

    [Fact]
    public async Task ADuplicateMessageIdIsHandledOnce()
    {
        var (handler, inner, _) = Create();

        await handler.HandleAsync(Message("m-1"), CancellationToken.None);
        await handler.HandleAsync(Message("m-1"), CancellationToken.None);

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task DifferentMessagesAreAllHandled()
    {
        var (handler, inner, _) = Create();

        await handler.HandleAsync(Message("m-1"), CancellationToken.None);
        await handler.HandleAsync(Message("m-2"), CancellationToken.None);

        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task AFailedMessageReleasesItsClaimSoTheRedeliveryIsHandled()
    {
        var (handler, inner, store) = Create();
        inner.Fail = true;

        await Assert.ThrowsAsync<TransientIntegrationException>(() => handler.HandleAsync(Message("m-1"), CancellationToken.None));

        inner.Fail = false;
        await handler.HandleAsync(Message("m-1"), CancellationToken.None);

        Assert.Equal(2, inner.Calls);
        Assert.Equal(ClaimResult.Completed, await store.TryClaimAsync("m-1", CancellationToken.None));
    }

    [Fact]
    public async Task ASimultaneousDuplicateDoesNotReachTheErpAndIsRetriedLater()
    {
        var (handler, inner, _) = Create();
        inner.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = handler.HandleAsync(Message("m-1"), CancellationToken.None);

        // Same id while the first is still being handled (second relay, or redelivery after a lock expiry).
        await Assert.ThrowsAsync<TransientIntegrationException>(() => handler.HandleAsync(Message("m-1"), CancellationToken.None));
        Assert.Equal(1, inner.Calls);

        inner.Gate.SetResult();
        await first;
        await handler.HandleAsync(Message("m-1"), CancellationToken.None); // the retry now sees it completed and skips
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task OnlyOneOfManyConcurrentClaimsWins()
    {
        var store = new InMemoryProcessedMessageStore();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => store.TryClaimAsync("m-1", CancellationToken.None)));

        Assert.Equal(1, results.Count(r => r == ClaimResult.Claimed));
        Assert.All(results.Where(r => r != ClaimResult.Claimed), r => Assert.Equal(ClaimResult.InProgress, r));
    }

    [Fact]
    public async Task ReplayedOutboxEventsDoNotTouchTheErpTwice()
    {
        // The relay republishes with the same message id after a crash: the ERP must see one write.
        using var erpMock = new WebApplicationFactory<ErpMockSvc::Program>();
        var erp = new ErpClient(new SingleClientFactory(erpMock.CreateClient()), new ErpResilienceOptions());
        var inner = new ErpIntegrationHandler(erp, new ProcessingGate(TimeProvider.System), NullLogger<ErpIntegrationHandler>.Instance);
        var handler = new IdempotentIntegrationHandler(inner, new InMemoryProcessedMessageStore(), NullLogger<IdempotentIntegrationHandler>.Instance);
        var body = BinaryData.FromObjectAsJson(new OrderEvent("ORD-1", "CUS-1", "Pending", 5m, DateTimeOffset.UnixEpoch), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var message = new IntegrationMessage("outbox-1", EventTypes.OrderCreated, "c", 1, body);

        await handler.HandleAsync(message, CancellationToken.None);
        await handler.HandleAsync(message, CancellationToken.None);

        using var admin = erpMock.CreateClient();
        var stored = await admin.GetFromJsonAsync<MockRecord>("/erp/orders/ORD-1");
        Assert.Equal(1, stored!.Revision);
    }
}

public class HardeningTests
{
    private sealed class FlakyStore(int completeFailures) : IProcessedMessageStore
    {
        private readonly InMemoryProcessedMessageStore _inner = new();
        private int _failures = completeFailures;

        public int CompleteCalls { get; private set; }

        public Task<ClaimResult> TryClaimAsync(string messageId, CancellationToken ct) => _inner.TryClaimAsync(messageId, ct);

        public Task ReleaseAsync(string messageId, CancellationToken ct) => _inner.ReleaseAsync(messageId, ct);

        public Task CompleteAsync(string messageId, CancellationToken ct)
        {
            CompleteCalls++;
            if (_failures-- > 0)
            {
                throw new InvalidOperationException("cosmos 429");
            }

            return _inner.CompleteAsync(messageId, ct);
        }
    }

    private sealed class OkHandler : IIntegrationHandler
    {
        public int Calls { get; private set; }

        public Task HandleAsync(IntegrationMessage message, CancellationToken ct)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private static IntegrationMessage Message(string id = "m-1") => new(id, "OrderCreated", "c", 1, BinaryData.FromString("{}"));

    [Fact]
    public async Task ABriefStoreFailureAfterTheWorkIsRetriedAndTheMessageStillSucceeds()
    {
        var store = new FlakyStore(completeFailures: 2);
        var inner = new OkHandler();
        var handler = new IdempotentIntegrationHandler(inner, store, NullLogger<IdempotentIntegrationHandler>.Instance);

        await handler.HandleAsync(Message(), CancellationToken.None);
        await handler.HandleAsync(Message(), CancellationToken.None); // now a recorded duplicate

        Assert.Equal(1, inner.Calls);
        Assert.Equal(3, store.CompleteCalls);
    }

    [Fact]
    public async Task AStoreThatStaysDownNeverFailsAMessageThatWasAlreadyHandled()
    {
        var store = new FlakyStore(completeFailures: 100);
        var inner = new OkHandler();
        var handler = new IdempotentIntegrationHandler(inner, store, NullLogger<IdempotentIntegrationHandler>.Instance);

        await handler.HandleAsync(Message(), CancellationToken.None); // must not throw: the ERP already has the order

        Assert.Equal(1, inner.Calls);
        Assert.Equal(3, store.CompleteCalls);
    }

    [Fact]
    public void TheClaimLeaseAlwaysOutlastsTheLongestAHandlerCanBeHeld()
    {
        foreach (var options in new[]
        {
            new ErpResilienceOptions(),
            new ErpResilienceOptions { BreakDuration = TimeSpan.FromMinutes(5) },
            new ErpResilienceOptions { AttemptTimeout = TimeSpan.FromMinutes(2), MaxRetryAttempts = 6 },
        })
        {
            var lease = CosmosProcessedMessageStore.ClaimLeaseFor(options);

            Assert.True(lease >= CosmosProcessedMessageStore.MinimumClaimLease);
            Assert.True(lease > options.MaxHoldDuration(ResilientMessageProcessor.CircuitWaitLimit) + options.WorstCaseCallDuration * IntegrationQueueConsumer.MaxConcurrentCalls);
        }
    }

    private sealed class ScriptedErpClient(Exception? failure) : IErpClient
    {
        public Task SyncOrderAsync(string orderId, ErpOrderRequest request, string correlationId, CancellationToken ct) =>
            failure is null ? Task.CompletedTask : Task.FromException(failure);
    }

    private static IntegrationMessage Order() => new(
        "m-1", "OrderCreated", "c", 1,
        BinaryData.FromString("""{"orderId":"ORD-1","customerId":"CUS-1","status":"Pending","amount":10,"occurredAt":"2026-01-01T00:00:00+00:00"}"""));

    private static async Task<bool> ProbationAfterAsync(Exception? erpFailure, IntegrationMessage message, bool viaIdempotentDuplicate = false)
    {
        var gate = new ProcessingGate(TimeProvider.System);
        gate.PauseFor(TimeSpan.FromMilliseconds(1));
        IIntegrationHandler handler = new ErpIntegrationHandler(new ScriptedErpClient(erpFailure), gate, NullLogger<ErpIntegrationHandler>.Instance);
        if (viaIdempotentDuplicate)
        {
            var store = new InMemoryProcessedMessageStore();
            await store.TryClaimAsync(message.MessageId, CancellationToken.None);
            await store.CompleteAsync(message.MessageId, CancellationToken.None); // already handled earlier
            handler = new IdempotentIntegrationHandler(handler, store, NullLogger<IdempotentIntegrationHandler>.Instance);
        }

        try
        {
            await handler.HandleAsync(message, CancellationToken.None);
        }
        catch (Exception e) when (e is PermanentIntegrationException or TransientIntegrationException)
        {
            // expected for the failure cases
        }

        return gate.OnProbation;
    }

    [Fact]
    public async Task AnErpCallThatSucceedsEndsProbation() =>
        Assert.False(await ProbationAfterAsync(null, Order()));

    [Fact]
    public async Task AnErpAnswerThatRejectsTheOrderStillProvesTheErpIsUp() =>
        Assert.False(await ProbationAfterAsync(new PermanentIntegrationException("rejected"), Order()));

    [Fact]
    public async Task AnErpFailureDoesNotEndProbation() =>
        Assert.True(await ProbationAfterAsync(new TransientIntegrationException("503"), Order()));

    [Fact]
    public async Task ADuplicateThatNeverReachesTheErpDoesNotEndProbation() =>
        Assert.True(await ProbationAfterAsync(null, Order(), viaIdempotentDuplicate: true));

    [Fact]
    public async Task AMessageRejectedBeforeTheErpIsCalledDoesNotEndProbation() =>
        Assert.True(await ProbationAfterAsync(null, new IntegrationMessage("m-2", "OrderCreated", "c", 1, BinaryData.FromString("not json"))));
}
