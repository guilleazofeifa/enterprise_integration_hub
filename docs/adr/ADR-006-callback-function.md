# ADR-006: Callback Function (webhooks from the ERP)

Status: accepted (Sprint 10)

## Context
The ERP reports the outcome of an order asynchronously by calling a webhook (PLAN.md section 16/17: ERP -> Callback
Function -> Order Service). The webhook is reachable from outside, so it must authenticate the caller, resist replays, and
survive the ERP delivering the same callback more than once.

## Decision
- **Azure Function (isolated worker, HTTP trigger `POST /api/erp/callback`)** in `src/functions/CallbackFunction`. The trigger
  is a thin wrapper; all behaviour is in `ErpCallbackHandler`, which is plain code and fully tested without the Functions host.
  The function has no business logic: the Order Service decides what a status change means.
- **Authentication = HMAC-SHA256 signature** (`X-Hub-Signature: sha256=<hex>` over `{X-Hub-Timestamp}.{raw body}`,
  `Hub.Common.Security.WebhookSignature`). Anonymous at the Functions level because the signature is the credential; the check
  runs before the body is parsed. Timestamps more than 5 minutes from now are rejected, so a captured request cannot be replayed.
  Every authentication failure returns the same 401. The secret comes from configuration (Key Vault in Azure) and must be at
  least 32 characters; `PreviousSigningSecret` is accepted too so the secret can be rotated without dropping callbacks.
- **Validation:** body up to 64 KB (read with a hard limit), ids restricted to `[A-Za-z0-9_-]{1,64}` (they go into a URL path),
  status must be `Completed` or `Failed`.
- **Forwarding:** `PUT /orders/{id}` on the Order Service with the function's own Entra token (workload identity). The
  Order Service's scope check now accepts application tokens (roles, no `scp`); the policy still demands an allowed role, so the
  function's identity must be assigned the `Operator` app role of the EIH API (see `infra/README.md`).
- **Idempotency:** the Order Service treats repeating a final status as a no-op (200, nothing written, no event). Webhook
  redelivery is therefore harmless. A different final status gets 409.
- **Answers the ERP can act on:** 200 applied, 400/401/413 invalid, 404 unknown order, 409 already in another final state,
  502 forwarding refused, 503 + `Retry-After` when the Order Service is unavailable (the ERP retries).
- **ERP mock:** `POST /erp/orders/{id}/callback {"status":"Completed"}` sends a signed webhook to `Callback:Url`.

## Consequences
- The function does not retry internally: for a webhook the sender's retry is the right mechanism, and it keeps the response fast.
- Callbacks are applied synchronously; if the Order Service is down the ERP must redeliver. A queue-backed variant (accept, enqueue,
  apply later) is possible later if the ERP cannot retry.
- The ERP can only set `Completed`/`Failed`; it cannot change amounts or customers.
- Not deployed by this sprint: no Function App in Bicep yet and nothing exercised in Azure (see below).

## Not done / follow-ups
- Bicep for the Function App (storage account, plan, managed identity, Key Vault reference for the secret) and its role
  assignment.
- `func start` has not been run (Azure Functions Core Tools are not installed on the dev machine); the trigger wrapper is the only
  untested code.

## Review follow-ups (Sprint 10)
- The timestamp is compared as plain seconds, so an absurd value is a 401, not a 500.
- Application tokens (roles, no `scp`) pass the scope check only through a role that `RolePolicy.AllowedRoles` allows for that
  scope (Viewer cannot write; unknown roles are refused).
- A 409 from the Order Service is asked once more: a racing duplicate then gets 200 (repeated final status is a no-op), while a
  real conflict (different final status) still ends as 409.
- `OrderService:Audience` is required at startup; skipping the token needs the explicit `OrderService:AllowAnonymous=true`.
- The (unsigned) correlation header is used only if it matches the identifier pattern; otherwise the event id is used.
