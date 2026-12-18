using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Hub.Common.Observability;

/// <summary>
/// The hub's own telemetry (PLAN.md section 19). One <see cref="ActivitySource"/> for custom spans and one <see cref="Meter"/> for
/// custom metrics; both are registered by <see cref="ObservabilityExtensions.AddHubObservability"/>. Instrument names follow
/// <c>hub.&lt;area&gt;.&lt;thing&gt;</c> and tags are low-cardinality (event type, outcome), never ids.
/// </summary>
public static class HubTelemetry
{
    public const string ActivitySourceName = "Hub";
    public const string MeterName = "Hub";

    public static readonly ActivitySource Source = new(ActivitySourceName);

    public static readonly Meter Meter = new(MeterName);

    /// <summary>Tag carrying <c>X-Correlation-Id</c> on spans, so a support ticket's id finds the trace.</summary>
    public const string CorrelationTag = "hub.correlation_id";
}
