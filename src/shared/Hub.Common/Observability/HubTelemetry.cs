using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Http;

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

    /// <summary>Tag naming the backend system an outgoing call goes to (<c>erp</c>, later <c>crm</c>, <c>inventory</c>): dashboards and alerts filter on it, not on host names.</summary>
    public const string BackendTag = "hub.backend";

    /// <summary>Set on an <see cref="HttpRequestMessage"/> by the client that sends it; copied onto the call's span by <see cref="EnrichHttpClientSpan"/>.</summary>
    public static readonly HttpRequestOptionsKey<string> BackendOption = new(BackendTag);

    public static void EnrichHttpClientSpan(Activity activity, HttpRequestMessage request)
    {
        if (request.Options.TryGetValue(BackendOption, out var backend))
        {
            activity.SetTag(BackendTag, backend);
        }
    }
}
