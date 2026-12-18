using Azure.Monitor.OpenTelemetry.Exporter;
using Hub.Common.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Hub.Common.Observability;

public sealed class ObservabilityOptions
{
    public const string SectionName = "Observability";

    /// <summary>Application Insights connection string. Falls back to <c>APPLICATIONINSIGHTS_CONNECTION_STRING</c>.</summary>
    public string? ApplicationInsightsConnectionString { get; set; }

    /// <summary>OTLP endpoint (a local collector, Jaeger, the Aspire dashboard...). Falls back to <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>.</summary>
    public string? OtlpEndpoint { get; set; }

    /// <summary>
    /// Authenticate to Application Insights with the workload identity instead of the instrumentation key (the resource has local
    /// auth disabled; each service identity needs Monitoring Metrics Publisher). Set false only for a development resource with keys.
    /// </summary>
    public bool UseEntraAuthentication { get; set; } = true;

    /// <summary>Fraction of new traces kept (0..1). Child spans follow their parent's decision, so traces are never cut in half.</summary>
    public double SamplingRatio { get; set; } = 1.0;

    public void Validate()
    {
        if (SamplingRatio is < 0 or > 1 || double.IsNaN(SamplingRatio))
        {
            throw new ArgumentOutOfRangeException(nameof(SamplingRatio), SamplingRatio, "Observability:SamplingRatio must be between 0 and 1.");
        }

        if (OtlpEndpoint is { Length: > 0 } endpoint && !Uri.TryCreate(endpoint, UriKind.Absolute, out _))
        {
            throw new ArgumentException("Observability:OtlpEndpoint must be an absolute URL.", nameof(OtlpEndpoint));
        }
    }
}

public static class ObservabilityExtensions
{
    /// <summary>
    /// Traces, metrics and logs through OpenTelemetry (PLAN.md section 19). ASP.NET Core and outgoing HTTP are instrumented, and the
    /// Azure SDK (Service Bus, Cosmos) emits spans that join the same trace, so one request can be followed from the API through the outbox and
    /// the queue to the ERP call. Health probes are left out. Exporters are chosen by configuration: Application Insights and/or OTLP;
    /// with neither, telemetry is collected in process only (cheap) and nothing leaves it.
    /// </summary>
    public static IServiceCollection AddHubObservability(this IServiceCollection services, IConfiguration configuration, string serviceName)
    {
        var options = configuration.GetSection(ObservabilityOptions.SectionName).Get<ObservabilityOptions>() ?? new ObservabilityOptions();
        options.Validate();

        var appInsights = options.ApplicationInsightsConnectionString ?? configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"];
        var otlp = options.OtlpEndpoint ?? configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];

        // The Azure SDKs create spans only when this is on (stable in newer versions, harmless there).
        AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", true);

        var environment = configuration["ASPNETCORE_ENVIRONMENT"] ?? configuration["DOTNET_ENVIRONMENT"] ?? "Production";
        var version = typeof(ObservabilityExtensions).Assembly.GetName().Version?.ToString() ?? "0";

        var otel = services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(serviceName, serviceNamespace: "hub", serviceVersion: version)
                .AddAttributes([new("deployment.environment.name", environment)]))
            .WithTracing(tracing =>
            {
                tracing
                    .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(options.SamplingRatio)))
                    .AddAspNetCoreInstrumentation(o =>
                    {
                        o.Filter = context => !IsProbe(context.Request.Path);
                        o.RecordException = true;
                    })
                    .AddHttpClientInstrumentation(o =>
                    {
                        o.RecordException = true;
                        o.EnrichWithHttpRequestMessage = HubTelemetry.EnrichHttpClientSpan;
                    })
                    .AddSource(HubTelemetry.ActivitySourceName, "Azure.*");
                if (!string.IsNullOrWhiteSpace(otlp))
                {
                    tracing.AddOtlpExporter();
                }
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation()
                    .AddMeter(HubTelemetry.MeterName);
                if (!string.IsNullOrWhiteSpace(otlp))
                {
                    metrics.AddOtlpExporter();
                }
            })
            .WithLogging(
                logging =>
                {
                    if (!string.IsNullOrWhiteSpace(otlp))
                    {
                        logging.AddOtlpExporter();
                    }
                },
                logOptions =>
                {
                    // CorrelationId (and other scope values) travel with every log record.
                    logOptions.IncludeScopes = true;
                    logOptions.IncludeFormattedMessage = true;
                });

        if (!string.IsNullOrWhiteSpace(appInsights))
        {
            otel.UseAzureMonitorExporter(exporter =>
            {
                exporter.ConnectionString = appInsights;
                if (options.UseEntraAuthentication)
                {
                    exporter.Credential = AzureCredentialFactory.Create();
                }
            });
        }

        return services;
    }

    private static bool IsProbe(PathString path) => path.StartsWithSegments("/health");
}
