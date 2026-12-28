# IdemCommerce

[![CI](https://github.com/mahmood-ali-hunain/idemcommerce/actions/workflows/ci.yml/badge.svg)](https://github.com/mahmood-ali-hunain/idemcommerce/actions/workflows/ci.yml)

A small order / payment / refund / notification backend that proves the **published** [IdemPipeline](https://www.nuget.org/packages/IdemPipeline) `0.1.0` NuGet package works end to end in a fresh ASP.NET Core (.NET 10) + PostgreSQL app.

IdemPipeline is consumed with a plain `PackageReference` restored from nuget.org (never a project reference):

```xml
<PackageReference Include="IdemPipeline" Version="0.1.0" />
```

No frontend, no real payment gateway (it is simulated), no extra auth framework.

## What IdemPipeline provides here

| Concern | How IdemCommerce uses it |
|---|---|
| Idempotency | `app.UseIdempotency<AppDbContext>()`: every `POST` needs an `Idempotency-Key`. Duplicates are answered from storage (`200` + `Idempotency-Replayed: true`). |
| Transactional outbox | `IOutboxWriter.WriteAsync(...)` in the endpoints: the Order/Payment/Refund row, its event and the idempotency key commit together or not at all. |
| Inbox dedupe + ordering | `OrderNotificationConsumer : IInboxConsumer` writes one `Notification` per event, exactly once, in per-aggregate order. |
| Uncertain outcomes | The payment endpoint throws `UncertainOutcomeException` when the (simulated) provider times out. Retries get `409` until an operator resolves the key. |
| DLQ + replay | Failed deliveries are dead-lettered; `POST /api/dlq/{id}/replay` re-enters them through the inbox without double-applying. |
| Observability | `/health/live`, `/health/ready` (Postgres + outbox lag), `/metrics` (Prometheus), audit log. |
| Multi-tenancy | Tenant comes from the authenticated principal (`ITenantProvider`); every query is tenant-scoped. |

## Layout

```
src/IdemCommerce.Api/
  Program.cs                      wiring: AddIdemPipeline*, UseIdempotency, MapIdemPipelineAdminEndpoints
  AppDbContext.cs                 OnModelCreating -> modelBuilder.ApplyIdemPipeline()
  Orders/    Order.cs, OrderEndpoints.cs
  Payments/  Payment.cs, PaymentEndpoints.cs      (simulated gateway, timeout -> uncertain path)
  Refunds/   Refund.cs, RefundEndpoints.cs
  Notifications/  Notification.cs, OrderNotificationConsumer.cs   (IInboxConsumer)
  Publishers/     LoggingEventPublisher.cs                        (IEventPublisher)
  Migrations/                     generated with dotnet ef
tests/IdemCommerce.Tests/         xUnit integration tests on a real PostgreSQL (Testcontainers)
```

## Run it

Needs Docker.

```bash
docker compose up --build        # PostgreSQL + API; migrations are applied at startup
# API: http://localhost:5090      (PostgreSQL on localhost:5433)
docker compose down -v           # stop and wipe the data
```

Or run the API on the host against the compose PostgreSQL:

```bash
docker compose up -d postgres
dotnet run --project src/IdemCommerce.Api      # http://localhost:5090 (Development; connects to localhost:5433)
```

> The compose stack runs in `Development`: it trusts the `X-Tenant-Id` header as the tenant, applies migrations at startup and enables `?simulate-uncertain=true`. **Production refuses to start** with any of those on (`StartupGuards`); there you configure `Security:ApiKeys` (SHA-256 hashed keys) and send `X-Api-Key`.

## API

All writes require `Idempotency-Key`. In Development also send `X-Tenant-Id`.

| Method | Path | Notes |
|---|---|---|
| POST | `/api/orders` | `{customerId, amount, currency}` -> 201; writes `OrderCreated` |
| GET | `/api/orders`, `/api/orders/{id}` | tenant-scoped |
| GET | `/api/orders/{id}/notifications` | what the inbox consumer wrote (proves it ran once per event) |
| POST | `/api/payments` | `{orderId}`; `?simulate-uncertain=true` simulates a provider timeout |
| POST | `/api/refunds` | `{orderId, amount, currency}`; order must be paid, amount <= payment, same currency (422 otherwise) |
| GET | `/api/dlq`, POST `/api/dlq/{id}/replay` | from `MapIdemPipelineAdminEndpoints` |
| POST | `/api/idempotency/{key}/resolve` | `{"resolution":"confirmed"\|"not-applied"}`; needs its own `Idempotency-Key` |
| GET | `/api/outbox/stuck`, `/api/audit` | admin |
| GET | `/health/live`, `/health/ready`, `/metrics` | anonymous |

## Demo (curl)

```bash
B=http://localhost:5090; T="X-Tenant-Id: acme"; J="Content-Type: application/json"

# 1. Create an order. Repeat the exact same command: 200 + "Idempotency-Replayed: true", still ONE order.
curl -i -X POST $B/api/orders -H "$T" -H "$J" -H "Idempotency-Key: order-1001" \
  -d '{"customerId":"cust-42","amount":99.90,"currency":"USD"}'
OID=<orderId from the response>

# 2. Pay, but the provider "times out": 500 "Uncertain outcome", nothing is stored.
curl -i -X POST "$B/api/payments?simulate-uncertain=true" -H "$T" -H "$J" -H "Idempotency-Key: pay-1001" -d "{\"orderId\":\"$OID\"}"

# 3. Retry with the same key: 409 "Previous attempt uncertain".
curl -i -X POST $B/api/payments -H "$T" -H "$J" -H "Idempotency-Key: pay-1001" -d "{\"orderId\":\"$OID\"}"

# 4. An operator checked the provider: the charge did NOT happen ("confirmed" if it did).
curl -i -X POST $B/api/idempotency/pay-1001/resolve -H "$T" -H "$J" -H "Idempotency-Key: resolve-pay-1001" -d '{"resolution":"not-applied"}'

# 5. Retry again: 201, the order is charged exactly once.
curl -i -X POST $B/api/payments -H "$T" -H "$J" -H "Idempotency-Key: pay-1001" -d "{\"orderId\":\"$OID\"}"

# 6. Partial refund.
curl -i -X POST $B/api/refunds -H "$T" -H "$J" -H "Idempotency-Key: refund-1001" -d "{\"orderId\":\"$OID\",\"amount\":20.00,\"currency\":\"USD\"}"

# 7. A few seconds later the dispatcher has delivered all 3 events; each produced exactly one notification.
curl -s $B/api/orders/$OID/notifications -H "$T"

curl -s $B/api/dlq -H "$T"          # dead letters (empty when healthy)
curl -s $B/health/ready ; curl -s $B/metrics | grep idempipeline
```

## Tests

```bash
dotnet test        # needs Docker: each run starts a throwaway postgres:16-alpine via Testcontainers
```

40 tests (one shared PostgreSQL container and in-memory API host; each test uses its own tenant). Highlights:

- 10 concurrent duplicate `POST /api/orders` with one key -> 1 Order, 1 OutboxMessage, 1 Notification
- sequential duplicate -> cached response; same key + different body -> 422
- payment uncertain -> 409 on retry; resolve `confirmed` -> retry settles without a payment row; resolve `not-applied` -> retry charges once
- outbox dispatcher delivers `OrderCreated` -> consumer writes exactly 1 Notification
- DLQ replay does not double-apply: the consumer that already succeeded is deduped by the inbox, the one that failed runs once
- tenant isolation (orders, notifications, payments, refunds, DLQ, idempotency resolution), `401` with the header fallback off
- `/health/live`, `/health/ready`, `/metrics`

## Notes / known limits

- **Publisher composition.** `AddIdemPipelineInbox()` installs `InboxAwareEventPublisher` as *the* `IEventPublisher`; registering a custom publisher afterwards would silently bypass the inbox and the consumers. `Publishers/LoggingEventPublisher` therefore does its own "transport" step (a log line) and then delegates to `InboxAwareEventPublisher`, which Program.cs registers explicitly.
- Refunds validate order / payment / amount / currency per request but do not check the *cumulative* refunded amount (needs a row lock; same limit as IdemPipeline's sample).
- No rate limiting is configured (the admin endpoints are mapped with `UseRateLimiting = false`).

## Screenshots

Captured from the running Docker Compose stack (real responses, rendered to PNG).

**Duplicate `POST /api/orders` with the same `Idempotency-Key`: one order, second call replayed**

![Duplicate orders](docs/screenshots/duplicate-orders.png)

**Readiness probe**

![Health ready](docs/screenshots/health-ready.png)

**Exactly one notification per event type**

![Notifications](docs/screenshots/notifications.png)

**Prometheus metrics**

![Metrics](docs/screenshots/metrics.png)
