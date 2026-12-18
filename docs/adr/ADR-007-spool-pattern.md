# ADR-007: Spool Pattern (legacy file drop)

Status: accepted (Sprint 11)

## Context
A legacy system cannot call our APIs or publish events; it can only drop files. PLAN.md: Legacy System -> Blob Storage ->
File Processing Function -> Integration Service, with containers `incoming` and `outgoing`.

## Decision
- **Azure Function with a blob trigger** on `incoming` (`src/functions/FileProcessingFunction`), a thin wrapper around
  `SpoolProcessor`. The legacy system writes `.csv` files with header `orderId,customerId,status,amount[,occurredAt]`
  (UTF-8, quoted fields allowed, `status` = Pending/Completed/Failed, dot as decimal separator, `occurredAt` ISO 8601 with an offset, default =
  the file's last-modified time).
- **Rows go to the Integration Service through `integration-queue`**, the same input it already consumes, as the normal order events
  (`OrderCreated` for Pending, `OrderCompleted`, `OrderFailed`). The Integration Service therefore needs no new code: ERP upsert,
  stale-write guard, resilience and idempotency all apply. Legacy orders are mirrored to the ERP; they are not created in the
  Order Service (they do not originate in the hub).
- **Idempotent by construction:** message id = `{first 16 hex of the file's SHA-256}-{line number}`. Processing the same file twice
  (trigger retry, re-drop) sends the same ids, which Service Bus duplicate detection and the consumer's claim drop. An edited
  file with the same name has a different hash, so it is processed.
- **Partial failure is visible, not fatal:** invalid rows (bad id/status/amount, wrong field count, a second row for the same
  order in the file) are skipped and listed with their line number; valid rows still go. A file that is unusable as a whole
  (not `.csv`, not UTF-8, bad header, empty, over 10,000 rows or 5 MB) sends nothing.
- **Outcome in `outgoing`:** `{name}.{sha}.result.json` (Processed / PartiallyProcessed / Rejected, counts, errors) and the original
  under `outgoing/processed/{sha}/{name}` or `outgoing/rejected/{sha}/{name}`. The original is copied server-side and then removed
  from `incoming`, so it is never re-uploaded or altered.
- **Order of operations:** publish all rows -> write result -> archive -> delete from `incoming`. A failure at any step makes the
  trigger retry the file (5 attempts, then the poison queue); replays are harmless because of the stable ids. If publishing fails,
  nothing has been written or moved.
- The function refuses to run without Service Bus configured (the no-op publisher refuses queue events), so rows can never be
  archived without having been sent.

## Consequences
- Rows within a file are published in parallel (8 at a time): no ordering between rows, which is why a duplicate order id in
  one file is refused.
- A very large batch needs a different design (streaming, chunked files); the limits make that explicit.
- The legacy system must poll `outgoing` for results.
- Formats other than CSV need another parser behind the same `SpoolProcessor`.

## Not done / follow-ups
- Bicep: storage account with `incoming`/`outgoing`, Function App, role assignments (function identity: Storage Blob Data Owner on
  the account, Azure Service Bus Data Sender on `integration-queue`). Same follow-up as the Callback Function.
- Event Grid based blob trigger (the default trigger polls; fine for low volume).
- Verified against Azurite (Blob) and in-memory fakes; never against real Azure Storage or Service Bus, and `func start` has not been run.

## Review follow-ups (Sprint 11)
- A file with no valid row at all is `Rejected` (archived under `rejected/`), not `PartiallyProcessed`.
- The stable id hashes the file **name and content**, so identical content sent under two names is two deliveries, while the same file
  dropped again is still recognised. Oversize files are hashed on the bytes read, so they never overwrite each other's result/archive.
- Duplicate protection is two layers: Service Bus duplicate detection on `integration-queue` (10 minutes, `infra/aks/main.bicep`) and,
  beyond that window, the Integration Service's idempotency claim (15 days), which is the real guard.
- Lines may end with CRLF, LF or CR. `occurredAt` must be ISO 8601 with an offset (`Z` or `+hh:mm`); ambiguous dates are refused.
- The archive copy authorises the source with the function's own credentials, so `incoming` and `outgoing` must be in the same storage account.
