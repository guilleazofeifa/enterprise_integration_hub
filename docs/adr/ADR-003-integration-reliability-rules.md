# ADR-003: Reliability rules for the Integration Service

## Status
Accepted. Records the fixes from the Sprint 7 code review, before retry/circuit-breaker work (Sprint 8) and the outbox (Sprint 9) build on top.

## Context
The Integration Service reads `integration-queue` (Azure Service Bus, at-least-once delivery, four messages processed in parallel,
failed messages redelivered up to 5 times, then dead-lettered) and mirrors order events to the ERP. A review of the first
implementation found that it could lose, corrupt or mass-dead-letter data in realistic failure modes. Each finding below is a
decision about how the service must behave.

## Decisions

### 1. Writes to the ERP are versioned by when the change happened (stale events never win)
- **Problem**: events for one order can be processed out of order (parallel consumers; an `OrderCreated` that failed once is
  redelivered after `OrderCompleted` was already applied). An unconditional write let the old `Pending` overwrite `Completed`.
- **Decision**: every ERP upsert carries `occurredAt` (the event's timestamp). The ERP keeps the newest state and ignores older
  writes, acknowledging them with 200 so the sender does not retry an outdated event forever. Equal timestamps apply.
- **Where**: `ErpOrderRequest.OccurredAt`, `ErpStore.Upsert` (`UpsertOutcome.Stale`).
- **Not chosen**: Service Bus sessions keyed by order id. They would serialise per order but cap throughput and still
  need ERP-side protection against replays.
- **Consequence**: a real ERP adapter must provide an equivalent guard (version, ETag or timestamp comparison).

### 2. Only "this request is wrong" is permanent; everything else is retried
- **Problem**: every 4xx except 408/429 dead-lettered immediately. A 401 after a secret rotation, or a 404 from a wrong base
  path, would send the whole queue to the DLQ within seconds.
- **Decision**: permanent = 400, 413, 415, 422 (and invalid payloads detected locally). Every other non-success status, timeouts
  and unreachable hosts are transient: the message is abandoned, redelivered, and dead-lettered only after 5 deliveries.
- **Where**: `ErpClient.PermanentStatuses`.
- **Consequence**: the circuit breaker (Sprint 8) sees auth and routing failures as the outages they usually are.

### 3. Unknown event types are dead-lettered, not dropped
- **Problem**: an unrecognised type (a new `OrderCancelled`, a missing subject) was logged and completed, so the event vanished.
- **Decision**: unknown types raise a permanent failure and land in the DLQ for a human. Customer events remain skipped on
  purpose until a CRM adapter exists.
- **Where**: `ErpIntegrationHandler` (default branch).

### 4. Invalid order payloads are rejected locally
- **Problem**: a missing status or an amount of 0 or less cost a network round trip and dead-lettered with a generic "ERP returned 400".
- **Decision**: the handler validates order id, customer id, status and amount before calling the ERP and dead-letters with a
  specific reason. The ERP stays the authority on its own rules (for example allowed statuses).
- **Where**: `ErpIntegrationHandler.Parse`.

### 5. The mock ERP's upsert is atomic
- **Problem**: `ConcurrentDictionary.AddOrUpdate` can run its add-factory and still take the update path, so two concurrent first
  writes could both report "created".
- **Decision**: the store takes a lock around the whole upsert, returning one of Created, Updated, Unchanged or Stale.
- **Where**: `ErpStore`. A 64-thread test asserts exactly one Created.

### 6. A path prefix on `Erp:BaseUrl` is preserved
- **Problem**: requests used a leading-slash relative path (`/erp/orders/...`), which drops any path on the base address, so a
  gateway at `https://gw/erp/v1/` received requests at the host root and answered 404.
- **Decision**: requests use a relative path without the leading slash, and startup normalises the base address to end with `/`.
- **Where**: `ErpClient`, `Program.cs`.

### 7. Retries are observable
- **Problem**: transient failures bubbled up as a generic "processor error"; operators could not tell which event was being
  retried or how close it was to the dead-letter limit.
- **Decision**: the consumer logs each transient failure at Warning with event type, message id and delivery count, then
  rethrows so the message is abandoned. Permanent failures are logged at Error when dead-lettered.
- **Where**: `IntegrationQueueConsumer`.

## Consequences
- Behaviour is covered by tests: stale redelivery, status classification (permanent and transient theories), unknown types,
  local validation, base-path handling and the concurrent upsert.
- Sprint 8 (retry with exponential backoff, circuit breaker) attaches to the named `erp` HttpClient and relies on the
  transient/permanent split above.
- Sprint 9 (outbox, idempotency) adds deduplication by message id; it does **not** replace decision 1, because an older event is
  a different message, not a duplicate.
- The mock ERP has no authentication: it is for dev/QA, ClusterIP-only, and never deployed to production.
