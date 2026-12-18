namespace IntegrationService.Messaging;

/// <summary>
/// Shared pause switch for all concurrent message handlers. When the ERP circuit opens, one handler pauses the gate and every
/// handler waits at it, so the service stops hammering a dependency that is down and, more importantly, stops pulling messages
/// through delivery attempts (5 and they dead-letter) while the outage lasts.
/// <para>
/// After a pause the gate is on probation: handlers go one at a time, mirroring the breaker's single half-open probe, until one
/// succeeds (<see cref="MarkHealthy"/>). Without that, the callers that lose the probe would be rejected by the breaker and each
/// pause the whole service again, even though the ERP had already recovered.
/// </para>
/// </summary>
public sealed class ProcessingGate(TimeProvider time) : IDisposable
{
    private readonly SemaphoreSlim _probe = new(1, 1);
    private long _resumeAtTicks;
    private int _probation;

    public bool IsPaused => Volatile.Read(ref _resumeAtTicks) > time.GetUtcNow().UtcTicks;

    public bool OnProbation => Volatile.Read(ref _probation) == 1;

    /// <summary>Pause until <paramref name="duration"/> from now (never shortens an existing pause) and go on probation.</summary>
    public void PauseFor(TimeSpan duration)
    {
        Volatile.Write(ref _probation, 1);

        var until = time.GetUtcNow().Add(duration).UtcTicks;
        long current;
        do
        {
            current = Volatile.Read(ref _resumeAtTicks);
            if (until <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _resumeAtTicks, until, current) != current);
    }

    public void Dispose() => _probe.Dispose();

    /// <summary>A call went through: the dependency is back, so everyone may proceed concurrently again.</summary>
    public void MarkHealthy() => Volatile.Write(ref _probation, 0);

    public async Task WaitAsync(CancellationToken ct)
    {
        for (;;)
        {
            var remaining = new TimeSpan(Volatile.Read(ref _resumeAtTicks) - time.GetUtcNow().UtcTicks);
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            await Task.Delay(remaining, time, ct);
        }
    }

    /// <summary>
    /// Waits out any pause, then admits the caller: freely when healthy, one at a time while on probation.
    /// Dispose the returned ticket when the call is finished.
    /// </summary>
    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        for (;;)
        {
            await WaitAsync(ct);
            if (!OnProbation)
            {
                return Ticket.None;
            }

            await _probe.WaitAsync(ct);

            // While queued, the previous probe may have succeeded (healthy) or failed (paused again): re-check.
            if (!OnProbation)
            {
                _probe.Release();
                return Ticket.None;
            }

            if (IsPaused)
            {
                _probe.Release();
                continue;
            }

            return new Ticket(_probe);
        }
    }

    private sealed class Ticket(SemaphoreSlim? semaphore) : IDisposable
    {
        public static readonly Ticket None = new(null);

        private SemaphoreSlim? _semaphore = semaphore;

        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }
}
