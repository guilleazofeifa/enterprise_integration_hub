using System.Text.Json;
using System.Threading.Channels;
using Hub.Messaging;
using Hub.Messaging.Contracts;
using Hub.Messaging.Outbox;
using IntegrationService.Messaging;

namespace IntegrationService.Notifications;

public sealed class NotificationOptions
{
    public const string SectionName = "Notifications";

    /// <summary>
    /// Publish failure notifications to <c>integration-failures</c>. Off by default: the topic and the Logic Apps that read it only
    /// exist when <c>logicApps</c> is deployed (infra/aks/main.bicep); switch this on together with that.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Must equal <c>maxDeliveryCount</c> of the integration queue (infra/aks/main.bicep): the last attempt is the one that dead-letters.</summary>
    public int MaxDeliveryCount { get; set; } = 5;

    /// <summary>This many DIFFERENT messages failing within <see cref="EscalationWindow"/> escalate to the operations team.</summary>
    public int EscalationThreshold { get; set; } = 5;

    public TimeSpan EscalationWindow { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>After escalating, stay quiet this long even if failures continue (the team already knows).</summary>
    public TimeSpan EscalationCooldown { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Longest a single notification may take to publish before it is given up on.</summary>
    public TimeSpan PublishTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxDeliveryCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(EscalationThreshold, 2);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(EscalationWindow, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(EscalationCooldown, EscalationWindow);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(PublishTimeout, TimeSpan.Zero);
    }
}

/// <summary>Sliding window over recent failed attempts. Per process: each replica escalates on what it sees itself.</summary>
public sealed class FailureTracker(NotificationOptions options, TimeProvider time)
{
    private readonly Queue<(DateTimeOffset At, string MessageId, string EventType, string Reason)> _failures = new();
    private readonly Lock _gate = new();
    private DateTimeOffset _quietUntil = DateTimeOffset.MinValue;

    /// <returns>An escalation when enough distinct messages failed inside the window and we are outside the cooldown; otherwise null.</returns>
    public IntegrationEscalationEvent? Record(string messageId, string eventType, string reason)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            _failures.Enqueue((now, messageId, eventType, reason));
            while (_failures.Count > 0 && now - _failures.Peek().At > options.EscalationWindow)
            {
                _failures.Dequeue();
            }

            var distinct = _failures.Select(f => f.MessageId).Distinct(StringComparer.Ordinal).Count();
            if (distinct < options.EscalationThreshold || now < _quietUntil)
            {
                return null;
            }

            _quietUntil = now + options.EscalationCooldown;
            return new IntegrationEscalationEvent(
                Guid.NewGuid().ToString("N"),
                distinct,
                _failures.Count,
                (int)Math.Ceiling(options.EscalationWindow.TotalSeconds),
                _failures.Peek().At,
                now,
                [.. _failures.Select(f => f.EventType).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                reason,
                now);
        }
    }
}

/// <summary>
/// Runs notifications off the message-handling path. Publishing can be slow exactly when Service Bus is unhealthy, which is also
/// when failures are likely: it must never keep a message lock, so work is queued (bounded, oldest dropped first) and each item gets a
/// short deadline.
/// </summary>
public sealed partial class NotificationDispatcher(NotificationOptions options, ILogger<NotificationDispatcher> logger) : BackgroundService
{
    private readonly Channel<Func<CancellationToken, Task>> _queue = Channel.CreateBounded<Func<CancellationToken, Task>>(
        new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    /// <summary>Returns at once. Does nothing when notifications are disabled.</summary>
    public void Enqueue(Func<CancellationToken, Task> work)
    {
        if (options.Enabled)
        {
            _queue.Writer.TryWrite(work);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(options.PublishTimeout);
                try
                {
                    await work(deadline.Token);
                }
#pragma warning disable CA1031 // One bad notification must not stop the worker.
                catch (Exception e) when (!stoppingToken.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    LogFailed(e);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down; anything still queued is dropped.
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A failure notification could not be delivered.")]
    private partial void LogFailed(Exception exception);
}

/// <summary>
/// Error Notification and Escalation flows (PLAN.md section 18): tells the humans' Logic Apps when work ends in the dead-letter
/// queue or keeps failing. Notifying is best effort by design: it must never change what happens to the message itself.
/// </summary>
public sealed partial class FailureNotifier(
    IEventPublisher publisher, FailureTracker tracker, NotificationOptions options, TimeProvider time, ILogger<FailureNotifier> logger)
{
    private const int MaxReasonLength = 300;

    /// <summary>A handling attempt failed and will be retried; on the last attempt the broker dead-letters it, which is announced.</summary>
    public async Task OnTransientFailureAsync(IntegrationMessage message, Exception exception, CancellationToken ct)
    {
        var reason = ReasonOf(exception);
        if (message.DeliveryCount >= options.MaxDeliveryCount)
        {
            await PublishFailureAsync(IntegrationFailureKinds.RetriesExhausted, message, reason, ct);
        }

        await EscalateIfNeededAsync(message, reason, ct);
    }

    /// <summary>The message was dead-lettered because retrying cannot help.</summary>
    public async Task OnPermanentFailureAsync(IntegrationMessage message, Exception exception, CancellationToken ct)
    {
        var reason = ReasonOf(exception);
        await PublishFailureAsync(IntegrationFailureKinds.DeadLettered, message, reason, ct);
        await EscalateIfNeededAsync(message, reason, ct);
    }

    private async Task EscalateIfNeededAsync(IntegrationMessage message, string reason, CancellationToken ct)
    {
        if (tracker.Record(message.MessageId, message.EventType, reason) is not { } escalation)
        {
            return;
        }

        await SendAsync(EventTypes.IntegrationEscalated, escalation.EscalationId, escalation, escalation.OccurredAt, ct);
        LogEscalated(escalation.FailureCount, escalation.WindowSeconds);
    }

    private Task PublishFailureAsync(string kind, IntegrationMessage message, string reason, CancellationToken ct) =>
        SendAsync(EventTypes.IntegrationFailed, message.CorrelationId, new IntegrationFailureEvent(
            Guid.NewGuid().ToString("N"), kind, message.EventType, message.MessageId, TryReadOrderId(message), reason,
            message.DeliveryCount, message.CorrelationId, time.GetUtcNow()), time.GetUtcNow(), ct);

    private async Task SendAsync<T>(string eventType, string correlationId, T payload, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            // A stored-style event carries an explicit correlation id: this runs on a background thread with no request to take one from.
            await publisher.PublishStoredAsync(OutboxEvent.Create(Topics.IntegrationFailures, eventType, correlationId, payload, now), ct);
        }
#pragma warning disable CA1031 // A broken notification channel must not affect message handling.
        catch (Exception e) when (e is not OperationCanceledException)
#pragma warning restore CA1031
        {
            LogNotificationFailed(e, eventType);
        }
    }

    /// <summary>Reasons are shown to people in Teams and email: keep them short, single line, and never include payloads.</summary>
    private static string ReasonOf(Exception exception)
    {
        var text = string.Join(' ', exception.Message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return text.Length <= MaxReasonLength ? text : text[..MaxReasonLength] + "...";
    }

    private static string? TryReadOrderId(IntegrationMessage message)
    {
        try
        {
            using var json = JsonDocument.Parse(message.Body.ToMemory());
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("orderId", out var id) && id.ValueKind == JsonValueKind.String
                    ? id.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Escalating to the operations team: {FailureCount} messages failed within {WindowSeconds} seconds.")]
    private partial void LogEscalated(int failureCount, int windowSeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not publish {EventType} to the notification topic.")]
    private partial void LogNotificationFailed(Exception exception, string eventType);
}
