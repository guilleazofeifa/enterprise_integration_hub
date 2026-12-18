using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Hub.Common.Health;

public static class HealthExtensions
{
    /// <summary>
    /// Maps the probe endpoints used by Kubernetes (ADR-002): <c>/health/live</c> (liveness),
    /// <c>/health/ready</c> (readiness) and <c>/health</c> (kept for local use). All anonymous.
    /// Readiness deliberately does not call dependencies yet; it turns into real checks as
    /// Service Bus and the integration targets arrive.
    /// </summary>
    public static IEndpointRouteBuilder MapHubHealth(this IEndpointRouteBuilder app)
    {
        foreach (var path in new[] { "/health", "/health/live", "/health/ready" })
        {
            app.MapGet(path, () => Results.Ok(new { status = "ok" })).AllowAnonymous();
        }

        return app;
    }
}
