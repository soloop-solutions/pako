# SEF

Fiscal signing service for Kosovo (ATK SEF). Two hosts share `Sef.Core` and `Sef.Hosting`: `Sef.Cloud` (multi-tenant, Postgres
schema `sef`) and `Sef.Local` (single tenant sidecar of the PAKO desktop, SQLite). The rest of this file describes
`Sef.Cloud` unless a section says Sef.Local; Sef.Local is at the end.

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

## Sef.Local

Sidecar of the PAKO desktop, started and supervised by it (`docs/SEF_CUTOVER.md` section 11). Loopback only, one
tenant, one process per data directory. Same `/v1` API and `SEF_ATK_*` / `SEF_KEY` rules as Sef.Cloud, plus
`PUT /v1/local/tenant` (bind the tenant once) and `POST /v1/local/clock/acknowledge`. There is no credential table and no
`mint-credential`: one token from `SEF_LOCAL_TOKEN` is the only credential and it is tenant-wide.

| Setting | Required | Notes |
| --- | --- | --- |
| `SEF_LOCAL_DATA` | Always | Fully qualified directory; holds `sef.db` and `sef.lock`. |
| `SEF_LOCAL_TOKEN` | Always | `sef_<32 hex>_<43 base64url>`; only its SHA-256 is kept in memory. Pass by env, never argv. |
| `ASPNETCORE_URLS` (or `urls`) | Always | Only `http://127.0.0.1:<port>` entries. `Kestrel:Endpoints` and `HTTP_PORTS`, `HTTPS_PORTS`, `ASPNETCORE_HTTP_PORTS`, `ASPNETCORE_HTTPS_PORTS`, `DOTNET_HTTP_PORTS`, `DOTNET_HTTPS_PORTS` are refused. Port 0 only in Development and Testing. |
| `SEF_KEY` | Every environment except Development | Base64, 32 bytes; same as Sef.Cloud. |
| `SEF_ATK_APPLICATION_ID`, `SEF_ATK_BASE_URL` | Yes | Application id is a positive `ulong`. `SEF_ATK_CA_ROOT_PEM` optional. |
| `Sef:Jobs:Send:Enabled`, `Sef:Jobs:Deadline:Enabled` | No (default true) | Turn the send job and the deadline watch off (tests). |

Startup failures print one line to stderr and exit with a code:

| Exit code | Meaning |
| --- | --- |
| `64` | Config refused (missing or malformed setting, non-loopback URL, bad key or ATK settings). |
| `75` | Another instance holds `<data>/sef.lock`. |
| `78` | `sef.db` has a newer schema than this build, or is not a database. |

CLI (runs before the host is built; no token, key or ATK settings needed; `--data` must be fully qualified):

```bash
Sef.Local snapshot --data <dir> --to <file>
Sef.Local mark-restored --data <dir>
Sef.Local is-pristine --data <dir> [--exclusive]
Sef.Local reset-clock-floor --data <dir> --to <ISO-8601 UTC, e.g. 2026-12-08T09:30:00Z> --reason <text>
```

| Command | Needs `sef.lock` | Writes | Exit codes besides `0` |
| --- | --- | --- | --- |
| `snapshot` | No | The target file only | `1` target exists, missing `sef.db`, SQLite or I/O error; `64` usage |
| `mark-restored` | Yes | `local_settings.RestoredAt`, audit `RegistersRestored` | `1`, `64`, `75`, `78` |
| `is-pristine` | Only with `--exclusive` | Nothing (read-only) | `1` not pristine; `64`; `75` (`--exclusive`); `78` |
| `reset-clock-floor` | Yes | `local_settings.ClockFloor` and `ClockFloorMarks`, audit `ClockFloorReset` | `1` missing `sef.db` or unbound store; `64` usage, `--to` not UTC, later than the current floor or more than 2 min before the newest ATK-accepted coupon; `75`; `78` |

Exit codes: `0` ok (`is-pristine`: pristine), `1` refused, failed or not pristine, `64` usage, `75` lock held, `78` newer
schema. Details of each command: `docs/SEF_CUTOVER.md` section 11.4; `reset-clock-floor` (support only) in 11.5.

Schema: migration `LocalClockFloorOverride` adds the two `local_settings` columns; a store opened by this build makes an
older Sef.Local exit `78`. `mark-restored` and `reset-clock-floor` apply pending migrations (under the lock) before
writing, so an older store from a backup is upgraded.

Thread pool: Sef.Local raises the minimum worker threads to 64 at start (`LocalThreadPool`), because SQLite writers
wait synchronously (busy timeout up to 30 s) and a burst of tills would otherwise starve the pool while it grows.
