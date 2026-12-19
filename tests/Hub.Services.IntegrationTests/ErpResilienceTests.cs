extern alias IntegrationSvc;
extern alias ErpMockSvc;

using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using IntegrationSvc::IntegrationService.Erp;
using IntegrationSvc::IntegrationService.Messaging;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hub.Services.IntegrationTests;

/// <summary>Scripted ERP: returns the next queued outcome (a status code or an exception) and counts calls.</summary>
internal sealed class ScriptedErp : HttpMessageHandler
{
    private readonly Queue<object> _script = new();
    private object _fallback = HttpStatusCode.OK;

    public int Calls { get; private set; }

    public ScriptedErp Then(params object[] outcomes)
    {
        foreach (var outcome in outcomes)
        {
            _script.Enqueue(outcome);
        }

        return this;
    }

    public ScriptedErp Always(object outcome)
    {
        _fallback = outcome;
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        var outcome = _script.Count > 0 ? _script.Dequeue() : _fallback;
        return outcome switch
        {
            Exception e => Task.FromException<HttpResponseMessage>(e),
            HttpStatusCode status => Task.FromResult(new HttpResponseMessage(status)),
            _ => throw new InvalidOperationException("Unsupported scripted outcome."),
        };
    }
}

public class ErpResilienceTests
{
    private static readonly ErpOrderRequest Order = new("CUS-1", "Pending", 10m, DateTimeOffset.UnixEpoch);

    private static ErpResilienceOptions Fast(Action<ErpResilienceOptions>? configure = null)
    {
        var options = new ErpResilienceOptions
        {
            MaxRetryAttempts = 3,
            BaseDelay = TimeSpan.FromMilliseconds(1),
            UseJitter = false,
            AttemptTimeout = TimeSpan.FromSeconds(2),
            MinimumThroughput = 1000, // keep the breaker out of the way unless a test is about it
            SamplingDuration = TimeSpan.FromSeconds(10),
            BreakDuration = TimeSpan.FromMilliseconds(500),
        };
        configure?.Invoke(options);
        return options;
    }

    private static IErpClient CreateClient(ErpResilienceOptions options, HttpMessageHandler primary)
    {
        var services = new ServiceCollection();
        services.AddErpClient("http://erp.test", options);
        services.AddHttpClient(ErpClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => primary);
        return services.BuildServiceProvider().GetRequiredService<IErpClient>();
    }

    private static Task SyncAsync(IErpClient client) => client.SyncOrderAsync("ORD-1", Order, "c", CancellationToken.None);

    [Fact]
    public async Task RetriesTransientFailuresUntilTheErpRecovers()
    {
        var erp = new ScriptedErp().Then(HttpStatusCode.ServiceUnavailable, HttpStatusCode.BadGateway);

        await SyncAsync(CreateClient(Fast(), erp));

        Assert.Equal(3, erp.Calls); // two failures, then the default OK
    }

    [Fact]
    public async Task NetworkErrorsAreRetried()
    {
        var erp = new ScriptedErp().Then(new HttpRequestException("reset"), new HttpRequestException("reset"));

        await SyncAsync(CreateClient(Fast(), erp));

        Assert.Equal(3, erp.Calls);
    }

    [Fact]
    public async Task GivesUpAfterTheConfiguredRetriesAndReportsATransientFailure()
    {
        var erp = new ScriptedErp().Always(HttpStatusCode.ServiceUnavailable);

        await Assert.ThrowsAsync<TransientIntegrationException>(() => SyncAsync(CreateClient(Fast(o => o.MaxRetryAttempts = 2), erp)));

        Assert.Equal(3, erp.Calls); // the first attempt plus two retries
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task AnswersAboutTheRequestAreNotRetriedInProcess(HttpStatusCode status)
    {
        var erp = new ScriptedErp().Always(status);

        await Assert.ThrowsAnyAsync<Exception>(() => SyncAsync(CreateClient(Fast(), erp)));

        Assert.Equal(1, erp.Calls); // message-level rules decide: dead-letter (400) or redeliver later (401/404)
    }

    [Fact]
    public async Task BackoffDoublesBetweenRetries()
    {
        var erp = new ScriptedErp().Always(HttpStatusCode.ServiceUnavailable);
        var options = Fast(o =>
        {
            o.MaxRetryAttempts = 3;
            o.BaseDelay = TimeSpan.FromMilliseconds(100); // 100 + 200 + 400 = 700ms of waiting
        });

        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TransientIntegrationException>(() => SyncAsync(CreateClient(options, erp)));
        watch.Stop();

        Assert.InRange(watch.ElapsedMilliseconds, 600, 5000);
    }

    [Fact]
    public async Task CircuitOpensAfterSustainedFailuresAndFailsFast()
    {
        var erp = new ScriptedErp().Always(HttpStatusCode.ServiceUnavailable);
        var client = CreateClient(Fast(o => { o.MaxRetryAttempts = 1; o.MinimumThroughput = 4; }), erp);

        for (var i = 0; i < 2; i++) // two calls x (attempt + 1 retry) = 4 failures: the breaker opens
        {
            await Assert.ThrowsAsync<TransientIntegrationException>(() => SyncAsync(client));
        }

        var open = await Assert.ThrowsAsync<CircuitOpenException>(() => SyncAsync(client));

        Assert.Equal(TimeSpan.FromMilliseconds(500), open.RetryAfter); // capped at BreakDuration (a fresh opening has all of it left)
        Assert.Equal(4, erp.Calls); // the open circuit never reached the ERP (4 failed attempts, then fail-fast)
    }

    [Fact]
    public async Task AWaitingCallerIsToldWhatIsLeftOfTheBreakNotAWholeNewOne()
    {
        var erp = new ScriptedErp().Always(HttpStatusCode.ServiceUnavailable);
        var client = CreateClient(Fast(o => { o.MaxRetryAttempts = 1; o.MinimumThroughput = 4; o.BreakDuration = TimeSpan.FromSeconds(4); }), erp);
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<TransientIntegrationException>(() => SyncAsync(client));
        }

        var first = await Assert.ThrowsAsync<CircuitOpenException>(() => SyncAsync(client));
        await Task.Delay(1500);
        var later = await Assert.ThrowsAsync<CircuitOpenException>(() => SyncAsync(client));

        Assert.True(first.RetryAfter > TimeSpan.FromSeconds(3), $"first: {first.RetryAfter}");
        Assert.InRange(later.RetryAfter, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)); // about 2.5 s left, never a fresh 4 s
    }

    [Fact]
    public async Task CircuitClosesAgainOnceTheErpRecovers()
    {
        var erp = new ScriptedErp().Always(HttpStatusCode.ServiceUnavailable);
        var client = CreateClient(Fast(o => { o.MaxRetryAttempts = 1; o.MinimumThroughput = 4; }), erp);
        for (var i = 0; i < 2; i++) // two calls x (attempt + 1 retry) = 4 failures: the breaker opens
        {
            await Assert.ThrowsAsync<TransientIntegrationException>(() => SyncAsync(client));
        }

        await Assert.ThrowsAsync<CircuitOpenException>(() => SyncAsync(client));

        erp.Always(HttpStatusCode.OK);
        await Task.Delay(700); // longer than BreakDuration: the next call is the half-open probe

        await SyncAsync(client);
        await SyncAsync(client); // closed again
    }
}

public class ErpResilienceOptionsTests
{
    [Fact]
    public void DefaultsAreValid() => new ErpResilienceOptions().Validate();

    [Theory]
    [InlineData(nameof(ErpResilienceOptions.MaxRetryAttempts), 0)]
    [InlineData(nameof(ErpResilienceOptions.MinimumThroughput), 1)]
    [InlineData(nameof(ErpResilienceOptions.FailureRatio), 0.0)]
    [InlineData(nameof(ErpResilienceOptions.FailureRatio), 1.5)]
    public void RejectsOutOfRangeNumbers(string property, double value)
    {
        var options = new ErpResilienceOptions();
        var info = typeof(ErpResilienceOptions).GetProperty(property)!;
        info.SetValue(options, info.PropertyType == typeof(int) ? (object)(int)value : value);

        Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
    }

    [Theory]
    [InlineData(nameof(ErpResilienceOptions.BreakDuration), "00:00:00")]
    [InlineData(nameof(ErpResilienceOptions.SamplingDuration), "00:00:00.1")]
    [InlineData(nameof(ErpResilienceOptions.AttemptTimeout), "00:00:00")]
    [InlineData(nameof(ErpResilienceOptions.BaseDelay), "-00:00:01")]
    public void RejectsBadDurations(string property, string value)
    {
        var options = new ErpResilienceOptions();
        typeof(ErpResilienceOptions).GetProperty(property)!.SetValue(options, TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
    }

    [Fact]
    public void AddErpClientFailsAtStartupNotOnTheFirstCall() =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddErpClient("http://erp.test", new ErpResilienceOptions { BreakDuration = TimeSpan.Zero }));

    [Fact]
    public void WorstCaseCoversEveryAttemptTimingOutPlusDoubledBackoff()
    {
        var options = new ErpResilienceOptions(); // 5 retries, 10s attempts, 1+2+4+8+16 = 31s backoff, jitter on
        Assert.Equal(TimeSpan.FromSeconds((6 * 10) + (31 * 2)), options.WorstCaseCallDuration);

        options.UseJitter = false;
        Assert.Equal(TimeSpan.FromSeconds((6 * 10) + 31), options.WorstCaseCallDuration);
    }

    [Fact]
    public void TheLockRenewalBudgetGrowsWithTheSettings()
    {
        var defaults = new ErpResilienceOptions().MaxHoldDuration(10);
        var longerBreak = new ErpResilienceOptions { BreakDuration = TimeSpan.FromSeconds(90) }.MaxHoldDuration(10);
        var moreRetries = new ErpResilienceOptions { MaxRetryAttempts = 8 }.MaxHoldDuration(10);

        Assert.True(defaults > TimeSpan.FromMinutes(5), "must outlast the pauses it covers");
        Assert.True(longerBreak > defaults);
        Assert.True(moreRetries > defaults);
        Assert.True(longerBreak >= TimeSpan.FromSeconds(90) * 10, "must cover ten 90s pauses");
    }

    [Fact]
    public void TheHttpClientTimeoutIsDerivedFromThePipelineWorstCase()
    {
        var options = new ErpResilienceOptions { MaxRetryAttempts = 8 }; // over the old fixed 3 minutes
        var services = new ServiceCollection();
        services.AddErpClient("http://erp.test", options);

        var timeout = services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient(ErpClient.HttpClientName).Timeout;

        Assert.True(timeout > options.WorstCaseCallDuration);
        Assert.True(timeout > TimeSpan.FromMinutes(3));
    }
}

public sealed class ErpResilienceAgainstTheMockTests : IDisposable
{
    private readonly WebApplicationFactory<ErpMockSvc::Program> _erpMock = new();

    public void Dispose() => _erpMock.Dispose();

    [Fact]
    public async Task OutageThenRecoveryAgainstTheRealMock()
    {
        var services = new ServiceCollection();
        services.AddErpClient("http://erp.test", new ErpResilienceOptions
        {
            MaxRetryAttempts = 1,
            BaseDelay = TimeSpan.FromMilliseconds(1),
            UseJitter = false,
            MinimumThroughput = 4,
            SamplingDuration = TimeSpan.FromSeconds(10),
            BreakDuration = TimeSpan.FromMilliseconds(500),
        });
        services.AddHttpClient(ErpClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _erpMock.Server.CreateHandler());
        var client = services.BuildServiceProvider().GetRequiredService<IErpClient>();
        var order = new ErpOrderRequest("CUS-1", "Pending", 25m, DateTimeOffset.UnixEpoch);

        using var admin = _erpMock.CreateClient();
        await admin.PutAsJsonAsync("/erp/_faults", new { failureRate = 1, failureStatus = 503 });

        // Failures accumulate until the breaker opens and calls stop reaching the ERP.
        CircuitOpenException? open = null;
        for (var i = 0; i < 10 && open is null; i++)
        {
            try
            {
                await client.SyncOrderAsync("ORD-E2E", order, "c", CancellationToken.None);
            }
            catch (CircuitOpenException e)
            {
                open = e;
            }
            catch (TransientIntegrationException)
            {
                // expected while the failures are being counted
            }
        }

        Assert.NotNull(open);

        await admin.PutAsJsonAsync("/erp/_faults", new { failureRate = 0 });
        await Task.Delay(700);
        await client.SyncOrderAsync("ORD-E2E", order, "c", CancellationToken.None);

        var stored = await admin.GetAsync(new Uri("/erp/orders/ORD-E2E", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
    }
}

public class ProcessingGateTests
{
    [Fact]
    public async Task WaitReturnsImmediatelyWhenNotPaused()
    {
        var gate = new ProcessingGate(TimeProvider.System);
        var watch = Stopwatch.StartNew();
        await gate.WaitAsync(CancellationToken.None);
        Assert.True(watch.ElapsedMilliseconds < 1000);
        Assert.False(gate.IsPaused);
    }

    [Fact]
    public async Task WaitBlocksUntilThePauseEnds()
    {
        var gate = new ProcessingGate(TimeProvider.System);
        gate.PauseFor(TimeSpan.FromMilliseconds(300));
        Assert.True(gate.IsPaused);

        var watch = Stopwatch.StartNew();
        await gate.WaitAsync(CancellationToken.None);

        Assert.True(watch.ElapsedMilliseconds >= 250, $"waited only {watch.ElapsedMilliseconds}ms");
        Assert.False(gate.IsPaused);
    }

    [Fact]
    public async Task ALaterShorterPauseNeverShortensAnExistingOne()
    {
        var gate = new ProcessingGate(TimeProvider.System);
        gate.PauseFor(TimeSpan.FromMilliseconds(300));
        gate.PauseFor(TimeSpan.FromMilliseconds(10));

        var watch = Stopwatch.StartNew();
        await gate.WaitAsync(CancellationToken.None);

        Assert.True(watch.ElapsedMilliseconds >= 250);
    }

    [Fact]
    public async Task WaitHonoursCancellation()
    {
        var gate = new ProcessingGate(TimeProvider.System);
        gate.PauseFor(TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.WaitAsync(cts.Token));
    }

    [Fact]
    public async Task HealthyGateAdmitsEveryoneConcurrently()
    {
        var gate = new ProcessingGate(TimeProvider.System);
        using var a = await gate.EnterAsync(CancellationToken.None);
        using var b = await gate.EnterAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(gate.OnProbation);
    }

    [Fact]
    public async Task AfterAPauseCallersGoOneAtATimeUntilOneSucceeds()
    {
        var gate = new ProcessingGate(TimeProvider.System);
        gate.PauseFor(TimeSpan.FromMilliseconds(50));
        Assert.True(gate.OnProbation);

        using var probe = await gate.EnterAsync(CancellationToken.None); // the single half-open probe
        var other = gate.EnterAsync(CancellationToken.None);
        await Task.Delay(150);
        Assert.False(other.IsCompleted, "a second caller must wait while the probe is in flight");

        gate.MarkHealthy();
        probe.Dispose();

        using var released = await other.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(gate.OnProbation);
    }

    [Fact]
    public async Task AFailedProbePausesAgainAndTheWaitingCallerWaitsItOut()
    {
        var gate = new ProcessingGate(TimeProvider.System);
        gate.PauseFor(TimeSpan.FromMilliseconds(50));

        var probe = await gate.EnterAsync(CancellationToken.None);
        var other = gate.EnterAsync(CancellationToken.None);
        await Task.Delay(100);

        gate.PauseFor(TimeSpan.FromMilliseconds(400)); // the probe failed: the circuit re-opened
        probe.Dispose();

        var watch = Stopwatch.StartNew();
        using var next = await other.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(watch.ElapsedMilliseconds >= 250, $"admitted after only {watch.ElapsedMilliseconds}ms");
    }
}

public class ResilientMessageProcessorTests
{
    private sealed class FakeHandler(Func<int, Exception?> outcome) : IIntegrationHandler
    {
        public int Calls { get; private set; }

        public Task HandleAsync(IntegrationMessage message, CancellationToken ct)
        {
            Calls++;
            return outcome(Calls) is { } e ? Task.FromException(e) : Task.CompletedTask;
        }
    }

    private static readonly IntegrationMessage Message = new("m-1", "OrderCreated", "c", 1, BinaryData.FromString("{}"));

    private static (ResilientMessageProcessor Processor, ProcessingGate Gate) Create(FakeHandler handler)
    {
        var gate = new ProcessingGate(TimeProvider.System);
        return (new ResilientMessageProcessor(handler, gate, NullLogger<ResilientMessageProcessor>.Instance), gate);
    }

    [Fact]
    public async Task HoldsTheMessageThroughACircuitPauseAndThenSucceeds()
    {
        var handler = new FakeHandler(call => call <= 2 ? new CircuitOpenException(TimeSpan.FromMilliseconds(100)) : null);
        var (processor, gate) = Create(handler);

        var watch = Stopwatch.StartNew();
        await processor.ProcessAsync(Message, CancellationToken.None);

        Assert.Equal(3, handler.Calls);
        Assert.True(watch.ElapsedMilliseconds >= 150, "should have waited out two pauses");
        Assert.False(gate.IsPaused);
    }

    [Fact]
    public async Task PausesTheWholeServiceNotJustOneMessage()
    {
        var circuitOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHandler(call =>
        {
            if (call != 1)
            {
                return null;
            }

            circuitOpened.SetResult();
            return new CircuitOpenException(TimeSpan.FromSeconds(1));
        });
        var (processor, gate) = Create(handler);

        var first = processor.ProcessAsync(Message, CancellationToken.None);
        await circuitOpened.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // The handler signals BEFORE it throws; the processor pauses the gate right after. Wait for that instead of assuming it already happened.
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!gate.IsPaused && DateTime.UtcNow < until)
        {
            await Task.Delay(5);
        }

        // Anything else that wants to call the ERP now has to wait at the gate, and the held message is still in flight.
        Assert.True(gate.IsPaused);
        Assert.False(first.IsCompleted);

        await first; // resumes after the pause and succeeds
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task AbandonsAfterTheWaitBudgetIsSpent()
    {
        var handler = new FakeHandler(_ => new CircuitOpenException(TimeSpan.FromMilliseconds(1)));
        var (processor, _) = Create(handler);

        await Assert.ThrowsAsync<CircuitOpenException>(() => processor.ProcessAsync(Message, CancellationToken.None));

        Assert.Equal(ResilientMessageProcessor.CircuitWaitLimit + 1, handler.Calls);
    }

    [Theory]
    [InlineData(typeof(TransientIntegrationException))]
    [InlineData(typeof(PermanentIntegrationException))]
    public async Task OtherFailuresPassStraightThroughWithoutWaiting(Type exceptionType)
    {
        var handler = new FakeHandler(_ => (Exception)Activator.CreateInstance(exceptionType, "boom", null)!);
        var (processor, gate) = Create(handler);

        await Assert.ThrowsAsync(exceptionType, () => processor.ProcessAsync(Message, CancellationToken.None));

        Assert.Equal(1, handler.Calls);
        Assert.False(gate.IsPaused);
    }
}
