# ADR-008: Failure notification and escalation with Logic Apps

Status: accepted (Sprint 12)

## Context
PLAN.md section 18: Logic Apps are used **only for processes involving people**. Two flows: Error Notification (an integration
failure reaches Teams and email) and Escalation (repeated failures reach the operations team). Until now a dead-lettered message
was only visible in logs.

## Decision
- **The Integration Service announces failures** (`IntegrationService/Notifications`), as events on a new topic
  `integration-failures`:
  - `IntegrationFailed`: a message was dead-lettered. `DeadLettered` = permanent failure (moved at once); `RetriesExhausted` =
    the last delivery attempt failed transiently (the broker dead-letters it right after). The event carries ids, event type, order
    id (if the body has one), a short single-line reason (300 chars max) and the correlation id, **never the payload**.
  - `IntegrationEscalated`: 5 DIFFERENT messages failing (any attempt, transient or permanent) within 5 minutes; then silent for 30 minutes
    (`Notifications:*`). Counting failing attempts, not only dead letters, escalates an ERP outage minutes before the first message is lost;
    counting distinct messages keeps one poison message retried five times from looking like an outage.
  - Publishing is best effort: a broken notification channel is logged and never changes what happens to the message.
- **Two subscriptions on the topic**, selected by a SQL filter on the `eventType` property: `error-notification`
  (`IntegrationFailed`) and `escalation` (`IntegrationEscalated`).
- **Two Consumption Logic Apps** (`infra/logicapps/*.workflow.json`, deployed by `infra/aks/logic-apps.bicep` when
  the `logicApps` parameter is set). Each reads its subscription with its own system-assigned identity (Service Bus Data Receiver on that
  subscription only, no keys; `disableLocalAuth` stays on), parses the event and, in parallel, posts an adaptive card to Teams and
  sends an email. The escalation mail is High importance.
- **Teams** through a Teams "Workflows" incoming-webhook URL (a secret parameter, from Key Vault) rather than the OAuth Teams
  connector: no interactive consent for a service flow. **Email** through the Office 365 connector, which does need a one-time
  interactive authorization in the portal.
- The Logic App JSON is code nobody compiles, so tests guard it against drift: every `runAfter`/`body()`/`parameters()` reference
  resolves, the parsed fields are exactly the fields the C# events serialize, and topic, subscriptions and filters match `main.bicep`.

## Consequences
- Escalation state is per replica (each pod counts what it sees): with N replicas the effective threshold is higher per pod, and
  several pods may escalate the same outage (each after its own cooldown). Acceptable for the volume; a shared counter (Cosmos/Redis) is the fix if needed.
- `MaxDeliveryCount` in `Notifications` must equal the integration queue's `maxDeliveryCount` (5): the announcement of an exhausted
  message happens on the last attempt.
- Messages that reach the DLQ for other reasons (TTL expiry, broker-side dead-lettering without a failed attempt) are not announced.
- Replaying dead-lettered messages is the Triggered Retry flow (Retry Function, later sprint); the notification only tells a human.
- Notification mails show order ids and reasons: use an internal mailbox/channel.

## Not done / follow-ups
- Nothing deployed: the workflows, the managed-identity Service Bus connection (`parameterValueSet: managedIdentityAuth`) and the
  Teams adaptive-card payload have only been checked statically (Bicep language server, JSON parse, drift tests), never in Azure.
  The first deployment may need small adjustments to the connection properties.
- The `Microsoft.Web/connections` Bicep type lacks `parameterValueSet`, so a BCP089 warning is suppressed on that property.

## Review follow-ups (Sprint 12)
- **Every failure path is announced:** besides `Transient`/`PermanentIntegrationException`, any other exception (a Cosmos outage in the
  idempotency store, a bug) is retried by the broker and ends in the DLQ, so the consumer treats it as a transient failure for notification.
- **Notifying never holds the message lock:** the consumer only enqueues the notification (`NotificationDispatcher`: bounded queue,
  oldest dropped, one worker, 15 s deadline per item). Publishing can be slow exactly when Service Bus is degraded. Anything still queued at
  shutdown is dropped.
- **Off by default:** `Notifications__Enabled=true` must be set together with deploying the Logic Apps; the topic, the subscriptions and
  the sender role exist only when `logicApps` is set in `main.bicep`.
- **Escalation counts distinct messages** (`failureCount`; `attemptCount` is reported too), and the window is reported in seconds.
- **The envelope keeps the failed message's correlation id** (the notifier publishes stored-style events with an explicit id).
- **A notification is never lost to a failing channel:** the workflows use peek-lock and complete the message only after Teams or email
  accepted it (each retries with exponential backoff, 4 attempts, at most 1 minute apart). If neither did, the run fails and the message
  returns to the subscription when its 5-minute lock expires; after 10 deliveries it lands in that subscription's dead-letter queue. A test
  checks that the lock outlasts the retries.
- **`MaxDeliveryCount` coupling** (notifier vs queue) is guarded by a test against `main.bicep`.
- **Missing Logic App settings fail before deployment:** `logicApps` is an optional typed parameter whose members have `@minLength`, so an
  empty email or webhook URL is rejected up front (also visible in the editor), not halfway through a deployment.
