# Architecture review (Sprint 15)

A review of the repository against `PLAN.md` section 22 (Success Criteria). The checkmarks in PLAN.md are the *goals*; this table says what the repository
actually contains and how far it has been verified.

Legend: **Tested** = automated tests run in this repository. **Built** = implemented and statically checked (compiler, Bicep language server,
`helm lint`) but never run in Azure. **Missing** = not in the repository.

| # | Criterion | Status | Evidence and limits |
|---|---|---|---|
| 1 | OAuth 2.0 | Tested | JWT validation, scope and role policy, application tokens (`TokenValidationTests`, `SecurityEndpointTests`). `infra/entra/setup-entra.ps1` creates the app registrations. |
| 2 | Angular authenticated with Entra ID | Built | `src/frontend/hub-web` uses MSAL. It is not covered by this review's test runs. |
| 3 | APIs protected with APIM | Built | `infra/apim/policies/api-policy.xml` (JWT, rate limit, CORS) and `apim-backend.bicep`. Never applied to a real APIM. |
| 4 | Secrets in Key Vault | Built | Key Vault, CSI driver and role in Bicep/Helm. No secret is read from it by a running pod yet. |
| 5 | Microservices on AKS | Built | Bicep, Helm (`helm lint`/`template` pass), Dockerfile built for two services. Never deployed. |
| 6 | Cosmos DB | Tested (in memory) | Endpoint tests use in-memory repositories. The Cosmos paths (ETags, outbox arrays, queries) have no automated test against an emulator or account. |
| 7 | Service Bus | Built | Publisher, consumer and topology; tests use recording fakes. Not run against the broker in automated tests. |
| 8 | Queue Pattern | Tested + Built | Consumer logic and settlement rules tested with fakes; auto-forwarding is Bicep only. |
| 9 | Circuit Breaker | Tested | `ErpResilienceTests` against the ERP mock with injected faults. |
| 10 | Exponential Backoff | Tested | Same suite. |
| 11 | **Triggered Retry** | **Missing** | Dead-lettered messages are announced (Sprint 12) but there is no replay tool or function. PLAN.md section 14 describes it. The runbook says to replay by hand. |
| 12 | Transactional Outbox | Tested | Atomic write, relay, failure isolation. Cosmos behaviour itself is not tested (row 6). |
| 13 | Idempotency | Tested | Claim/complete/release, redelivery, concurrent claims. |
| 14 | Correlation IDs | Tested | Validated at the edge, carried in logs, messages and spans. |
| 15 | Callback Pattern | Tested | HMAC signature, replay window, duplicates. |
| 16 | Spool Pattern | Tested | Parsing, deterministic ids, partial failures, archive. Function host and Blob trigger not run. |
| 17 | Logic Apps | Built | Workflow JSON and Bicep; drift tests against the C# events. Never run in Azure; the Office 365 connection needs manual authorization. |
| 18 | Distributed observability | Built | OpenTelemetry, custom metrics, in-process tests. Not verified against a real Application Insights or collector. |
| 19 | Dashboards | Built | Three Grafana dashboards and four alerts; KQL checked statically only. CRM and Inventory panels have no data (no such clients). |
| 20 | CI/CD automated | Built (CI and image publish) | `.github/workflows/ci.yml`: build, tests, vulnerable-package scan, Helm/Bicep checks, image build + smoke test, publish to GHCR on merge. Not yet run on GitHub; deploying to AKS is not automated. See `docs/ci-cd.md`. |
| 21 | Architecture documented | Done here | `docs/architecture.md`, 10 ADRs, `infra/README.md`, `docs/performance.md`. |

## Verdict
The application logic is solid and well tested **locally**: 398 automated tests across common code, messaging and the services, built with warnings as errors.
Everything Azure-side is written and statically checked but has **never been deployed**, so the biggest risk is not any single design decision but the
first deployment: expect small fixes (names, role propagation delays, the Service Bus connection of the Logic Apps, diagnostic categories).

## Findings, ranked
1. **No CI/CD (high).** Without a pipeline nothing guards `develop`: the 398 tests, analyzers, Bicep and Helm checks only run when someone remembers to.
   The first pipeline should be a pull-request build with tests, `helm lint`, a Bicep build and a dependency vulnerability scan, then image build and push.
2. **First deployment unverified (high).** Run `az deployment group what-if`, then deploy `dev` and smoke-test through APIM with `docs/performance.md` scripts. Until then rows 3, 4, 5, 7, 17, 18 and 19 are claims.
3. **Triggered Retry missing (medium).** The notification tells people a message is dead-lettered; they then have no tool to fix and replay it. This is the natural next feature.
4. **No tests against Cosmos or Service Bus (medium).** Both have emulators; an opt-in test category run in the pipeline would cover ETag/outbox behaviour and
   broker settlement rules that fakes cannot.
5. **Per-replica state (low, documented).** The escalation tracker, circuit breaker and `ProcessingGate` count per Integration Service replica. With several replicas
   thresholds are effectively multiplied; fine at this scale, revisit if it is scaled out.
6. **Observability follow-ups (low).** Functions and the ERP mock need the telemetry role when deployed (ADR-009); alert thresholds need tuning with real traffic (ADR-010).
7. **Cost guards (low).** Standard Service Bus, serverless Cosmos and optional Managed Grafana are the right size for dev; no budget alert exists.

## What is good and should be kept
- Reliability rules are enforced in one place each and tested at the seams: outbox before publish, idempotency before side effects, resilience around the ERP only.
- Every failure path ends somewhere visible (dead-letter queue, notification, metric).
- No credentials anywhere: identities and roles in Bicep, local auth disabled, signatures for the one public webhook.
- Drift tests tie hand-written JSON, Bicep and dashboards to the code, which is where infrastructure repositories usually rot.
