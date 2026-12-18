# ADR-005: Transactional outbox inside the entity document, idempotent consumers

Status: accepted (Sprint 9)

## Context
Publishing to Service Bus after the Cosmos write could lose events (crash or broker outage between the two).
PLAN.md proposed a separate `OutboxMessages` container (partition key `/type`). Cosmos transactions only span
one container and one partition key, and Customers is partitioned by `/id`, so an outbox item can never share
a transaction with the entity.

## Decision
- Events are stored in a `pendingEvents` array inside the entity document, written in the same item write.
- `OutboxRelay` (hosted service in Order and Customer) polls cross-partition for documents with pending
  events, publishes each with `MessageId` = outbox event id, then clears the published prefix with a Patch
  guarded by the document ETag. If the document changed meanwhile the clear is skipped and retried later.
- Delivery is at-least-once. Service Bus duplicate detection (10 min) drops most replays; the Integration
  Service additionally records handled message ids in `ProcessedMessages` (`/messageId`, TTL 15 days) and skips
  duplicates. Failures are not recorded, so redelivery retries them. The ERP `PUT` is idempotent as a last line.
- The `OutboxMessages` container is removed from Bicep (deviation from PLAN.md).

## Consequences
- Create/update and its events are atomic; no event is lost while Cosmos is available.
- The relay query is cross-partition; acceptable at this scale, revisit with a change-feed relay if it grows.
- Order is preserved per document, not globally.
- The document grows while the broker is down; events are removed once published.
- Check-then-mark idempotency has a small window where two concurrent deliveries both process; the idempotent ERP
  write makes that harmless.

## Review follow-ups (Sprint 9)
- **Failure isolation:** the relay publishes document by document. A document that fails (rejected event, broker error) is logged
  and skipped; the rest of the batch still goes out and the failed document's unsent events stay pending. Events of one document
  never overtake each other. A failure while clearing published events is logged and only causes a harmless republish
  (same message id). Known limit: a permanently rejected event is retried forever and logged on every pass; there is no
  dead-letter marker yet (Sprint 15 hardening).
- **No silent loss:** the relay is registered only when Service Bus is configured, and the no-op publisher refuses outbox events,
  so events can never be cleared without having been sent.
- **Several relays:** every replica runs a relay, so duplicates are normal, not just a crash edge case. Service Bus duplicate
  detection (10 minutes, see `infra/aks/main.bicep`) removes most of them; after a longer outage the consumer's idempotency
  claim is what prevents double processing. We accept this instead of adding leader election.
- **Atomic idempotency:** the consumer claims the message id (create-if-absent in `ProcessedMessages`) before calling the ERP.
  Completed id: skip. Claimed by someone else: treated as transient and redelivered later (never dropped). Handler failure:
  claim released. Crash: the claim expires (30 minutes, longer than the lock-renewal budget); completed ids are kept 15 days.
- **ETags come from an entity `version`:** Cosmos `_etag` also changes when the relay clears events, which made a client's
  `If-Match` fail without any other writer. The API ETag is now `v<version>`, bumped only by entity writes; the repository
  re-reads and retries when only the outbox changed. This also gives Orders the optimistic concurrency Customers already had
  (a concurrent update now returns 409 instead of silently overwriting).

## Hardening (Sprint 15 review)
- **Recording completion never fails a handled message.** After the handler succeeds, `CompleteAsync` is retried (3 attempts); if the store stays
  down it is logged and the message still succeeds. Failing it would redeliver the message into its own "processing" claim until the broker
  dead-lettered work that is done, with a false "retries exhausted" alert. A later replay is harmless because the ERP upsert is idempotent.
- **The claim lease follows the resilience settings**: `ClaimLeaseFor` = longest hold (`MaxHoldDuration`) + the time a handler may queue behind
  the probation probes of the other concurrent handlers + 5 minutes, never below 30 minutes, so a handler cannot outlive its claim.
- **The relay backs off whenever anything fails.** A pass reports events published AND cleared; if any document failed to publish, failed to
  clear or was contended, the relay waits the poll interval instead of immediately republishing the same events.
