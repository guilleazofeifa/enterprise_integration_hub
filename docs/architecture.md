# Architecture

The Enterprise Integration Hub receives business events from web users and legacy systems and delivers them reliably to backend systems
(an ERP now; CRM and Inventory later). Decisions are recorded in `docs/adr/`; the original plan is `PLAN.md`.

```mermaid
flowchart LR
  user([User]) --> spa[Angular SPA<br/>Entra ID sign-in]
  spa --> apim[API Management<br/>JWT validation, rate limit, CORS]
  apim --> ingress[AKS ingress]
  subgraph aks[AKS - one identity per service]
    order[Order Service]
    customer[Customer Service]
    query[Query Service]
    integ[Integration Service]
  end
  ingress --> order & customer & query
  order & customer --> cosmos[(Cosmos DB<br/>documents + outbox)]
  query --> cosmos
  order & customer -. outbox relay .-> topics{{Service Bus topics<br/>orders, customers}}
  topics -- auto-forward --> queue{{integration-queue}}
  queue --> integ
  integ --> erp[ERP]
  integ -- idempotency --> cosmos
  integ -- failures --> failures{{integration-failures}}
  failures --> logic[Logic Apps<br/>Teams + email]
  legacy[Legacy file drops] --> blob[(Blob storage)] --> filefn[File Processing Function] --> topics
  erp -. callback .-> cbfn[Callback Function] --> order
  aks & filefn & cbfn -. OpenTelemetry .-> ai[Application Insights] --> mon[Azure Monitor alerts + Grafana]
```

## How a request flows
1. The SPA signs the user in with Entra ID and calls the API through **APIM**, which validates the token and rate-limits.
2. The **Order/Customer service** checks the scope *and* the app role, then writes the entity and its event in **one Cosmos document**
   (Transactional Outbox, ADR-005). Nothing is published inside the request.
3. The **outbox relay** publishes stored events to a Service Bus **topic** and clears them; a failed publish is retried next cycle.
4. Topic subscriptions **auto-forward** to `integration-queue` (Queue Pattern). The **Integration Service** consumes it.
5. The handler is **idempotent** (claim/complete/release in `ProcessedMessages`), so a redelivery cannot duplicate work, and calls the ERP through a
   **resilience pipeline**: timeout, exponential backoff with jitter, circuit breaker (ADR-004).
6. Transient failures are abandoned and redelivered; after 5 attempts, or at once for permanent failures, the message lands in the **dead-letter
   queue** and a notification goes to `integration-failures` (ADR-008).
7. The ERP can answer asynchronously: a signed webhook reaches the **Callback Function** (ADR-006). Legacy CSV files are turned into the same events by the
   **File Processing Function** (Spool Pattern, ADR-007).

## Cross-cutting
- **Security:** Entra ID JWT; policy = scope AND role; managed identities and Workload Identity, no keys (Cosmos, Service Bus and Application
  Insights have local auth disabled); secrets in Key Vault (CSI driver). Access rules: `Hub.Common.Security.RolePolicy`.
- **Correlation:** `X-Correlation-Id` is created at the edge, carried in logs, message properties and spans (`hub.correlation_id`), and returned to the caller.
- **Observability:** OpenTelemetry in every service (ADR-009); alerts and three Grafana dashboards (ADR-010).
- **Infrastructure:** Bicep (`infra/aks`), Helm (`infra/helm`), APIM policy (`infra/apim`), Logic Apps (`infra/logicapps`), dashboards (`infra/grafana`).

## Decisions
| ADR | Decision |
|---|---|
| 001 | .NET and a monorepo |
| 002 | AKS instead of Service Fabric |
| 003 | Integration reliability rules |
| 004 | ERP resilience pipeline |
| 005 | Outbox and idempotency |
| 006 | Callback Function |
| 007 | Spool Pattern |
| 008 | Failure notification (Logic Apps) |
| 009 | OpenTelemetry |
| 010 | Azure Monitor and Grafana |
