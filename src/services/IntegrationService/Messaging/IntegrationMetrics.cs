using System.Diagnostics;
using System.Diagnostics.Metrics;
using Hub.Common.Observability;
using Hub.Messaging;

namespace IntegrationService.Messaging;

/// <summary>Custom metrics for the Messaging dashboard (retry count, failures, handling time). Tags are low-cardinality on purpose.</summary>
public static class IntegrationMetrics
{
    public const string Completed = "completed";
    public const string Retried = "retried";
    public const string DeadLettered = "dead_lettered";
    public const string Error = "error";

    private static readonly Counter<long> Messages = HubTelemetry.Meter.CreateCounter<long>(
        "hub.integration.messages", unit: "{message}", description: "Handled queue messages by event type and outcome.");

    private static readonly Histogram<double> Duration = HubTelemetry.Meter.CreateHistogram<double>(
        "hub.integration.message.duration", unit: "ms", description: "Time to handle one queue message, including resilience waits.");

    internal static void Record(string eventType, string outcome, TimeSpan elapsed)
    {
        var tags = new TagList { { "event_type", TagFor(eventType) }, { "outcome", outcome } };
        Messages.Add(1, tags);
        Duration.Record(elapsed.TotalMilliseconds, tags);
    }

    private static readonly HashSet<string> KnownEventTypes = new(StringComparer.Ordinal)
    {
        EventTypes.OrderCreated, EventTypes.OrderUpdated, EventTypes.OrderCompleted, EventTypes.OrderFailed,
        EventTypes.CustomerCreated, EventTypes.CustomerUpdated,
    };

    /// <summary>The event type comes from the message, so it is bounded here: anything unknown is "other" (metric series must not grow with input).</summary>
    public static string TagFor(string eventType) => KnownEventTypes.Contains(eventType) ? eventType : "other";
}
