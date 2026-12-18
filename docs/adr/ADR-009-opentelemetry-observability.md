# ADR-009: OpenTelemetry for traces, metrics and logs

Status: accepted (Sprint 13)

## Context
PLAN.md section 19 asks for distributed traces, metrics and logs, with Application Insights for technical metrics (requests,
dependencies, exceptions). One business request crosses many hops (API, Cosmos, outbox relay, Service Bus, Integration Service, ERP), and
support needs to follow it by the `X-Correlation-Id` the user already has.

## Decision
- **One shared setup** (`Hub.Common.Observability.AddHubObservability`) called by every service, function and the ERP mock, so all
  telemetry looks the same: `service.name`, `service.namespace=hub`, version and `deployment.environment.name`.
- **Vendor-neutral instrumentation, pluggable export.** ASP.NET Core, outgoing HTTP and runtime metrics via OpenTelemetry; Azure SDK spans
  (Service Bus, Cosmos) join the same trace through W3C trace context carried in the message. Export goes to Application Insights
  (`APPLICATIONINSIGHTS_CONNECTION_STRING`) and/or any OTLP endpoint (`OTEL_EXPORTER_OTLP_ENDPOINT`, e.g. a local collector or Jaeger). With
  neither configured nothing leaves the process, so local runs and tests need no setup.
- **No keys:** the Application Insights resource has `DisableLocalAuth`; services authenticate with their workload identity (role
  Monitoring Metrics Publisher, granted per identity in Bicep).
- **Correlation id on spans:** the correlation middleware tags the request span (`hub.correlation_id`) and the queue consumer tags its span,
  so a ticket's id finds the trace; log records carry it through scopes.
- **Custom metrics are few and low-cardinality** (`hub.integration.messages` by event type and outcome, `hub.integration.message.duration`).
  Ids never become tags. Queue depth and dead-letter counts come from Service Bus platform metrics (Azure Monitor, Sprint 14), not from code.
- **Health probes are not traced**; sampling is a ratio (`Observability:SamplingRatio`, default 1) and parent-based, so a trace is never
  half kept.

## Consequences
- Request volume, latency and error rate (API dashboard) come from the ASP.NET Core metrics; ERP response time from the HTTP client
  metrics per `server.address`; retry counts from the `retried` outcome.
- Logs go to Application Insights only through the OpenTelemetry pipeline; console logging is unchanged.
- Azure Functions export from the isolated worker process only; the Functions host's own telemetry is a separate host setting.
- Not verified against a real Application Insights resource or a collector; checked statically and with in-process tests.

## Review follow-ups (Sprint 13)
- **Who may publish telemetry:** with Entra authentication (the default), every component that gets a connection string needs the
  Monitoring Metrics Publisher role on the Application Insights resource. Bicep grants it to the four AKS services only; the Functions and
  the ERP mock are not deployed by it yet, so whichever sprint deploys them must add their identities to `serviceNames`-style grants (or set
  `Observability__UseEntraAuthentication=false` against a dev resource that allows keys). Without the role, ingestion is rejected and their
  telemetry is silently dropped.
- **Bounded metric tags:** `event_type` is taken from the message, so unknown values are reported as `other`.
- **Handling time** for dead-lettered messages excludes the broker settlement call.
