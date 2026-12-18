# Performance testing

Load tests are [k6](https://k6.io) scripts in `tests/performance/`. They run from the command line or a pipeline, need no build, and fail
(non-zero exit code) when a threshold is crossed, so they can gate a release.

## Targets
| What | Target | Why |
|---|---|---|
| Read requests (API) | p95 < 500 ms | Interactive screens |
| Write requests (API) | p95 < 800 ms | A write is one Cosmos document write plus its outbox event |
| Failed requests | < 1% | Excluding deliberate 4xx |
| ERP mock (baseline) | writes p95 < 200 ms, reads p95 < 100 ms | If the mock is slow the load generator is the problem |

These are starting targets, not measured SLOs: confirm or change them with a first run against a real environment.

## Scripts
| Script | Target | Needs |
|---|---|---|
| `orders-api.js` | Order API (create, read back, list) through APIM or a service directly | `BASE_URL`, `TOKEN` (orders.read + orders.write, Operator/Administrator) |
| `erp-mock.js` | The ERP mock (idempotent upsert, read) | `BASE_URL` (default `http://localhost:5049`) |
| `profiles.js` | Shared profiles | `PROFILE` = `smoke` (default), `load`, `stress`, `soak` |

Profiles: **smoke** 1 user 30 s (does it work); **load** 20 users for 5 min (expected peak); **stress** up to 120 users (where it bends, whether
it recovers); **soak** 15 users for 2 h (leaks, token expiry). Created orders use customer ids `PERF-0` to `PERF-49` so test data is easy to find.

```bash
# No install needed: k6 in Docker (from the repository root)
docker run --rm -v "$PWD:/w" -w /w grafana/k6 run -e BASE_URL=http://host.docker.internal:5049 -e PROFILE=smoke tests/performance/erp-mock.js
docker run --rm -v "$PWD:/w" -w /w grafana/k6 run -e BASE_URL=https://<apim>/orders -e TOKEN=<token> -e PROFILE=load tests/performance/orders-api.js
```

## What was measured (and what was not)
Only the ERP mock, on a developer laptop, to validate the scripts and the thresholds:

| Run | Result |
|---|---|
| Smoke, 1 user | write p95 3 ms, read p95 2 ms, 0% failures |
| 100 users, 45 s | about 2,800 requests/s, p95 3.5 ms, 0% failures |
| 300 ms latency injected with `PUT /erp/_faults` | write threshold failed (p95 317 ms) and k6 exited non-zero: the thresholds work |

**Not measured:** the Order, Customer and Query APIs, Cosmos, Service Bus or anything on AKS. They need Entra tokens and a deployed
environment (or a Cosmos emulator), which were not available. Run `orders-api.js` first against `dev`, then record the numbers here.

## Watching a run
While a test runs, the Sprint 14 dashboards show the system side: API latency and error rate, queue depth and retries, ERP response time.
A test that passes its thresholds while queue depth keeps growing has only moved the problem behind the queue.

## Testing the resilience path under load
To see the circuit breaker and backoff under stress, run `erp-mock.js` traffic or order creation while injecting faults into the mock:
`PUT /erp/_faults {"failureRate":0.3,"latencyMs":500,"failureStatus":503}`, then watch `hub.integration.messages` by outcome and the
dead-letter count. Reset with `{"failureRate":0,"latencyMs":0}`.
