using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Polly;

namespace IntegrationService.Erp;

/// <summary>Tunable ERP resilience settings (<c>Erp:Resilience</c>). Defaults follow PLAN.md section 16: 1s, 2s, 4s, 8s, 16s.</summary>
public sealed class ErpResilienceOptions
{
    public const string SectionName = "Erp:Resilience";

    // Polly's lower bounds for the breaker windows.
    private static readonly TimeSpan MinimumWindow = TimeSpan.FromMilliseconds(500);

    /// <summary>In-process retries per ERP call (so up to 1 + this many attempts). At least 1.</summary>
    public int MaxRetryAttempts { get; set; } = 5;

    /// <summary>First retry delay; each next one doubles (1s, 2s, 4s, 8s, 16s).</summary>
    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Randomises delays slightly so parallel callers do not retry in lockstep.</summary>
    public bool UseJitter { get; set; } = true;

    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Open the circuit when this share of calls in the sampling window failed...</summary>
    public double FailureRatio { get; set; } = 0.5;

    /// <summary>...provided at least this many calls happened in it.</summary>
    public int MinimumThroughput { get; set; } = 5;

    public TimeSpan SamplingDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long the circuit stays open (calls fail fast) before one probe call is let through.</summary>
    public TimeSpan BreakDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Upper bound for one ERP call through the whole pipeline: every attempt timing out plus all the backoff.</summary>
    public TimeSpan WorstCaseCallDuration
    {
        get
        {
            var backoff = TimeSpan.Zero;
            for (var retry = 0; retry < MaxRetryAttempts; retry++)
            {
                backoff += BaseDelay * Math.Pow(2, retry);
            }

            // Jitter can stretch the delays; allow double.
            return AttemptTimeout * (MaxRetryAttempts + 1) + (UseJitter ? backoff * 2 : backoff);
        }
    }

    /// <summary>
    /// How long a message may legitimately be held: the consumer waits out up to <paramref name="circuitWaitLimit"/> circuit
    /// pauses, retrying the call after each. This is the Service Bus lock-renewal budget, so it must cover it.
    /// </summary>
    public TimeSpan MaxHoldDuration(int circuitWaitLimit) =>
        (BreakDuration + WorstCaseCallDuration) * (circuitWaitLimit + 1) + TimeSpan.FromMinutes(1);

    /// <summary>Fails clearly at startup instead of with Polly's opaque "options are invalid" on the first ERP call.</summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRetryAttempts, 1, nameof(MaxRetryAttempts));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(BaseDelay, TimeSpan.Zero, nameof(BaseDelay));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(AttemptTimeout, TimeSpan.Zero, nameof(AttemptTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThan(MinimumThroughput, 2, nameof(MinimumThroughput));
        ArgumentOutOfRangeException.ThrowIfLessThan(SamplingDuration, MinimumWindow, nameof(SamplingDuration));
        ArgumentOutOfRangeException.ThrowIfLessThan(BreakDuration, MinimumWindow, nameof(BreakDuration));
        if (FailureRatio is <= 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(FailureRatio), FailureRatio, "FailureRatio must be in (0, 1].");
        }
    }
}

public static class ErpServiceCollectionExtensions
{
    /// <summary>
    /// Registers the ERP client: retry with exponential backoff (outer), circuit breaker, per-attempt timeout (inner).
    /// Only infrastructure failures (5xx, 408, 429, network errors, timeouts) are retried in-process: 4xx answers go
    /// straight to the message-level rules in <see cref="ErpClient"/> (retry later vs dead-letter).
    /// </summary>
    public static IServiceCollection AddErpClient(this IServiceCollection services, string baseUrl, ErpResilienceOptions options)
    {
        options.Validate();

        var circuit = new ErpCircuitState(TimeProvider.System);
        services.AddSingleton(circuit);

        services.AddHttpClient(ErpClient.HttpClientName, client =>
            {
                // Trailing slash so a path prefix (https://gw/erp/v1/) is preserved when requests use relative paths.
                client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/", UriKind.Absolute);

                // The pipeline owns timing (per-attempt timeout, backoff); this is only a safety net derived from its worst case.
                client.Timeout = options.WorstCaseCallDuration + TimeSpan.FromSeconds(30);
            })
            .AddResilienceHandler("erp", pipeline =>
            {
                pipeline.AddRetry(new HttpRetryStrategyOptions
                {
                    MaxRetryAttempts = options.MaxRetryAttempts,
                    BackoffType = DelayBackoffType.Exponential,
                    Delay = options.BaseDelay,
                    UseJitter = options.UseJitter,
                });

                pipeline.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
                {
                    FailureRatio = options.FailureRatio,
                    MinimumThroughput = options.MinimumThroughput,
                    SamplingDuration = options.SamplingDuration,
                    BreakDuration = options.BreakDuration,
                    OnOpened = args =>
                    {
                        circuit.Opened(args.BreakDuration);
                        return default;
                    },
                });

                pipeline.AddTimeout(new HttpTimeoutStrategyOptions { Timeout = options.AttemptTimeout });
            });

        services.TryAddSingleton(options);
        services.AddSingleton<IErpClient, ErpClient>();
        return services;
    }
}

/// <summary>
/// When the ERP circuit breaker will let its next probe through. Polly's rejection does not say how much of the break is left, so the
/// breaker reports into this when it opens; waiting callers then pause for the time that is really left.
/// </summary>
public sealed class ErpCircuitState(TimeProvider time)
{
    private long _probeAtTicks;

    public void Opened(TimeSpan breakDuration) => Volatile.Write(ref _probeAtTicks, time.GetUtcNow().Add(breakDuration).UtcTicks);

    /// <summary>Time until the probe, or null when no opening was seen.</summary>
    public TimeSpan? Remaining
    {
        get
        {
            var at = Volatile.Read(ref _probeAtTicks);
            return at == 0 ? null : new TimeSpan(Math.Max(0, at - time.GetUtcNow().UtcTicks));
        }
    }
}
