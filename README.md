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
