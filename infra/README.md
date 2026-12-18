# Infrastructure (Sprint 5, ADR-002)

```text
infra/
  docker/Dockerfile        one multi-stage Dockerfile for every .NET service
  aks/main.bicep           ACR, AKS, Key Vault, Cosmos DB, per-service managed identities
  aks/apim-backend.bicep   AKS ingress as an APIM backend + the Hub JWT policy
  helm/hub-service/        shared chart (Deployment, Service, HPA, PDB, Ingress, SecretProviderClass)
  helm/values/             per-service values + environment values (dev.yaml)
  apim/policies/           APIM policy (JWT validation, rate limit, correlation id)
  entra/                   Entra app registration script
```

## How it fits together

- **Images**: `infra/docker/Dockerfile` publishes any service project; the container listens on 8080 as the
  non-root `app` user and runs fine with a read-only root filesystem.
- **No secrets in pods**: each service has its own user-assigned managed identity, federated to the Kubernetes
  service account `system:serviceaccount:<namespace>:<service>`. Cosmos DB has account keys disabled; the
  services authenticate with Entra (`Cosmos__Endpoint`) and get only the data-plane role they need
  (Order: `Orders` contributor, Customer: `Customers` contributor, Query: database reader).
- **Provisioned, not created at runtime**: the Cosmos database and the containers from PLAN.md section 10 (minus `OutboxMessages`, see ADR-005)
  are created by Bicep, so the pods run with `Cosmos__CreateResources=false`.
- **Key Vault**: the Secrets Store CSI driver mounts secrets as files (`keyVault.enabled` in the chart); the
  Integration Service identity has `Key Vault Secrets User`. Nothing uses it until Sprint 7.
- **Naming contract**: the Helm release name must equal the service name in `serviceNames` in `main.bicep`
  (`order-service`, `customer-service`, `query-service`, `integration-service`): it is the service account
  name the federated credential trusts.
- **Probes**: `/health/live` and `/health/ready`.

## Messaging (Sprint 6)

```text
Order Service    --OrderCreated/Updated/Completed/Failed--> orders-topic    --\
                                                                              subscription "integration" (auto-forward)
Customer Service --CustomerCreated/Updated---------------> customers-topic --/            |
                                                                                          v
                                                          integration-queue  --> Integration Service
                                                          (max 5 deliveries, then integration-queue/$deadletterqueue)
                                                          retry-queue (reserved for Triggered Retry, Sprints 8/10)
```

- **Auth**: Service Bus local (SAS) auth is disabled. Services use `ServiceBus__FullyQualifiedNamespace` with Workload
  ID. Order/Customer have *Data Sender* on their own topic only; Integration has *Data Receiver* on its queue only.
- **Local dev**: with no `ServiceBus` configuration, publishers log and drop events (`NoOpEventPublisher`) and the
  Integration Service starts without consuming. For a real broker set `ServiceBus:ConnectionString`
  (user-secrets / env var, never committed).
- **Message contract**: JSON body; `MessageId` unique per publish, `Subject`/`eventType` = event type,
  `CorrelationId` = the request's `X-Correlation-Id` (generated if absent or malformed, echoed on every response).
- **Outbox (Sprint 9)**: Order/Customer write their events into the entity document (`pendingEvents`) in the same
  Cosmos write; a background relay publishes them (`MessageId` = event id) and then clears them. Delivery is
  at-least-once, so the Integration Service records handled message ids in `ProcessedMessages` (15-day TTL) and
  skips duplicates. See `docs/adr/ADR-005-outbox-and-idempotency.md`.

## Integration Service and ERP Mock (Sprint 7)

```text
integration-queue --> Integration Service --PUT /erp/orders/{id}  (X-Correlation-Id)--> ERP (mock in dev)
                         |
                         +-- transient failure (any non-success except the below, timeout, unreachable) -> abandon -> redelivered,
                         |                                                              dead-lettered after 5 tries
                         +-- permanent failure (ERP 400/413/415/422, invalid payload, unknown event type) -> dead-lettered immediately
```

- **Idempotent and order-safe**: order events are mirrored with `PUT /erp/orders/{orderId}` carrying `occurredAt`; the ERP ignores writes older than the state it holds, so a redelivered or out-of-order event can never roll an order back. Redelivery and replays
  change nothing (the mock only bumps its revision when the payload actually changes).
- **Retry vs dead-letter**: only "this request is wrong" answers (400, 413, 415, 422) are permanent. 401/403/404/409/423 and every
  5xx are retried, so a credential or routing problem upstream does not dead-letter the queue in bulk.
- `Erp:BaseUrl` may carry a path prefix (`https://gw/erp/v1/`); it is preserved.
- **Customer events** are consumed and skipped: the CRM adapter has no sprint yet.
- **ERP Mock** (`src/mocks/ErpMock`, release `erp-mock`): in-memory orders plus fault injection for the resilience
  sprints: `PUT /erp/_faults {"failureRate":0.5,"latencyMs":200,"failureStatus":503}` (`GET` reads it back; the
  `Faults` configuration section sets the initial value). It has no authentication: keep it ClusterIP-only and out of production.
- **Configuration**: `Erp:BaseUrl` selects the ERP adapter; without it the Integration Service only logs events.
  Locally the development settings point at the mock on `http://localhost:5049`.
- **Resilience (Sprint 8)**: the `erp` HttpClient has retry with exponential backoff (1, 2, 4, 8, 16s + jitter) for 5xx/408/429/network errors, a circuit breaker (50% failures over 30s, open 30s) and a 10s attempt timeout. While the circuit is open the consumer pauses and holds messages instead of abandoning them, so an ERP outage does not burn delivery attempts; after the pause handlers probe one at a time until the ERP answers. Settings are validated at startup; lock renewal and client timeout are derived from them. Tune under `Erp:Resilience`; see `docs/adr/ADR-004-erp-resilience-pipeline.md`. To try it: `PUT /erp/_faults {"failureRate":1}` on the mock, then back to 0.
- The reasoning behind the retry/dead-letter rules and the ordering guard is in `docs/adr/ADR-003-integration-reliability-rules.md`.

## Deploy (dev)

```powershell
$rg = 'rg-hub-dev'
az group create -n $rg -l westeurope
az deployment group create -g $rg -f infra/aks/main.bicep -p infra/aks/main.dev.bicepparam `
  -p clusterAdminPrincipalId=$(az ad signed-in-user show --query id -o tsv) `
  --query properties.outputs > outputs.json   # do not commit

$acr = (Get-Content outputs.json | ConvertFrom-Json).acrName.value

# Build and push images (from the repository root).
foreach ($s in 'Order','Customer','Query','Integration') {
  az acr build -r $acr -t "hub/$($s.ToLower())-service:dev" -f infra/docker/Dockerfile `
    --build-arg PROJECT=src/services/${s}Service .
}

az aks get-credentials -g $rg -n aks-hub-dev
kubelogin convert-kubeconfig -l azurecli
kubectl create namespace hub

# One release per service. Release name == service name; clientId comes from identityClientIds.
$ids = (Get-Content outputs.json | ConvertFrom-Json).identityClientIds.value
foreach ($svc in 'order-service','customer-service','query-service','integration-service') {
  helm upgrade --install $svc infra/helm/hub-service -n hub `
    -f infra/helm/values/dev.yaml -f infra/helm/values/$svc.yaml `
    --set global.imageRegistry=$(az acr show -n $acr --query loginServer -o tsv) `
    --set global.serviceBusNamespace=$((Get-Content outputs.json | ConvertFrom-Json).serviceBusNamespace.value) `
    --set global.cosmosEndpoint=$((Get-Content outputs.json | ConvertFrom-Json).cosmosEndpoint.value) `
    --set image.tag=dev --set serviceAccount.clientId=$($ids.$svc)
}
```

Dev/QA only: the ERP mock (the Integration Service points at `http://erp-mock`; use `-n hub` and no `serviceAccount.clientId`).

```powershell
az acr build -r $acr -t hub/erp-mock:dev -f infra/docker/Dockerfile --build-arg PROJECT=src/mocks/ErpMock .
helm upgrade --install erp-mock infra/helm/hub-service -n hub `
  -f infra/helm/values/dev.yaml -f infra/helm/values/erp-mock.yaml `
  --set global.imageRegistry=$(az acr show -n $acr --query loginServer -o tsv) --set image.tag=dev
```

`values/dev.yaml` deliberately omits the registry and Cosmos endpoint (they carry a generated suffix); pass them with `--set` from the
`acrLoginServer` / `cosmosEndpoint` deployment outputs (add `--set global.cosmosEndpoint=<cosmosEndpoint>` to the `helm` command above).

## Validate locally

```bash
helm lint infra/helm/hub-service -f infra/helm/values/dev.yaml -f infra/helm/values/order-service.yaml --set serviceAccount.clientId=x --set global.imageRegistry=r.example --set global.cosmosEndpoint=https://c.example
helm template order-service infra/helm/hub-service -f infra/helm/values/dev.yaml -f infra/helm/values/order-service.yaml --set serviceAccount.clientId=x --set global.imageRegistry=r.example --set global.cosmosEndpoint=https://c.example
docker build -f infra/docker/Dockerfile --build-arg PROJECT=src/services/OrderService -t hub/order-service:dev .
```

## Validation status

`main.bicep`, `apim-backend.bicep` and `main.dev.bicepparam` compile with no errors or linter warnings
(checked with the Bicep language server shipped in the VS Code Bicep extension, v0.50.24). That covers
syntax, types and API-version schemas, not Azure-side rules (quotas, name availability, role assignment
permissions), so run `az deployment group what-if` before the first real deployment. The Helm chart and the
Docker image were tested locally (see above).

## APIM

After the ingress has a public address, register it as the backend and apply the policy:

```powershell
az deployment group create -g <apim-rg> -f infra/aks/apim-backend.bicep -p apimName=<apim> `
  ingressBaseUrl=https://<ingress-host> entraTenantId=<tenant> entraApiAudience=<eih-api-client-id> spaOrigin=https://<spa-host>
```

## File Processing Function (Sprint 11)
`src/functions/FileProcessingFunction` implements the Spool Pattern (ADR-007): CSV files dropped in the `incoming` container become
order events on `integration-queue`; results and the archived original go to `outgoing`.
- Settings: `IncomingStorage__serviceUri` (managed identity) or `IncomingStorage` (connection string, Azurite) for the trigger
  and the store, `ServiceBus__FullyQualifiedNamespace` (or `ServiceBus__ConnectionString` locally), optional `Spool__MaxRows`,
  `Spool__MaxFileBytes`. Example: `local.settings.json.example`.
- Access: Storage Blob Data Owner on the storage account (read/delete `incoming`, write `outgoing`), Azure Service Bus Data Sender
  on `integration-queue`.
- Local test: `docker run -p 10000:10000 mcr.microsoft.com/azure-storage/azurite azurite-blob --blobHost 0.0.0.0`, then
  `AZURITE_CONNECTION=UseDevelopmentStorage=true dotnet test` runs the Blob Storage test against it.
## Callback Function (Sprint 10)
`src/functions/CallbackFunction` receives signed ERP webhooks and forwards them to the Order Service (ADR-006).
- Settings: `Callback__SigningSecret` (>= 32 chars, Key Vault reference in Azure), optional `Callback__PreviousSigningSecret`
  during rotation, `OrderService__BaseUrl`, `OrderService__Audience` (the EIH API identifier URI, e.g. `api://...`).
  See `local.settings.json.example`; the real `local.settings.json` is git-ignored.
- Access: the function authenticates to the Order Service with its managed identity, which needs the `Operator` app role of the
  EIH API (`appRoleAssignmentRequired` is on). With the Azure CLI, assign it to the identity's service principal via
  `POST /servicePrincipals/{apiSpId}/appRoleAssignedTo` (same call `setup-entra.ps1` uses for the signed-in user).
- Local test: run the ERP mock with `Callback__Url` and `Callback__SigningSecret`, then
  `POST /erp/orders/{id}/callback {"status":"Completed"}`.
- Not yet provisioned in Bicep.

## Failure notification and escalation (Sprint 12)
Dead-lettered integration messages and failure bursts are announced on the `integration-failures` topic and picked up by two Logic
Apps (Teams + email). See ADR-008. Deployed by `main.bicep` when the `logicApps` parameter is set (all three members required).
1. Create an incoming webhook in the operations Teams channel (Workflows > "Post to a channel when a webhook request is received")
   and store its URL in Key Vault; pass it as `logicApps.teamsWebhookUrl` (use a `getSecret` reference in the `.bicepparam`, never plain text).
2. Set `param logicApps = { teamsWebhookUrl: ..., notificationEmail: ..., escalationEmail: ... }` in the `.bicepparam` and deploy. Then set
   `Notifications__Enabled=true` on the Integration Service (it is off by default: without the topic there is nothing to publish to).
3. **Manual, once:** authorize the Office 365 connection (Portal > API Connections > `office365-...` > Edit API connection >
   Authorize > Save). Until then the email actions fail; the Teams post still works (the two actions run in parallel).
4. Smoke test: send a message to topic `integration-failures` with application property `eventType = IntegrationFailed` and a body
   shaped like `IntegrationFailureEvent` (camelCase JSON); check Teams, email and the run history of
   `logic-<prefix>-<env>-error-notification`. Use `IntegrationEscalated` + `IntegrationEscalationEvent` for the escalation flow.
- Tuning without redeploying the workflows: `Notifications__EscalationThreshold` (distinct messages), `__EscalationWindow`, `__EscalationCooldown`,
  `__MaxDeliveryCount` (must equal the queue's `maxDeliveryCount`, 5) on the Integration Service.
- The Integration Service identity gets Data Sender on the topic; each Logic App identity gets Data Receiver on its own subscription.

## Observability (Sprint 13)
See ADR-009. Every service exports traces, metrics and logs with OpenTelemetry.
- **Azure:** `main.bicep` creates a workspace-based Application Insights (`appInsightsConnectionString` output, key auth disabled) and grants
  each service identity Monitoring Metrics Publisher. Pass the output to Helm: `--set global.appInsightsConnectionString=<value>`.
- **Locally:** set `OTEL_EXPORTER_OTLP_ENDPOINT` (for example the .NET Aspire dashboard or Jaeger on `http://localhost:4317`), or
  `Observability__ApplicationInsightsConnectionString` together with `Observability__UseEntraAuthentication=false` for a dev resource that
  still allows keys. With neither set nothing is exported.
- **Find one request:** search traces for the `hub.correlation_id` tag (the `X-Correlation-Id` the caller got back).
- **Tuning:** `Observability__SamplingRatio` (0..1, default 1).

## Monitoring and dashboards (Sprint 14)
See ADR-010. Set `param monitoring = { alertEmail: '...', deployGrafana: true }` in the `.bicepparam` (omit it to deploy none of this).
- **Alerts** (action group by email): dead-lettered messages, message backlog, API 5xx rate, ERP p95 latency (ERP calls are found by the `hub.backend` tag). Thresholds are parameters of
  `monitoring.bicep`.
- **Dashboards:** with `deployGrafana`, the `grafanaEndpoint` output is the Managed Grafana URL (grant yourself Grafana Admin on it). In
  Grafana choose Dashboards > New > Import and upload each file of `infra/grafana/` (`api`, `messaging`, `integration`). Set the
  variables: `workspace` = the Log Analytics workspace resource id (`law-<prefix>-<env>`), and for Messaging `servicebus` = the Service Bus
  namespace resource id. The Azure Monitor data source of a Managed Grafana exists out of the box.
- **Dead-letter runbook:** an alert means messages are in a DLQ. Inspect them (Service Bus Explorer in the portal), fix the cause, then
  replay or discard; a replay tool is not built yet.
