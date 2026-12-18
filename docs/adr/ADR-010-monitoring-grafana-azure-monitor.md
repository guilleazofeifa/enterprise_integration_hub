# ADR-010: Azure Monitor alerts and Grafana dashboards

Status: accepted (Sprint 14)

## Context
Sprint 13 produces telemetry (Application Insights, custom `hub.integration.*` metrics). PLAN.md section 19 asks for central monitoring,
alert rules, log aggregation, and three Grafana dashboards: API (latency, error rate, volume), Messaging (queue depth, retries, DLQ) and
Integration (ERP, CRM and Inventory response time).

## Decision
- **Azure Monitor does the alerting, Grafana only shows.** Alerts live in Bicep (`infra/aks/monitoring.bicep`), so they exist without
  anyone opening a dashboard, and go to one action group (email):
  - dead-lettered messages > 0 (severity 2), Service Bus platform metric;
  - active-message backlog above a threshold for 15 minutes (severity 3);
  - API server-error rate (5xx only: 4xx are client errors, e.g. expired tokens) above a percentage over 5 minutes, with a minimum request count so a quiet period cannot trip it; the ERP mock is excluded;
  - ERP p95 latency above a threshold over 15 minutes.
  The failure *escalation* of Sprint 12 stays separate: it reacts to messages that fail, these alerts react to the platform's symptoms.
- **Platform diagnostics to the same workspace** as Application Insights and Container Insights: Service Bus operational logs and metrics, Cosmos
  metrics. Cosmos data-plane logs are left out until a panel or alert uses them (high volume, cost).
- **Azure Managed Grafana is optional** (`monitoring.deployGrafana`, Standard SKU, billed hourly). Its system identity gets Monitoring Reader and
  Log Analytics Reader on the resource group: read only.
- **Dashboards are JSON files in the repo** (`infra/grafana/*.dashboard.json`), imported once; each has a datasource variable plus the
  workspace (and, for messaging, namespace) resource ids as variables, so the same file works in every environment.
- **Queue depth and DLQ come from Service Bus platform metrics; retry count and handling time from the app's own metrics** (`hub.integration.*`).
- **Backend systems are found by a tag, not a host name:** a client sets `HubTelemetry.BackendOption` ("erp") on its request and the HTTP
  instrumentation copies it onto the span as `hub.backend`; the ERP alert and panels filter on it, so a real vendor host name works. CRM and
  Inventory have no clients yet: when they get one it sets its own backend value, and the per-backend panel shows it automatically.

## Consequences
- Drift guards (tests) keep the dashboards' metric names, outcomes and service names in step with the code, and the Service Bus metrics
  in step with the alerts. They cannot check the KQL against real data.
- The alert thresholds are parameters with conservative defaults and need tuning with real traffic.
- Not deployed or run in Azure: the diagnostic categories, alert criteria and Grafana queries are checked statically only.
