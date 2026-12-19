# Enterprise Integration Hub on Azure

A reference integration platform: web and legacy events are accepted by REST APIs, stored with a transactional outbox, delivered through
Service Bus to an ERP with retries, a circuit breaker and idempotency, and observed end to end. Built in 15 sprints following [`PLAN.md`](PLAN.md).

- **Architecture:** [`docs/architecture.md`](docs/architecture.md) (diagram and request flow) and the decisions in [`docs/adr/`](docs/adr)
- **Honest status:** [`docs/architecture-review.md`](docs/architecture-review.md): what is tested, what is only built, what is missing
- **Operations:** [`infra/README.md`](infra/README.md) (deploy, messaging, Logic Apps, observability, monitoring)
- **Performance:** [`docs/performance.md`](docs/performance.md) (k6 scripts in `tests/performance`)
- **CI/CD y Docker:** [`docs/ci-cd.md`](docs/ci-cd.md) (GitHub Actions: build, tests, imágenes y publicación en GHCR)
- **Todo en Docker:** [`docs/docker.md`](docs/docker.md) (`docker compose up --build -d`: servicios, emuladores de Cosmos y Service Bus, ERP mock y dashboard de trazas)

## Repository map
| Path | Contents |
|---|---|
| `src/services` | Order, Customer, Query (REST over Cosmos DB) and Integration (queue consumer, ERP adapter) |
| `src/functions` | Callback Function (ERP webhook) and File Processing Function (spool of legacy CSV files) |
| `src/mocks/ErpMock` | Fake ERP with fault injection (`/erp/_faults`) |
| `src/shared` | `Hub.Common` (security, correlation, Cosmos, observability), `Hub.Messaging` (publisher, outbox, contracts) |
| `src/frontend/hub-web` | Angular SPA with Entra ID sign-in |
| `infra` | Bicep, Helm, APIM policy, Logic Apps, Grafana dashboards, Entra setup script |
| `tests` | Unit and integration tests, and k6 performance scripts |

## Build and test
```bash
dotnet build EnterpriseIntegrationHub.slnx          # warnings are errors
dotnet test tests/Hub.Common.Tests
dotnet test tests/Hub.Messaging.Tests
dotnet test tests/Hub.Services.IntegrationTests     # the services in memory, no Azure needed
```
If you build two Function projects in parallel into a shared output folder you may see transient `WorkerExtensions` file errors: add `-m:1`.

## Local development
### Cosmos DB emulator
OrderService stores orders in the `Orders` container (partition key `/customerId`) of database `hub`.
In Development it talks to the local Cosmos DB emulator (well-known public emulator key, safe to commit):

```powershell
docker run -d --name cosmos-emulator -p 8081:8081 -p 10250-10255:10250-10255 mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:vnext-preview
dotnet run --project src/services/OrderService --launch-profile https
```

The vnext emulator serves plain HTTP on port 8081 (no certificate setup needed). The database and container are created on first use.
Real environments set `Cosmos:ConnectionString` from Key Vault.

### ERP mock
```bash
dotnet run --project src/mocks/ErpMock          # http://localhost:5049
curl -X PUT localhost:5049/erp/_faults -H 'Content-Type: application/json' -d '{"failureRate":0.3,"latencyMs":500,"failureStatus":503}'
```

## Access control
The API requires a scope **and** an Entra app role (see `Hub.Common.Security.RolePolicy`):
Administrator and Operator can read and write, Viewer is read-only, Auditor has no order or customer access.
Users without an assigned role cannot get a token. Assign roles in Entra ID > Enterprise applications > EIH API > Users and groups
(`infra/entra/setup-entra.ps1` assigns the Administrator role to whoever runs it).

## Status
Nothing has been deployed to Azure yet; the first deployment is the main open risk. CI/CD pipelines and the Triggered Retry (replay) tool are not built.
See the architecture review for the full list.
