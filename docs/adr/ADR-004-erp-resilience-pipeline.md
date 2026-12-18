# ADR-004: Retry, circuit breaker and outage handling for ERP calls

## Status
Accepted (Sprint 8). Builds on the transient/permanent split in ADR-003.

## Context
The Integration Service calls an external ERP that can be slow, throttling or down. Service Bus redelivers failed messages but
dead-letters them after 5 deliveries, so naive handling turns a 2-minute ERP outage into a pile of dead-lettered messages.
PLAN.md section 16 asks for exponential backoff (1s, 2s, 4s, 8s, 16s) and a circuit breaker.

## Decision
Two layers, with different jobs:

1. **In-process pipeline on the named `erp` HttpClient** (`Microsoft.Extensions.Http.Resilience`, Polly v8), outermost first:
   - **Retry**: up to 5 retries, exponential from 1s (1, 2, 4, 8, 16s) with jitter, only for infrastructure failures: 5xx, 408, 429,
     network errors and timeouts. 400/401/404... are *not* retried in-process; they are decided by the message-level rules
     (ADR-003): dead-letter on 400/413/415/422, redeliver later otherwise.
   - **Circuit breaker**: opens when at least 50% of calls fail within 30s (minimum 5 calls); stays open 30s, then lets one
     probe through. While open, calls fail fast with `CircuitOpenException` and never reach the ERP.
   - **Per-attempt timeout** (10s), so one hung connection cannot stall a retry loop.
2. **Outage handling around the handler** (`ResilientMessageProcessor` + `ProcessingGate`):
   - A `CircuitOpenException` pauses a shared gate for the break duration; every concurrent handler waits at it, and the held
     message is retried after the pause instead of being abandoned.
   - After a pause the gate is on **probation**: handlers go one at a time (mirroring the breaker's single half-open probe) until one
     succeeds. Otherwise the callers that lose the probe are rejected by the breaker and each pauses the whole service again, even though
     the ERP already recovered.
   - The Service Bus lock is auto-renewed for `MaxHoldDuration`, derived from the options (`CircuitWaitLimit` pauses of `BreakDuration`
     plus the worst-case duration of each call), not a fixed number. After that
     the message is abandoned (redelivered) as before.

## Why not just abandon when the circuit is open
Every abandon is another delivery attempt. With the breaker open, each of the four concurrent messages would be abandoned and
redelivered in a tight loop, spending its 5 attempts in seconds and dead-lettering messages that are perfectly good. Holding the
message (and pausing the whole consumer) spends no attempts, and messages that were never delivered stay untouched in the queue.

## Consequences
- Tunable under `Erp:Resilience` (`MaxRetryAttempts` >= 1, `BaseDelay`, `UseJitter`, `AttemptTimeout`, `FailureRatio`,
  `MinimumThroughput`, `SamplingDuration`, `BreakDuration`); defaults match the plan. All values are validated at startup (a bad one
  fails the service start with a named parameter, not Polly's generic error on the first call). The `HttpClient` safety timeout and the lock-renewal
  budget are computed from them, so tuning one cannot silently outgrow the other.
- Worst case for one message in a fully failing ERP: 6 attempts and ~31s of backoff per delivery, while the circuit is
  usually open long before that.
- A long outage (beyond ~5 minutes) still consumes delivery attempts and ends in the DLQ; replaying the DLQ is the Triggered Retry
  pattern (later sprint). The ERP mock's `/erp/_faults` endpoint reproduces all of this locally.
- The circuit is per process. With several Integration Service replicas each opens its own circuit; sharing state is a
  possible future refinement, not needed for correctness.
- The package is pinned (`Microsoft.Extensions.Http.Resilience` 10.11.1): the pipeline's defaults and validation are part of this design.

## Hardening (Sprint 15 review)
- **Probation ends only when the ERP really answered.** `ErpIntegrationHandler` marks the gate healthy after a successful call or after a permanent
  rejection (the ERP replied). A duplicate that never reaches the ERP, or a message rejected before the call, no longer lifts probation.
- **`CircuitOpenException.RetryAfter` is what is left of the break** (tracked from the breaker's `OnOpened`), floored at 1 s and capped at
  `BreakDuration`, so a waiting message does not spend one of its pauses on a whole extra break.
