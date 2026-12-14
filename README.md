# Payments API

An ASP.NET Core 8 service for taking payments through a third-party provider, built around the parts that usually go wrong in production: client retries, duplicate and out-of-order webhooks, flaky provider calls and slow transaction listings.

## What it does

| Endpoint | Purpose |
| --- | --- |
| `POST /api/payments` | Create a payment. Requires an `Idempotency-Key` header. |
| `GET /api/payments/{id}` | Get a payment. |
| `GET /api/accounts/{accountId}/transactions?limit=&cursor=` | List ledger entries, newest first, keyset paginated. |
| `POST /api/webhooks/provider` | Receive signed provider events. |
| `GET /health` | Health check (includes the database). |

## Design decisions

**Idempotent payment creation.** The client sends an `Idempotency-Key`. The key is the primary key of `IdempotencyRecords`, so two concurrent retries cannot both create a payment: the loser hits the unique constraint and gets the stored response (or `409` if the first request is still running). Reusing a key with a different body returns `422`. Our payment reference is also sent to the provider as *their* idempotency key, which is what makes retrying the outbound POST safe.

**Resilient provider calls.** Typed `HttpClient` through `IHttpClientFactory` with a `Microsoft.Extensions.Http.Resilience` pipeline: total timeout, retry with exponential backoff and jitter on transient failures, circuit breaker, then per-attempt timeout. If the call still fails, the payment stays `Pending` rather than being guessed as failed. The webhook or reconciliation settles it.

**Webhook security.** HMAC-SHA256 over the raw body plus timestamp (`t=...,v1=...`), compared in constant time, with a 5-minute replay window. A previous secret can be configured so secrets rotate without downtime.

**Duplicate and out-of-order events.** Each event ID is inserted into `ProcessedWebhookEvents` with a unique key, so a second delivery is a no-op. Payments are a forward-only state machine (`Pending → Authorized → Captured → Refunded`, or `Failed`), so a late `pending` after `captured` is ignored. A concurrency token on `Payment` stops two events racing on the same row, and the processor retries on conflict.

**Atomic side effects.** State change, ledger entry, outbox message and dedupe row commit in one transaction. `OutboxDispatcher` publishes afterwards (at-least-once), so we never record money movement without emitting the event, or the reverse.

**Reconciliation.** Webhooks are a signal, not the source of truth. `ReconciliationService` periodically asks the provider about payments stuck in `Pending`/`Authorized` and settles them.

**Fast transaction listing.** Keyset pagination on `(CreatedAt DESC, Id DESC)` backed by a matching composite index, `AsNoTracking`, and projection straight to a DTO in a single query (no N+1, no over-fetching). Page size is capped at 200.

**Structure and errors.** Thin controllers, application services, domain entities with their own rules, EF Core for persistence. FluentValidation at the boundary, one `IExceptionHandler` that returns RFC 7807 `ProblemDetails` (no stack traces to clients), and a correlation ID on every request and log line.

## Project layout

```
src/Payments.Api
  Controllers/     HTTP only, no business logic
  Contracts/       Request/response DTOs and validators
  Services/        Use cases (payment creation, transaction queries)
  Domain/          Payment state machine, ledger, idempotency/outbox records
  Data/            EF Core DbContext and indexes
  Providers/       Provider client (typed HttpClient) and local fake
  Webhooks/        Signature verification and event processing
  Background/      Reconciliation and outbox dispatcher
  Infrastructure/  Exception handling, correlation IDs
tests/Payments.Tests
  Integration tests through the real HTTP pipeline + SQLite, unit tests for domain and signatures
```

## Running it

Requires the .NET 8 SDK.

```bash
dotnet restore
dotnet test
dotnet run --project src/Payments.Api
```

In Development the API uses a fake provider and a local-only webhook secret, so it runs with no external accounts. Swagger UI is at `/swagger`.

For a real provider, keep secrets out of source control:

```bash
cd src/Payments.Api
dotnet user-secrets init
dotnet user-secrets set "PaymentProvider:ApiKey" "<key>"
dotnet user-secrets set "PaymentProvider:WebhookSecret" "<secret>"
```

In production these come from environment variables or a secret store (e.g. Azure Key Vault). The app refuses to start without a webhook secret.

### Try a webhook locally

```bash
BODY='{"id":"evt_1","type":"charge.captured","data":{"reference":"<payment reference>","status":"captured"}}'
TS=$(date +%s)
SIG=$(printf "%s.%s" "$TS" "$BODY" | openssl dgst -sha256 -hmac "whsec_local_dev_only" | sed 's/^.* //')
curl -X POST http://localhost:5000/api/webhooks/provider \
  -H "Content-Type: application/json" \
  -H "X-Provider-Signature: t=$TS,v1=$SIG" \
  -d "$BODY"
```

## Not included (on purpose)

SQLite and `EnsureCreated` keep the demo self-contained. A production deployment would use SQL Server or PostgreSQL with EF migrations applied in the release pipeline, a real message broker behind the outbox, and authentication on the public endpoints.
