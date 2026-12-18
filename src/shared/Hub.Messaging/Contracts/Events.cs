namespace Hub.Messaging.Contracts;

public sealed record OrderEvent(
    string OrderId,
    string CustomerId,
    string Status,
    decimal Amount,
    DateTimeOffset OccurredAt);

public sealed record CustomerEvent(
    string CustomerId,
    string Name,
    string Email,
    DateTimeOffset OccurredAt);

/// <summary>Why an integration message was given up on (kinds of <see cref="IntegrationFailureEvent"/>).</summary>
public static class IntegrationFailureKinds
{
    /// <summary>A permanent failure (invalid payload, unknown event, rejected by the ERP): moved to the dead-letter queue at once.</summary>
    public const string DeadLettered = "DeadLettered";

    /// <summary>The last delivery attempt failed transiently: the broker moves the message to the dead-letter queue.</summary>
    public const string RetriesExhausted = "RetriesExhausted";
}

/// <summary>
/// Published to <c>integration-failures</c> when a message ends in the dead-letter queue, for the Error Notification Logic App
/// (Teams + email). Carries identifiers and a short reason, never the message payload.
/// </summary>
public sealed record IntegrationFailureEvent(
    string FailureId,
    string Kind,
    string EventType,
    string MessageId,
    string? OrderId,
    string Reason,
    int DeliveryCount,
    string CorrelationId,
    DateTimeOffset OccurredAt);

/// <summary>
/// Published to <c>integration-failures</c> when failures keep happening (Escalation Logic App -> operations team).
/// <see cref="FailureCount"/> counts distinct messages, so one poison message retried five times is one failure, not five.
/// </summary>
public sealed record IntegrationEscalationEvent(
    string EscalationId,
    int FailureCount,
    int AttemptCount,
    int WindowSeconds,
    DateTimeOffset FirstFailureAt,
    DateTimeOffset LastFailureAt,
    IReadOnlyList<string> EventTypes,
    string LastReason,
    DateTimeOffset OccurredAt);
