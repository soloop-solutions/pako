# SEF

Fiscal signing service for Kosovo (ATK SEF). `Sef.Cloud` is the HTTP host; its tables live in Postgres schema `sef`.

## Configuration

| Setting | Required | Notes |
| --- | --- | --- |
| `ConnectionStrings__Sef` | Production | Postgres connection string. |
| `SEF_KEY` or `SEF_KEY_<ID>` + `SEF_KEY_ACTIVE` | Every environment except Development (Testing runs without it only with `Sef:AllowDevKey=true`) | Base64, 32 bytes. Protects register signing keys. |
| `SEF_ATK_APPLICATION_ID`, `SEF_ATK_BASE_URL` | Production | https, not ATK's test host. `SEF_ATK_CA_ROOT_PEM` optional. |
| `Sef:AllowDevKey` | Never in hosted runs | Allows the built-in dev key outside Development (the test host sets it). Accepted only in Development and Testing; any other environment refuses to start with it. |

The host refuses to start when these are missing.

## Authentication

Every route except `/healthz` and `/openapi/v1.json` needs `Authorization: Bearer <token>`. A token looks like
`sef_<credential id>_<secret>`; only its SHA-256 hash is stored in `sef.api_credentials`.

A credential is either tenant-wide or scoped to one register. A register-scoped credential may issue, read and retry
coupons of its register and lists only that register; creating, verifying, onboarding a register and uploading a
certificate need a tenant-wide credential (403 `Forbidden` otherwise).

## Minting and revoking credentials

```bash
ASPNETCORE_ENVIRONMENT=Development ConnectionStrings__Sef="Host=...;Database=...;Username=...;Password=..." \
  dotnet run --project sef/src/Sef.Cloud -- mint-credential --tenant <tenant guid> [--register <register guid>] [--expires-days <n>]

dotnet run --project sef/src/Sef.Cloud -- revoke-credential --id <credential guid>

dotnet run --project sef/src/Sef.Cloud -- verify-audit --tenant <tenant guid>
```

`mint-credential` prints the token once; store it immediately, it cannot be shown again. Both commands refuse to run
outside the Development environment unless `--allow-production` is passed. Minting and revoking each write a row to the
write-once `sef.audit_events` table, as does onboarding a register (`RegisterOnboarded`, plus `OnboardKeyReplaced` when
`replaceUnreadableKey` was used), creating a register (`RegisterCreated`), uploading a changed certificate
(`CertificateUploaded`), a manual coupon retry (`CouponRetried`), a numbering floor change (`NumberingFloorSet`) and
each read of `GET /v1/coupons/rejected` (`RejectedQueueViewed`, count only).
Do not poll the rejected queue: every read writes an audit row and takes the tenant's audit lock. Read it when a
person opens the queue.

The audit log is hash-chained per tenant: `Sequence` 1..n, `PrevHash` (64 zeros for the first row) and
`Hash = sha256hex(PrevHash|TenantId|Sequence|Kind|At:O|CredentialId|RegisterId|Detail)`, a null rendered as an empty
string. `verify-audit` recomputes the chain and prints `OK` or `Broken at sequence N.` (exit code 1); it is read-only and
runs in any environment. Deleting the newest rows is not detectable.

`--expires-days` (1 to 3650) sets an expiry; an expired credential gets the same 401 as a revoked or unknown one.
`LastUsedAt` is written at most once a minute per credential; a failed or slow (over 2 s) write is logged and never fails
the request. After 10 failed authentications from one client IP (IPv6: the /64 prefix) within
a minute, further failed attempts get 429 `RateLimited` until the minute ends; valid credentials are never limited.
The client IP is the connection's remote address: `X-Forwarded-For` is ignored. Behind a reverse proxy, configure
`ForwardedHeaders` with the proxy as a known proxy, otherwise every caller shares the proxy's address.

## Tenants

There is no tenants table: a tenant exists once a credential names it. For PAKO the tenant id is the PAKO company id.
To connect a company, mint a tenant-wide credential with `mint-credential --tenant <PAKO company id>` and have a PAKO
platform administrator store the token with `PUT api/companies/{companyId}/pos/sef-credential`. PAKO calls
`GET /v1/tenant` (any valid credential; returns `tenantId` and `registerId`, the latter null for a tenant-wide
credential) and refuses a token whose tenant is not that company.
