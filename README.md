# InventoryX

InventoryX is a multi-tenant inventory management and point-of-sale platform for
Ghanaian retailers. Cycle 1 delivers tenant onboarding, catalogue management, stock
control, POS checkout, offline sale synchronization, subscription billing, cash
shifts, purchasing, batch/expiry tracking, dashboards, reports, notifications, and
CSV/XLSX/PDF exports.

## Architecture

- `InventoryX.Domain` — tenant-owned entities and domain state machines.
- `InventoryX.Application` — CQRS requests, validation, authorization, audit, and service contracts.
- `InventoryX.Infrastructure` — EF Core/PostgreSQL, Paystack, SendGrid, exports, and background workers.
- `InventoryX.Presentation` — versioned `/api/v1` controllers, middleware, Swagger, and health checks.
- `tests/` — common fixtures plus application, infrastructure, and presentation tests.

## Cycle 1 Highlights

- Tenant isolation, fixed roles, invitation/PIN access, audit logs, and plan limits.
- Products, variants, categories, locations, ledger-backed stock, transfers, counts, and adjustments.
- POS checkout, split tenders, discounts, holds, returns, receipts, shifts, and Z reports.
- Idempotent offline sync with stock-conflict review.
- Paystack subscriptions, invoices, grace/read-only states, and tenant export.
- Suppliers, purchase orders, receipts, landed costs, FEFO batches, expiry alerts, and reorder suggestions.
- Dashboard, Ghana tax reporting, scheduled reports, notification preferences, and digest delivery.

## Requirements

- .NET 8 SDK
- PostgreSQL 16+ (Supabase, Docker, or local install)
- `dotnet-ef` 9.x for migration commands

## Deploy to Render + Supabase (portfolio demo)

See **[docs/deploy/render.md](docs/deploy/render.md)** for the full guide.

Quick summary:

1. Create a Supabase project and copy the **session mode** Postgres connection string.
2. Deploy to Render using the root [`render.yaml`](render.yaml) (Docker runtime, free tier).
3. Set `ConnectionStrings__DefaultConnection`, `Jwt__SigningKey`, and `Frontend__AllowedOrigins__0` in Render.
4. Set `DEMO_MODE=true` to pre-seed a demo tenant (`demo@inventoryx.dev` / `Demo123!`).
5. Open `https://<your-service>.onrender.com/swagger`.

**Free-tier note**: Render spins down after ~15 minutes of inactivity. The first request after idle may take 30–60 seconds (cold start).

Environment variable template: [docs/deploy/env.example](docs/deploy/env.example).

## Configuration

Use environment variables or user secrets for production credentials. Important
sections in `InventoryX.Presentation/appsettings.json` are:

- `ConnectionStrings:DefaultConnection`
- `Jwt:SigningKey`, `Jwt:Issuer`, and `Jwt:Audience`
- `Paystack:SecretKey`
- `Paystack:WebhookSigningSecret` (separate test/live secret, supplied through server secrets)
- `Paystack:AcceptLegacyWebhookSignature` (temporary migration setting; disable after the new signature header is observed in both environments)
- `Paystack:BaseUrl` and `Paystack:CallbackUrl` (`Paystack__CallbackUrl` in the deployment environment): set the latter to the InventoryMS origin plus `/settings/billing`, for example `https://billing.example/settings/billing`. The local default is `http://localhost:5173/settings/billing`; replace it for every deployment. Card checkout rejects a missing or invalid return URL before contacting Paystack.
- `Billing:EnableCollection` and `Billing:EnableRenewals` (default `false` until the v2 ledger and provider smoke checks pass)
- `Billing:EnablePurging` (default `false`; enables the retention-gated tenant deletion consumer independently of payment collection)
- `Billing:EncryptionKey` (32 random bytes encoded as base64, shared securely across API instances; never rotate without re-encrypting stored authorizations)
- `SendGridKey` (root configuration key), `SenderEmail`, and `SenderName`
- `Frontend:AllowedOrigins`

Never commit real credentials.

Keep Paystack test and live keys in separate deployment environments. The billing
rollout flags guard provider collection and renewals. Verification remains available
while collection is disabled. Legacy v1 billing writes return the documented `410`
migration response. Enable collection only after period-keyed reconciliation and the
merchant smoke matrix pass.

The v1 subscription upgrade, downgrade, cancellation, reactivation, and
payment-method write routes now return `410 Gone` with
`code=billing_api_upgrade_required` and `migrationUrl=/api/v2/billing`.
V1 plan/subscription/invoice reads and billing-contact updates remain available.
The v2 payment journey is being implemented on this feature branch; keep new
collection disabled until that journey and its client have passed release checks.

## Run Locally

With Docker Postgres:

```bash
docker run -d --name inventoryx-pg \
  -e POSTGRES_PASSWORD=postgres \
  -e POSTGRES_DB=InventoryX \
  -p 5433:5432 postgres:16

export ConnectionStrings__DefaultConnection="Host=localhost;Port=5433;Database=InventoryX;Username=postgres;Password=postgres"
export DEMO_MODE=true

dotnet restore InventoryX.sln
dotnet ef database update \
  --project InventoryX.Infrastructure/InventoryX.Infrastructure.csproj \
  --startup-project InventoryX.Presentation/InventoryX.Presentation.csproj
dotnet run --project InventoryX.Presentation/InventoryX.Presentation.csproj
```

Swagger is available at `/swagger`; liveness and readiness probes are available at
`/health/live` and `/health/ready`.

### Subscription billing rollout

The owner-only billing API is published under `/api/v2/billing`. New collection is
guarded by `Billing:EnableCollection` and `Billing:EnableRenewals`, which remain
disabled until Paystack test-mode card/mobile-money smoke, webhook verification,
email delivery, and duplicate-charge monitoring pass. Legacy v1 billing writes are
rejected with the documented migration response; v1 reads remain available during
client migration. Roll back by disabling both flags and preserving the durable
payment-attempt/inbox ledger for reconciliation. Keep `Billing:EnablePurging` disabled
until the staging retention/deletion matrix is verified. The consumer rechecks the
90-day retention floor, accepted owner warning plus seven days, current cancellation,
and outstanding payments in the deletion transaction; other businesses and shared
plan definitions remain intact.

Recovery uses an existing verified card when available, otherwise hosted checkout;
mobile money requires a new owner-approved prompt. Clients can bind the displayed
amount/currency using `expectedTotalAmount` and `expectedCurrency`. A changed price
returns `409` with `code=billing_recovery_quote_changed` before this request prepares
collection. Reuse the action key for uncertain outcomes; use a new key after a
confirmed failure or explicit price review. Pending intent status includes the safe
checkout handoff; terminal responses remove checkout URLs.

Published subscription charges and method-verification amounts use GHS independently
of the business's inventory currency. Scheduled changes retain their confirmed amount
for the first renewal. A cycle switch anchors its new cycle at the effective boundary.
Advance-confirmed renewal extends paid-through coverage; the active plan and cycle
change when that paid period starts. Cancellation follows the confirmed paid-through
boundary, including approval received before the due date while cancellation is pending.

Only successful mail-provider responses record outbox delivery or retention-warning
acceptance. Rejected responses remain retryable and cannot satisfy the purge gate.

Apply the committed inbox/audit redaction and billing concurrency metadata migrations
with the normal deployment workflow. Legacy provider payload and method-command
sensitive details are removed while reference digests, actors and timestamps remain.
Redaction rollback cannot restore discarded private details. Billing row versions are
application-generated in the existing bytea columns.

## Validate

```bash
dotnet build InventoryX.sln --configuration Release
dotnet test InventoryX.sln --configuration Release
```

The API contract source of truth is
`specs/001-inventory-pos-platform/contracts/`. Operational backup and point-in-time
restore guidance is in `docs/operations/backup-restore.md`.

## API Conventions

- Base path: `/api/v1`
- Authentication: bearer JWT with `tenant_id`, role, and location scope claims
- Errors: RFC 7807 problem details
- Pagination: `page` and `pageSize` (maximum 200)
- Concurrency: ETag/`If-Match` for mutable aggregates
- Money and quantities: decimal values; timestamps are UTC

## License

See `LICENSE.md`.
