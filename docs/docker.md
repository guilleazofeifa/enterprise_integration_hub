# Running the whole hub in Docker

`docker-compose.yml` starts the four services and the ERP mock from the same Dockerfile CI builds, next to local stand-ins for the Azure services.
It is the place to see how the pieces talk to each other before Azure is involved.

```bash
docker compose up --build -d     # first run builds 5 images and starts everything (~2 min)
docker compose ps                # all services should be "healthy"
docker compose logs -f integration-service
docker compose down              # stop; add -v to forget Cosmos/SQL data
```

## What runs
| Container | Role | Host port |
|---|---|---|
| order / customer / query / integration service | the hub | 8101 / 8102 / 8103 / 8104 |
| erp-mock | the ERP; `PUT /erp/_faults` injects failures | 8105 |
| cosmos | Cosmos DB emulator (vnext), Data Explorer in the browser | 8081, http://localhost:1234 |
| servicebus + sql | Service Bus emulator (it stores messages in SQL) | 5673 (AMQP), 5301 (health) |
| dashboard | .NET Aspire dashboard: traces, metrics and logs of every service | http://localhost:18888 |

Host ports are chosen so they do not clash with a standalone Service Bus emulator on 5672/5300 or services you run from the IDE.

## How a service finds the others
Inside the compose network every container is reachable by its service name: `cosmos:8081`, `servicebus`, `erp-mock:8080`, `dashboard:18889`.
The connection strings are passed as environment variables (`Cosmos__ConnectionString`, `ServiceBus__ConnectionString`, `Erp__BaseUrl`,
`OTEL_EXPORTER_OTLP_ENDPOINT`): the double underscore is how .NET maps an environment variable onto `Cosmos:ConnectionString`. This is the same
mechanism Helm uses in Kubernetes. The keys in the file are the public emulator keys and only work against the emulators.

## Calling the APIs from a browser (CORS)
A web app on another origin can only call an API if the API says so. The Order, Customer and Query services and the ERP mock read the allowed
origins from `Cors:AllowedOrigins` (environment `Cors__AllowedOrigins__0`, `__1`, ...). Nothing configured means CORS is off, except in
Development, where the Angular dev server `http://localhost:4200` is allowed. The compose services run as Production, so the file sets
`Cors__AllowedOrigins__0` to `http://localhost:4200`; use `WEB_ORIGIN=https://other.host docker compose up -d` to serve the web app from
somewhere else. Values must be bare origins (`scheme://host[:port]`): `*` and URLs with a path stop the service at startup.
Each service lists only the methods it serves, and CORS runs before authentication, so a preflight (which carries no token) is not answered `401`.
In Azure the browser goes through APIM, which has its own CORS policy (`infra/apim/policies/api-policy.xml`).

## Try it
Services are protected by real Entra tokens (tenant and API ids are in the compose file and can be overridden with `ENTRA_TENANT_ID` and
`ENTRA_API_AUDIENCE`), so without a token every API answers `401`. Everything behind the API can be exercised without one by publishing an event
straight to the topic, which is what the Order Service does through its outbox:

1. Publish `OrderCreated` to `orders-topic` (body `{"orderId","customerId","status":"Pending","amount","occurredAt"}`, `Subject = OrderCreated`).
2. The emulator forwards it to `integration-queue` (subscription `integration` has `ForwardTo`, as in Azure).
3. The Integration Service consumes it and calls `PUT /erp/orders/{id}`; `curl localhost:8105/erp/orders/<id>` shows the order.
4. A payload the ERP rejects (for example `status: Created`) is dead-lettered after the first attempt instead of being retried.

Failure drill: `curl -X PUT localhost:8105/erp/_faults -H 'content-type: application/json' -d '{"failureRate":1}'`, publish an event and watch
the Integration Service pause on the open circuit (`docker compose logs -f integration-service`); set `failureRate` back to 0 and it recovers.

## Differences from Azure to keep in mind
- **Service Bus emulator limits**: message TTL and duplicate-detection window are capped (1 h and 5 min), so `infra/docker/servicebus-emulator.json`
  uses smaller values than the Bicep. It reads that file only at start: after editing it run `docker compose up -d --force-recreate servicebus`.
- **Authentication** is the real Entra ID, not emulated. Managed identity, Key Vault, APIM, Application Insights, Logic Apps and the Azure
  Functions are not part of this stack.
- **Azure SQL Edge** (needed by the Service Bus emulator) is retired by Microsoft but still works; SQL Server 2022 is the replacement.
- Containers run non-root with a read-only filesystem, like in Kubernetes. ASP.NET logs a Data Protection warning about it: the APIs use no
  cookies, so it is harmless.
- Containers have no volume for Cosmos: stopping the stack with `-v` or recreating the emulator starts from empty data.
