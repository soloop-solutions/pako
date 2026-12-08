# SEF Plan 4: Sef.Local and desktop wiring Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Every desktop PAKO main PC issues fiscal coupons through its own Sef.Local (SQLite, one business, key sealed on the machine) that sends to ATK automatically, with the same `/v1` contract, guarantees and tests as Sef.Cloud.

**Architecture:** One core, two hosts. The issuing, numbering, outbox, onboarding and audit logic now in `Sef.Cloud/Services` moves into `Sef.Core` behind an abstract EF context (`SefStoreContext`) and a six-method `ISefStoreDialect`; the `/v1` controllers move into a new `Sef.Hosting` library. `Sef.Cloud` keeps Postgres, its context name and its migration; the new `Sef.Local` is an ASP.NET host on `127.0.0.1` with SQLite (WAL, `synchronous=FULL`), a loopback token and a clock guard. The Electron shell generates and seals the machine secrets, supervises Sef.Local, passes `ATK_*` config, and runs PAKO's embedded API with the new `Sef:Mode=Local`.

**Tech Stack:** .NET 10, ASP.NET Core, EF Core 10.0.11 with Npgsql 10.0.3 and `Microsoft.EntityFrameworkCore.Sqlite` 10.0.11 (new package), xUnit; Electron 45, TypeScript 5.9, vitest 4.

**Spec:** `docs/superpowers/specs/2026-12-07-sef-separation-design.md` sections 5.1, 5.4, 5.6, 5.10 ("Wrong clock while offline"), 7 phase 5. Inputs: `docs/SEF_CUTOVER.md`; Plan 3 (`docs/superpowers/plans/2026-12-08-sef-plan-3-remote-readiness.md`) is the base. Desktop context (read-only, untracked, main checkout): `/Users/erionavdiu/dev/pako/docs/superpowers/specs/2026-11-16-desktop-app-design.md`.

## Preflight

Verified in code at `a8a8133`:

- `Sef.Core` holds only `Keys/` (`IKeyStore.cs:3-13`, `AesGcmKeyStore.cs`) and `Sending/CouponSender.cs` (`SendPolicy`, `AtkRefusalPolicy`, `CouponSender.ApplyResult`). Everything else is Cloud-only: `CouponService.cs:16` (issue, idempotency, request hash `:214-255`), `SefNumbering.cs:9-52`, `RegisterStore.cs:19`, `CouponDispatcher.cs:14`, `CouponSendJob.cs:7`, `OnboardingService.cs:13`, `SefAtkOptions.cs:6`, `Data/AuditChain.cs:8`, all on `SefDbContext`.
- Postgres-only spots (the whole dialect surface): idempotency conflict by `PostgresException` constraint name `CouponService.cs:79`; numbering `pg_advisory_xact_lock` `SefNumbering.cs:44-45`; per-coupon send lock `pg_try_advisory_lock` `CouponDispatcher.cs:16-40`; onboarding lock `OnboardingService.cs:318-352`; outbox claim `UPDATE sef.coupons ... FOR UPDATE SKIP LOCKED RETURNING *` `CouponSendJob.cs:38-49`; audit lock `AuditChain.cs:38`; schema `sef` `SefDbContext.cs:19`.
- The Cloud send lock is **per coupon** (`sef-send:{tenant}:{coupon}`), not per register as spec 5.4.2 says. Kept as is.
- Not built anywhere in SEF today: the clock check, 24 h/36 h alerts and an Overdue state. Only `CouponSendJob.cs:66-70` logs a warning for claimed coupons past `SendBy`; `CouponState` (`Entities.cs:3-11`) has no Overdue. Cloud signs with its own clock (`CouponService.cs:145`). These are new in this plan, not preserved.
- Write-once trigger guards 17 named columns, `InitialSefSchema.cs:262-296`; audit and certificate tables have their own triggers `:311-345`.
- Audit hash uses `At.ToString("O")` (`AuditChain.cs:27`): a `DateTime` read back with `Kind=Unspecified` hashes differently. SQLite returns `Unspecified`, so the Local context must force UTC on read.
- Token shape `^sef_[0-9a-f]{32}_[A-Za-z0-9_-]{43}$` (`backend/Pako.Api/Services/Sef/SefCredentialStore.cs:49-50`).
- PAKO: `SefModeOptions.cs:31-35` refuses Remote outside Development without `Sef:AllowRemote`; `:45-47` allows http only to loopback in Development. Three `sefMode?.Mode == SefMode.Remote` branches in `PosController.cs:209,316,373`. `AtkOnboard` never forwards `ReplaceUnreadableKey` (`PosController.cs:381-382`). A second link of an already existing SEF branch/POS returns `PosSefRegisterConflict` (`:662-667`). `HttpSefGateway.HoldsKeysLocally => false` drives SefManaged and the till-signed refusal (`PosService.cs:197,1126,1239-1250`). `Pako.Api` references `Sef.Core` (`Pako.Api.csproj:28`) and uses only `Sef.Core.Keys`; its EF versions equal SEF's (10.0.11, Npgsql 10.0.3).
- Desktop: `apps/desktop/src/api.ts:26-41` passes no `Sef__*` and no `ATK_*` and runs `ASPNETCORE_ENVIRONMENT=Production`; PAKO's strict fiscal config is off for desktop (`backend/Pako.Api/Program.cs:161`), so InProcess onboarding fails on the missing fiscal key (`PosController.cs:404`, 503). `Supervisor` restarts a child once, then `main.ts` calls `shutdown.fail` (`supervisor.ts:107-120`, `main.ts` near 855). `config.ts:84-87` falls back to plaintext when `safeStorage` is unavailable. Backups are `pg_dump` + manifest only (`backup.ts:177-197`, `manifest.ts:12-13`). The build publishes only the API (`scripts/build-desktop.mjs:57-58`; `electron-builder.yml` extraResources `api`, `pg`). The uninstaller's "No" deletes `%APPDATA%\PAKO` (`build/installer.nsh`). Till mode: a till PC has no database and opens the main PC's till (`tillMode.ts:5-8`).
- Tests: SEF suite 308 tests (`docs/SEF_CUTOVER.md` section 9), `SefDatabase.cs` reads `PAKO_TEST_POSTGRES_CONNECTION`. Desktop: `pnpm --filter @pako/desktop test` (vitest, `src/**/*.test.ts`); build scripts: `pnpm test:desktop-scripts`. `~/dev/sef` HEAD `5e05a14` is in sync with in-repo `sef/` (`git log ced038f..HEAD -- sef` is empty).

Unknown, pinned by a test or an `[ERION]` step:

- Whether `Microsoft.Data.Sqlite` transactions are `BEGIN IMMEDIATE` by default: not relied on; the dialect opens them explicitly (Task 5 test).
- Whether `Environment.TickCount64` keeps counting through Windows sleep and hibernate (Task 7 design depends on it; `[ERION]` E3).
- Whether ATK accepts a repeated send of the same coupon (blocker (ix)); Local sends at least once exactly like Cloud.
- Whether ATK accepts this Desktop Windows form (Sef.Local inside the PAKO installer) as the certified SEF.

## Decisions made (Erion to check)

1. **Shared engine in `Sef.Core`, controllers in a new `Sef.Hosting`.** `SefStoreContext` (abstract, shared model and audit-chained `SaveChanges`) plus `ISefStoreDialect` (write transaction, numbering lock, audit lock, try-lock, outbox claim, unique-violation test). Why: one copy of fiscal logic, Cloud keeps `Sef.Cloud.Data.SefDbContext` and its migration. Cost if wrong: Sef.Core now carries EF Core, which PAKO also loads through its `Sef.Core` reference (same versions today); a host feature the dialect cannot express needs a new dialect method.
2. **Local key custody = the existing `AesGcmKeyStore`, master key generated per machine by Electron, sealed with `safeStorage` (DPAPI on Windows), given to Sef.Local only as `SEF_KEY` in its child environment.** Why: one tested crypto path, frozen `fk1.` blob format, testable on macOS. The key never leaves the machine and is never in a backup. Cost if wrong: if ATK or an auditor wants each register key sealed by DPAPI itself, add `DpapiKeyStore : IKeyStore` and re-onboard (about a day).
3. **PAKO gets `Sef:Mode=Local`, not Remote plus `Sef:AllowRemote`.** Local requires `Desktop:Enabled=true`, an `http://127.0.0.1:<port>/` base URL and `Sef:LocalToken`; `Sef:AllowRemote` is not consulted and never set. Why: AllowRemote gates the hosted cutover with its own open blockers; a loopback SEF is the desktop's only fiscal path, and the real production gate there is the ATK production config Erion bakes into a release build (Task 14). Cost if wrong: one more flag check and test.
4. **One tenant per Sef.Local, bound on the first register link** (`PUT /v1/local/tenant`, PAKO company id); another company is refused. Cost if wrong: multi-company POS on one PC needs per-tenant tokens later (rows already carry `TenantId`).
5. **A restore never rolls `sef.db` back.** If the live `sef.db` exists it is kept; only when it is missing is the backup's copy placed and every register in it frozen (issuing refused, sending continues); the operator onboards a new till number. Why: an older `sef.db` would reissue coupon ids ATK already holds. Cost: friction after a lost disk, matching spec 5.9 ("a dead machine is replaced by onboarding a new register").
6. **Overdue is derived, not stored:** bands by age (24 h, 36 h, `SendBy` passed) served by `GET /v1/outbox/status` on both hosts and logged by a watchdog job. Why: no Cloud schema, trigger or contract-enum change. Cost: a report that wants Overdue as a state computes it.
7. **Clock guard in Local only** (Cloud registers a no-op): refuse when the clock is behind the tenant's last coupon, when wall time and monotonic time diverge by more than 2 min within the process, or when ATK's `Date` differs by more than 5 min. Cost: a false refusal after sleep if `TickCount64` misbehaves (E3), and sales stop if ATK's own clock is wrong.
8. **Sef.Local failure does not stop the desktop app:** up to 5 restarts with backoff, then a notification; PAKO keeps running in Local mode and refuses fiscal sales with its existing "fiscal service unreachable" message. The PAKO mode follows "fiscal enabled on this PC" (sealed secrets + bundled ATK config), never Sef.Local's health.
9. **Automatic sending on desktop** reverses the desktop design doc's "Submit to ATK" click (the 48 h rule needs it). The untracked design doc in the main checkout is Erion's to update.
10. **No Electron onboarding wizard.** The existing PAKO register page drives onboarding through PAKO's endpoints; this plan only adds the `ReplaceUnreadableKey` path a lost key needs. Sef.Local runs on the main PC only; LAN till PCs issue through it, each its own register.

## Global Constraints

- No inline or function-level code comments. Short commit messages, no Co-Authored-By, no attribution lines, never `--no-verify`.
- Stage files by name; run `git diff --cached --ignore-all-space --stat` before every commit; never `git add -A` or `git add .`.
- `Sef.*` projects never reference `Pako.*`. `Sef.Fiscal.Xk` keeps `Google.Protobuf` as its only package. A new NuGet package is named in the commit body.
- Golden coupon bytes never change (`Golden/*.json`, `FiscalCouponGoldenTests`, `PosFiscalGoldenTests`; never `GOLDEN_UPDATE`). Key blob `fk1.<keyId>.<nonce>.<ct>.<tag>` and AAD `pako-fiscal-key:` are frozen.
- Cloud behaviour is byte-identical through Tasks 2-3: the Task 1 pins and all 308 existing SEF tests pass unchanged except `using` lines.
- Migrations: Sef.Cloud has one `InitialSefSchema`; regenerate it only if a task's `has-pending-model-changes` is not clean (delete its three files by hand, `dotnet ef migrations add InitialSefSchema`, carry the trigger SQL verbatim, `pg_dump --schema-only` diff empty). Never `dotnet ef migrations remove`. Sef.Local gets one `InitialLocalSchema`, regenerated the same way. PAKO's unmerged `AddSefRemoteSupport` is not touched (this plan adds no PAKO table).
- Never set `Sef:AllowRemote`; no production change; never drop `fiscal_documents`, `pos_registers.EncryptedPrivateKeyPem` or `PAKO_FISCAL_KEY*`; no merge, no push.
- Tokens, `SEF_KEY` and private keys never appear in a response, log line, exception message, audit detail, backup or test output.
- Localization additive: new PAKO keys in `ErrorMessages.resx` and `ErrorMessages.sq.resx`; web keys in EN and SQ; never rename a key. Money math never in the browser.
- Tests: `PAKO_TEST_POSTGRES_CONNECTION="Host=localhost;Port=5434;Database=pako_dev;Username=postgres;Password=postgres"`. SEF: `dotnet test sef/tests/Sef.Tests/Sef.Tests.csproj` and `dotnet test sef/tests/Sef.Local.Tests/Sef.Local.Tests.csproj`. PAKO: `dotnet test backend/Pako.Tests/Pako.Tests.csproj --filter "<filter>"` (known failure `Order_NetTotal_EqualsTheTaxTableAndTheCouponsTotalNoTax_ForSaleReturnAndCancel` is not a regression). Web: `pnpm --filter web test`. Desktop: `pnpm --filter @pako/desktop test` and `typecheck`; build scripts `pnpm test:desktop-scripts`.
- Every `sef/` change is mirrored into `~/dev/sef` (Task 16).

## Review Focus

1. **Sale committed but receipt lost, or issued twice across processes.** Sef.Local is killed right after answering, or the till retries after a restart, or a second Sef.Local starts on the same folder: the coupon survives, the retry gets the same coupon, the second process never issues. Pinned by Task 8 `Crash_KillAfterIssueResponse_CouponSurvivesRestart`, `Restart_SameIdempotencyKey_ReturnsSameCoupon`, `SecondProcess_SameDataDir_RefusedByLock`.
2. **Restore reissues numbers or loses the key.** Restoring an older backup must not lower numbering; a backup carried to another PC must not sign. Pinned by Task 13 `restore keeps a live sef.db`, Task 7 `Restored_IssueRefused_RegisterRestored_SendingContinues`, Task 11 `unreadable secrets are set aside, never overwritten`.
3. **Clock moved backwards or jumped while offline.** Pinned by Task 7 `Clock_BehindLastCoupon_Refused_ClockRejected`, `Clock_JumpBeyondTolerance_Refused_UntilCorrected`; sleep/hibernate by `[ERION]` E3.
4. **Outbox starvation.** A rejected or permanently failing coupon must not stop younger ones; a rejected coupon is never retried by the job and never dropped. Pinned by Task 4 `Outbox_PoisonCouponDoesNotStarveOthers`, `Outbox_Rejected_GoesToQueue_NeverRetried` on both hosts.
5. **SQLite locking under concurrent tills.** Several tills selling while the sender waits on a slow ATK: no `SQLITE_BUSY`, gapless numbers, no sale blocked by the sender. Pinned by Task 4 `Issue_TwentyConcurrent_GaplessCouponIdsAndDailyNumbers`, `Outbox_AtkHangs_IssueStillReturnsFast` on both hosts.

---

### Task 1: Pin Cloud behaviour before moving code

Owner: backend-dev (sonnet).

**Files:**
- Create: `sef/tests/Sef.Tests/CloudParityTests.cs`, `sef/tests/Sef.Tests/Golden/cloud-scenario.json`, `sef/tests/Sef.Tests/Golden/openapi-v1.json`.

**Interfaces:**
- Produces: the golden files later tasks must leave unchanged; `CloudParityTests.Normalize(JsonNode)` masking `id`, `verificationNo`, `signature`, `qrCode`, `details` and `hash`/`prevHash` values to `"*"`.

- [ ] **Step 1:** Write `Scenario_TranscriptMatchesGolden`: fixed clock `2026-12-01T09:00:00Z`, `FakeAtk` scripted Accepted, 503, 400; onboarded register seeded through the store; calls in order: issue sale, replay same key, same key other payload (409), issue cancel, list, by-key, rejected list, retry, run the send job three times with the clock advanced 0, 61 s, 6 min, numbering floor PUT; records each HTTP status and normalized body, then the coupons' `State`, `Attempts`, `NextRetryAt`, transmission log `Result`/`AttemptNumber` and the audit `Sequence`/`Kind` list. Compares with `Golden/cloud-scenario.json`; when the file is absent and `PARITY_RECORD=1`, writes it.
- [ ] **Step 2:** Write `OpenApi_MatchesGolden` against `/openapi/v1.json` (same record switch).
- [ ] **Step 3:** Run `PARITY_RECORD=1 dotnet test sef/tests/Sef.Tests/Sef.Tests.csproj --filter CloudParityTests`, inspect both files by hand (no secrets, masks applied), then run without the variable twice: PASS both times (proves determinism).
- [ ] **Step 4:** Full SEF suite: 310 pass.
- [ ] **Step 5:** Commit `test(sef): pin cloud behaviour`.

### Task 2: Store abstraction in Sef.Core

Owner: backend-dev (opus).

**Files:**
- Create: `sef/src/Sef.Core/Store/SefStoreContext.cs`, `ISefStoreDialect.cs`, `Entities.cs` (moved from `Sef.Cloud/Data/Entities.cs`), `AuditChain.cs` (moved), `SignedColumns.cs`; `sef/src/Sef.Cloud/Data/NpgsqlStoreDialect.cs`.
- Modify: `sef/src/Sef.Core/Sef.Core.csproj` (add `Microsoft.EntityFrameworkCore.Relational` 10.0.11), `sef/src/Sef.Cloud/Data/SefDbContext.cs`, every Cloud service using the moved types or the Postgres SQL, test `using` lines.
- Test: `sef/tests/Sef.Tests/StoreDialectTests.cs`.

**Interfaces:**
- Produces (namespace `Sef.Core.Store`): entities `SefRegister`, `SefRegisterCertificate`, `SefCoupon`, `SefTransmissionLog`, `SefApiCredential`, `SefAuditEvent`, enums `CouponState`, `SefTransmissionResult`, `AuditKinds` (unchanged members).
- `public abstract class SefStoreContext : DbContext` with the six `DbSet`s, `protected SefStoreContext(DbContextOptions options)`, `public abstract ISefStoreDialect Dialect { get; }`, the shared model (today's `OnModelCreating` minus `HasDefaultSchema`) and today's audit-chained `SaveChanges`/`SaveChangesAsync`.
- `public interface ISefStoreDialect`:
  - `Task<IDbContextTransaction> BeginWriteAsync(SefStoreContext db, CancellationToken ct)`
  - `Task LockNumberingAsync(SefStoreContext db, Guid tenantId, int branch, int pos, CancellationToken ct)`
  - `Task LockAuditChainAsync(SefStoreContext db, Guid tenantId, CancellationToken ct)`
  - `Task<IAsyncDisposable?> TryAcquireAsync(SefStoreContext db, string key, CancellationToken ct)` (null = held elsewhere; dispose releases)
  - `Task<List<SefCoupon>> ClaimDueAsync(SefStoreContext db, DateTime now, DateTime lease, int batch, CancellationToken ct)`
  - `bool IsUniqueViolation(DbUpdateException ex, string indexName)`
- `SignedColumns.Coupons` (`IReadOnlyList<string>`, the 17 trigger columns in trigger order).
- `NpgsqlStoreDialect.Instance`: SQL and lock keys copied verbatim (`{tenant}:{branch}:{pos}`, `sef-audit:{tenant}`, `sef-send:...`, `sef-onboard:...`). `SefDbContext(DbContextOptions<SefDbContext>)` keeps its name and namespace, adds `HasDefaultSchema("sef")`, `Dialect => NpgsqlStoreDialect.Instance`.

- [ ] **Step 1:** Write `CloudTrigger_GuardsExactlySignedColumns` (parses the column names out of `InitialSefSchema.cs` trigger SQL and compares with `SignedColumns.Coupons`) and `NpgsqlDialect_TryAcquire_SecondCallerGetsNull_ReleasedOnDispose`. Run: compile FAIL.
- [ ] **Step 2:** Implement; services keep their logic, only the six spots call `db.Dialect`.
- [ ] **Step 3:** `dotnet ef migrations has-pending-model-changes --project sef/src/Sef.Cloud` against a scratch DB: clean, or regenerate per Global Constraints with an empty `pg_dump --schema-only` diff (record which in the commit body). Drop the scratch DB.
- [ ] **Step 4:** SEF suite: all pass, `CloudParityTests` unchanged. PAKO filter `Sef|Gateway|Golden|PosFiscal`: pass.
- [ ] **Step 5:** Commit `refactor(sef): store abstraction in core`.

### Task 3: Engine into Sef.Core, controllers into Sef.Hosting

Owner: backend-dev (opus).

**Files:**
- Move to `sef/src/Sef.Core/`: `Issuing/CouponService.cs`, `Issuing/SefNumbering.cs`, `Issuing/RegisterStore.cs`, `Sending/CouponDispatcher.cs`, `Sending/CouponSendJob.cs`, `Onboarding/OnboardingService.cs`, `Atk/SefAtkOptions.cs`, `SefProblemException.cs`, `Tenancy.cs` (`ITenantAccessor`, `ICredentialScope` only).
- Create: `sef/src/Sef.Hosting/Sef.Hosting.csproj` (`Microsoft.NET.Sdk`, `FrameworkReference Microsoft.AspNetCore.App`, refs Core, Contracts, Fiscal.Xk, package `Microsoft.AspNetCore.OpenApi` 10.0.5), `SefHosting.cs`; move `Controllers/*.cs`, `ProblemMiddleware.cs`, `HttpTenantAccessor`, `SefClaims`, `SefPolicies` there.
- Modify: `sef/src/Sef.Cloud/Program.cs`, `Sef.Cloud.csproj`, `sef/Sef.slnx`, test `using` lines.

**Interfaces:**
- Consumes: Task 2 types. Services take `SefStoreContext` where they took `SefDbContext`.
- Produces: `IServiceCollection AddSefEngine(this IServiceCollection s, IConfiguration config, SefAtkOptions atk)` (registers `TimeProvider.System`, `IFiscalNumbering`, `CouponIssuer` with `Sef:SignatureEncoding`, `RegisterStore`, `CouponService`, `CouponDispatcher`, `OnboardingService`, `CouponSendJob` hosted, the `AtkFiscalClient` HttpClient exactly as `Program.cs:59-71`, and returns the `IHttpClientBuilder` through an `out` parameter so a host can add a handler) and `IMvcBuilder AddSefV1Controllers(this IServiceCollection s)` (controllers from `Sef.Hosting`, the `InvalidModelStateResponseFactory`, `HttpTenantAccessor` scopes). The host registers `SefStoreContext` as its own context and its own authentication.

- [ ] **Step 1:** Move with `git mv` so history follows; no logic change except two required by Task 2's review: (a) `OnboardingService.CreateAsync` catches `Npgsql.PostgresException` at `:51`, which Sef.Core cannot reference; route it through `db.Dialect.IsUniqueViolation(ex, "IX_registers_TenantId_Branch_Pos")` (equivalent on Cloud: the other unique keys in that save are a new Guid key and audit `(TenantId, Sequence)` under the audit lock); (b) replace `Database.BeginTransactionAsync` with `Dialect.BeginWriteAsync` at `CouponService.cs:68`, `OnboardingService.cs:62` and `SefStoreContext.cs:105` (identical on Npgsql, required for SQLite's `BEGIN IMMEDIATE`). Build both hosts' dependents.
- [ ] **Step 2:** SEF suite: 310 pass, `CloudParityTests` (scenario and OpenAPI) unchanged. PAKO filter `Sef|Gateway|Golden|PosFiscal`: pass.
- [ ] **Step 3:** Commit `refactor(sef): engine in core, v1 controllers in hosting`.

### Task 4: Host conformance suite (Cloud first)

Owner: qa-engineer (sonnet).

**Files:**
- Create: `sef/tests/Sef.Conformance/ISefHost.cs`, `SefHostConformance.cs`, `FakeAtk.cs` (moved from `Sef.Tests`, linked back); `sef/tests/Sef.Tests/CloudConformanceTests.cs`, `CloudHost.cs`.
- Modify: `sef/tests/Sef.Tests/Sef.Tests.csproj` (`<Compile Include="..\Sef.Conformance\**\*.cs" />`).

**Interfaces:**
- Produces: `public interface ISefHost : IAsyncDisposable { Guid TenantId { get; } HttpClient Client { get; } FakeAtk Atk { get; } void SetNow(DateTimeOffset now); Task<Guid> OnboardedRegisterAsync(int branch, int pos); Task RunSendOnceAsync(); Task<T> WithStoreAsync<T>(Func<SefStoreContext, Task<T>> work); }` and `public abstract class SefHostConformance { protected abstract Task<ISefHost> StartAsync(); }` holding the tests. The host's clock is a settable `TimeProvider`.

- [ ] **Step 1: Tests in `SefHostConformance`:** `Issue_SameKeySamePayload_ReturnsSameCoupon`, `Issue_SameKeyDifferentPayload_409_DuplicateKeyDifferentPayload`, `Issue_TwentyConcurrent_GaplessCouponIdsAndDailyNumbers` (20 parallel POSTs, ids `first..first+19`, daily `1..20`, all 201/200), `Issue_StartsAboveNumberingFloor_FloorNeverLowered`, `Coupon_UpdateOfSignedColumn_Refused` (Theory over `SignedColumns.Coupons`, raw SQL update), `Coupon_Delete_Refused`, `AuditEvent_UpdateOrDelete_Refused`, `AuditChain_VerifiesAfterReload` (5 audited actions, fresh context, `AuditChain.VerifyAsync` returns null), `Outbox_SendsOldestFirst_BacksOff_1_5_15_60`, `Outbox_Rejected_GoesToQueue_NeverRetried` (400 once; ten more job runs send nothing; `GET /v1/coupons/rejected` lists it), `Outbox_PoisonCouponDoesNotStarveOthers` (ATK answers 500 for the oldest coupon forever; the next 25 are Accepted within the same and the following run), `Outbox_AtkHangs_IssueStillReturnsFast` (ATK delays 5 s; a sale issued during the send returns in under 1 s), `Training_NeverSent`.
- [ ] **Step 2:** `CloudConformanceTests : SefHostConformance` with `CloudHost` built on `SefApi`. Run the SEF suite: every conformance test passes on Cloud (they describe existing behaviour); a failure is a Cloud bug to stop and report, not to paper over.
- [ ] **Step 3:** Commit `test(sef): host conformance suite on cloud`.

### Task 5: Signing guard hook, deadline watch, outbox status

Owner: backend-dev (sonnet).

**Files:**
- Create: `sef/src/Sef.Core/Signing/ISigningGuard.cs` (+ `NoSigningGuard`), `sef/src/Sef.Core/Sending/DeadlineWatch.cs`, `DeadlineWatchJob.cs`; `sef/src/Sef.Hosting/Controllers/OutboxController.cs`; `sef/tests/Sef.Tests/Fixtures/outbox-status-response.json`.
- Modify: `CouponService.cs` (guard call), `SefHosting.cs` (`NoSigningGuard` default via `TryAddSingleton`), `Sef.Contracts/V1.cs`, `Sef.Client/SefClient.cs`, `SefHostConformance.cs`, `sef/tests/Sef.Tests/ContractFixtureTests.cs`.

**Interfaces:**
- `public interface ISigningGuard { Task EnsureCanSignAsync(SefStoreContext db, SefRegister register, DateTimeOffset now, CancellationToken ct); void Signed(DateTimeOffset issuedAt); }`. `CouponService` calls `EnsureCanSignAsync` for non-training coupons after `GetUsableAsync` and before `issuer.IssueAsync`, inside the write transaction; `Signed` after commit.
- `public enum DeadlineBand { OnTime, Past24h, Past36h, Overdue }`; `DeadlineWatch.Band(DateTime issuedAt, DateTime? sendBy, DateTime now)`: Overdue when `sendBy <= now`, else Past36h when age >= 36 h, Past24h when age >= 24 h. `DeadlineWatch.StatusAsync(SefStoreContext db, Guid tenantId, Guid? registerId, DateTime now, CancellationToken ct) -> OutboxStatusResponse` (Pending state only, Training excluded).
- Contract: `public record OutboxStatusResponse(int Pending, DateTimeOffset? OldestPendingIssuedAt, int Past24h, int Past36h, int Overdue, int Rejected);` route `GET /v1/outbox/status` (any credential, register-scoped sees its register, no audit row); `SefClient.GetOutboxStatusAsync(CancellationToken)`.
- `DeadlineWatchJob`: every 10 min (config `Sef:Jobs:Deadline:Enabled`, default true), per tenant logs Past24h Warning, Past36h Error, Overdue Critical, Rejected Warning, ids and counts only.

- [ ] **Step 1: Failing tests:** conformance `OutboxStatus_BandsAt24h_36h_48h` (coupons issued at now-23h, -25h, -37h, -49h, one rejected: `Pending 4, Past24h 1, Past36h 1, Overdue 1, Rejected 1`), `OutboxStatus_RegisterScopedCredential_SeesOnlyItsRegister` (Cloud only); `DeadlineWatchTests.Band_Boundaries` (Theory at 23:59:59, 24:00:00, 35:59:59, 36:00:00, `SendBy` exactly now); `SigningGuard_RefusalStopsIssue_NoCouponRow` (test guard throwing `SefProblemException`); fixture test for `outbox-status-response.json`; `SefClient_GetOutboxStatus`.
- [ ] **Step 2:** Run SEF suite; FAIL.
- [ ] **Step 3:** Implement. `CloudParityTests.Scenario` unchanged; regenerate only `Golden/openapi-v1.json` and say so in the commit body (additive path).
- [ ] **Step 4:** SEF suite: pass.
- [ ] **Step 5:** Commit `feat(sef): outbox status and signing guard hook`.

### Task 6: Sef.Local store on SQLite

Owner: db-specialist (opus).

**Files:**
- Create: `sef/src/Sef.Local/Sef.Local.csproj` (`Microsoft.NET.Sdk.Web`; packages `Microsoft.EntityFrameworkCore.Sqlite` 10.0.11, `Microsoft.EntityFrameworkCore.Design` 10.0.11 private; refs Core, Hosting, Contracts, Fiscal.Xk), `Data/LocalDbContext.cs`, `Data/LocalSettings.cs`, `Data/SqliteStoreDialect.cs`, `Data/SqlitePragmas.cs`, `Data/LocalSchemaSql.cs`, `Data/Migrations/*_InitialLocalSchema.*`; `LocalProgram.cs` (`public sealed class LocalProgram { public static Task<int> Main(string[] args) }` in namespace `Sef.Local`, no top-level statements, so `Pako.Tests` can later reference Sef.Local without a second global `Program`; here it only migrates the database, Task 6b makes it the host); `sef/tests/Sef.Local.Tests/Sef.Local.Tests.csproj`, `LocalStore.cs`, `LocalStoreTests.cs`.
- Modify: `sef/Sef.slnx`.

**Interfaces:**
- `LocalDbContext(DbContextOptions<LocalDbContext>) : SefStoreContext`, `Dialect => SqliteStoreDialect.Instance`, plus `DbSet<LocalSettings> Settings` (table `local_settings`, single row `Id = 1`, `Guid? TenantId`, `DateTime? BoundAt`, `DateTime? RestoredAt`). After the base model: every `DateTime`/`DateTime?` property gets a converter that reads back `Kind=Utc`; `BusinessId`, `ApplicationId`, `AtkTransactionNo` map `HasConversion<string>()`.
- `static string LocalDbContext.ConnectionString(string dataDirectory)` -> `Data Source=<dir>/sef.db;Default Timeout=30;Pooling=True`.
- `SqlitePragmas : DbConnectionInterceptor` runs `PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;` on every opened connection.
- `SqliteStoreDialect`: `BeginWriteAsync` opens `BEGIN IMMEDIATE` explicitly (`SqliteConnection.BeginTransaction(deferred: false)` + `UseTransactionAsync`); `LockNumberingAsync` and `LockAuditChainAsync` assert an open transaction and do nothing else (the immediate transaction is the lock); `TryAcquireAsync` is a process-wide keyed `SemaphoreSlim(1)` map (single process is guaranteed by Task 6b's lock file); `ClaimDueAsync` runs the Cloud SQL's SQLite form (`UPDATE coupons SET "NextRetryAt" = @lease WHERE "Id" IN (SELECT "Id" FROM coupons WHERE "State" = 'Pending' AND ("NextRetryAt" IS NULL OR "NextRetryAt" <= @now) ORDER BY "SendBy", "IssuedAt" LIMIT @batch) RETURNING *`) inside `BeginWriteAsync`, committed before returning; `IsUniqueViolation` = `SqliteException` extended code 2067 and the message names the index's columns.
- `LocalSchemaSql`: write-once triggers built from `SignedColumns.Coupons` (`BEFORE UPDATE ON coupons WHEN OLD."X" IS NOT NEW."X" OR ... BEGIN SELECT RAISE(ABORT, 'coupons is write-once: the signed fields cannot be changed'); END`), `BEFORE DELETE ON coupons`, and update/delete triggers on `register_certificates` and `audit_events`, plus `local_settings` `TenantId` set-once trigger. The migration calls these constants.

- [ ] **Step 1: Failing tests** (`LocalStoreTests`, temp directory per test): `Pragmas_WalAndSynchronousFull_OnEveryConnection`, `Model_NoPendingChanges` (`HasPendingModelChanges()` false), `Triggers_PresentForCouponsCertificatesAuditSettings`, `Ulong_MaxValue_RoundTrips`, `DateTimes_ReadBackAsUtc`, `BeginWrite_IsImmediate_SecondWriterWaitsNotBusy`, `ClaimDue_OldestFirst_LeaseCommittedBeforeReturn`, `TryAcquire_SameKeyTwice_SecondNull_ReleasedOnDispose`, `UniqueViolation_IdempotencyIndex_Recognised`, `TenantId_SetOnce`.
- [ ] **Step 2:** Run `dotnet test sef/tests/Sef.Local.Tests/Sef.Local.Tests.csproj`; FAIL.
- [ ] **Step 3:** Implement; generate `InitialLocalSchema` with `SEF_LOCAL_DESIGN_DB` pointing at a scratch file; delete the file.
- [ ] **Step 4:** Both SEF suites pass.
- [ ] **Step 5:** Commit `feat(sef): sqlite store for sef.local` (body names the new package).

### Task 6b: Sef.Local host

Owner: backend-dev (sonnet).

**Files:**
- Create: `sef/src/Sef.Local/` `LocalOptions.cs`, `InstanceLock.cs`, `Auth/LocalTokenAuthenticationHandler.cs`, `Controllers/LocalTenantController.cs`; `sef/tests/Sef.Local.Tests/LocalHost.cs`, `LocalConformanceTests.cs`, `LocalHostTests.cs`.
- Modify: `sef/src/Sef.Local/LocalProgram.cs` (becomes the host), `Sef.Contracts/V1.cs` (`LocalTenantRequest`, problem codes), `Sef.Client/SefClient.cs`, `Sef.Local.Tests.csproj` (compile `Sef.Conformance`), `sef/src/Sef.Core/Store/Entities.cs` (`AuditKinds.TenantBound`).

**Interfaces:**
- Config: `SEF_LOCAL_DATA` (required directory), `SEF_LOCAL_TOKEN` (required, token shape above), `SEF_KEY` (required outside Development, same parser as Cloud with `envPrefix: "SEF_KEY"`, no dev fallback outside Development), `SEF_ATK_*` (strict when `IsProduction()`), `ASPNETCORE_URLS` must contain only `http://127.0.0.1:<port>` entries, `Sef:Jobs:Send:Enabled` default true.
- Startup refusals, each a non-zero exit with a one-line message: missing or malformed token (exit 64), non-loopback URL (64), `InstanceLock.TryAcquire(dataDir)` fails on `<dir>/sef.lock` opened `FileShare.None` (exit 75). Then `Database.MigrateAsync()`.
- Auth: Bearer equal to `SEF_LOCAL_TOKEN`, compared as SHA-256 hashes with `CryptographicOperations.FixedTimeEquals`; claims tenant = `local_settings.TenantId` (absent when unbound), credential = the token's credential id; tenant-wide (no register claim). Unbound: every authenticated route except `GET /v1/tenant` and `PUT /v1/local/tenant` answers 409 `TenantUnbound`.
- `PUT /v1/local/tenant` body `LocalTenantRequest(Guid TenantId)` returns `TenantResponse`; same tenant again 200; another tenant 409 `TenantTaken`; binding writes audit `TenantBound`. Route mapped only in Sef.Local.
- `ProblemCodes` add `TenantUnbound`, `TenantTaken`, `ClockRejected`, `RegisterRestored`.
- `SefClient.BindLocalTenantAsync(Guid tenantId, CancellationToken)`.
- `LocalHost : ISefHost` runs `WebApplicationFactory<LocalProgram>` on a temp directory, `Testing` environment, `Sef:AllowDevKey=true`, send job disabled, bound tenant.

- [ ] **Step 1: Failing tests:** `LocalConformanceTests : SefHostConformance` (whole suite on Local); `LocalHostTests`: `Auth_WrongToken_401`, `Unbound_Issue_409_TenantUnbound`, `Bind_SameTenantTwice_Ok_OtherTenant_409_TenantTaken`, `Bind_Audited_ChainVerifies`, `NonLoopbackUrl_RefusesToStart`, `MissingToken_RefusesToStart`, `SecondInstance_SameDataDir_RefusesToStart`, `OpenApi_LocalServesEveryCloudV1Path` (paths of `Golden/openapi-v1.json` are a subset of Local's), `Token_NeverLogged` (captured logs), `LocalTenant_NotServedByCloud_404` (in `Sef.Tests`), `SefClient_BindLocalTenant`.
- [ ] **Step 2:** Run both suites; FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Both suites pass; Cloud parity unchanged.
- [ ] **Step 5:** Commit `feat(sef): sef.local host on loopback`.

### Task 7: Local clock guard, restored registers, CLI

Owner: backend-dev (opus).

**Files:**
- Create: `sef/src/Sef.Core/Signing/ClockGuard.cs`, `IMonotonicClock.cs` (+ `TickCountClock`); `sef/src/Sef.Local/LocalSigningGuard.cs`, `AtkDateObserver.cs`, `LocalCli.cs`, `SchemaGuard.cs`; `sef/tests/Sef.Local.Tests/ClockGuardTests.cs`, `RestoreTests.cs`, `LocalCliTests.cs`.
- Modify: `sef/src/Sef.Local/LocalProgram.cs`, `AuditKinds` (`ClockRefused`, `RegistersRestored`).

**Interfaces:**
- `ClockGuardOptions { TimeSpan BackwardsTolerance = 1 s; TimeSpan JumpTolerance = 2 min; TimeSpan AtkDriftLimit = 5 min; TimeSpan AtkReanchorWithin = 2 min }`.
- `ClockGuard(TimeProvider wall, IMonotonicClock mono, ClockGuardOptions options, ILogger<ClockGuard> logger)` with `CheckAsync(SefStoreContext db, Guid tenantId, DateTimeOffset now, CancellationToken ct)`, `Signed(DateTimeOffset issuedAt)` (re-anchors wall and monotonic), `ObserveServerTime(DateTimeOffset serverTime)`. Refusals throw `SefProblemException(ProblemCodes.ClockRejected, 409, <why, in plain words>)`: now earlier than the tenant's highest `IssuedAt` minus `BackwardsTolerance` (queried once, cached, raised by `Signed`); `|wall elapsed - monotonic elapsed| > JumpTolerance` since the anchor (clears by itself once the clock is set back); last observed ATK time off by more than `AtkDriftLimit`. An ATK time within `AtkReanchorWithin` re-anchors. Anchor at construction. The first refusal after an accepted state writes one audit `ClockRefused` (reason only) and logs Error.
- `IMonotonicClock { long ElapsedMilliseconds { get; } }`; `TickCountClock` returns `Environment.TickCount64`.
- `LocalSigningGuard : ISigningGuard` = `ClockGuard` + restored check: when `local_settings.RestoredAt` is set and `register.CreatedAt <= RestoredAt`, throw 409 `RegisterRestored`. Registered as singleton in Sef.Local; `AtkDateObserver : DelegatingHandler` on the `AtkFiscalClient` builder feeds `response.Headers.Date` to `ObserveServerTime`.
- CLI (before host build, like `CredentialCli`): `Sef.Local snapshot --data <dir> --to <file>` (`VACUUM INTO`, refuses an existing target, exit 0/1); `Sef.Local mark-restored --data <dir>` (sets `RestoredAt` = now, audit `RegistersRestored` with the register count; refuses while another process holds `sef.lock`). `SchemaGuard`: if the database has applied migrations this build does not know, exit 78 before migrating.

- [ ] **Step 1: Failing tests:** `Clock_BehindLastCoupon_Refused_ClockRejected`, `Clock_JumpBeyondTolerance_Refused_UntilCorrected`, `Clock_SmallDriftWithinTolerance_Allowed`, `Clock_AtkTimeAgrees_Reanchors`, `Clock_AtkDriftOverFiveMinutes_Refused`, `Clock_RefusalAudited_OncePerTransition`, `Clock_TrainingNotGuarded`, `Clock_CloudUnaffected` (Cloud host, wall clock set back: issues as today); `Restored_IssueRefused_RegisterRestored_SendingContinues`, `Restored_RegisterCreatedAfterRestore_Issues`; `Snapshot_WhileIssuing_ProducesVerifiableCopy` (copy opens, coupon count >= before, audit chain verifies), `Snapshot_ExistingTarget_Refused`, `MarkRestored_Audited`, `MarkRestored_WhileHostRunning_Refused`, `NewerSchema_Exits78`.
- [ ] **Step 2:** Run Local suite; FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Both suites pass.
- [ ] **Step 5:** Commit `feat(sef): local clock guard, restore freeze, snapshot cli`.

### Task 8: Process-level durability tests

Owner: qa-engineer (sonnet).

**Files:**
- Create: `sef/tests/Sef.Local.Tests/ProcessTests.cs`, `LocalProcess.cs` (starts `dotnet <Sef.Local.dll>` from the build output with a temp data dir, free port, `Staging` environment, `SEF_ATK_BASE_URL` pointing at an in-test Kestrel fake ATK that counts sends per coupon), `FakeAtkServer.cs`.

- [ ] **Step 1: Tests:** `Crash_KillAfterIssueResponse_CouponSurvivesRestart` (kill the process tree immediately after the 201; restart; `GET by-key` returns the same `CouponId` and signature), `Restart_SameIdempotencyKey_ReturnsSameCoupon`, `Crash_KillDuringSend_SentAfterRestart_AcceptedOnce` (ATK holds the request, process killed, restart: coupon ends Accepted; send count 1 or 2 is reported in the test output, both allowed until blocker (ix) is answered), `SecondProcess_SameDataDir_RefusedByLock` (exit 75, first process keeps issuing), `ConcurrentTills_FourClientsHundredSales_GaplessNoErrors`. Mark the class `[Trait("Category","Process")]`.
- [ ] **Step 2:** Run `dotnet test sef/tests/Sef.Local.Tests/Sef.Local.Tests.csproj --filter Category=Process`; fix only test harness issues; a product failure goes back to Task 6/6b/7 as a fix commit.
- [ ] **Step 3:** Commit `test(sef): sef.local process durability`.

### Task 9: PAKO `Sef:Mode=Local`

Owner: pako-backend (opus).

**Files:**
- Modify: `backend/Pako.Api/Services/Sef/SefModeOptions.cs`, `SefClientFactory.cs`, `HttpSefGateway.cs` (problem mapping), `backend/Pako.Api/Program.cs` (mode switch, sync job), `Controllers/PosController.cs` (three mode branches, `LinkSefRegisterAsync`, `AtkOnboard`), `Controllers/SefCredentialController.cs`, `Contracts/PosContracts.cs`, `Resources/ErrorMessages.resx`, `ErrorMessages.sq.resx`, `backend/Pako.Tests/Pako.Tests.csproj` (reference `sef/src/Sef.Local`), `packages/shared/src/generated/api-client.ts`, `apps/web/src/mocks/atk-onboard-request.json`.
- Test: `backend/Pako.Tests/SefModeOptionsTests.cs`, `backend/Pako.Tests/SefLocalModeTests.cs`.

**Interfaces:**
- `SefMode.Local` appended. `SefModeOptions.From(IConfiguration config, bool development, bool desktop)`; new `string? LocalToken`, `bool SignsInSef => Mode is Remote or Local`. Local rules: refused unless `desktop`; `Sef:BaseUrl` must be `http` with host `127.0.0.1`; `Sef:LocalToken` required and well-formed (`SefCredentialStore.IsWellFormed`); `Sef:AllowRemote` not read. Remote rules unchanged.
- `SefClientFactory.ForCompanyAsync`: Local returns `ForToken(options.LocalToken!)` without reading `sef_credentials`.
- `Program.cs`: Local registers exactly what Remote registers (`HttpSefGateway`, `SefCouponSyncJob`).
- `PosController`: the three `== SefMode.Remote` checks become `SignsInSef`. `LinkSefRegisterAsync` in Local first calls `BindLocalTenantAsync(register.CompanyId)` (409 `TenantTaken` -> 409 `PosSefLocalTenantTaken`); on `RegisterExists` in Local it adopts the active SEF register with the same branch and POS from `ListRegistersAsync` (sets `SefRegisterId`, stages `SefRegisterAdopted`), Remote keeps `PosSefRegisterConflict`. `AtkOnboard` forwards `request.ReplaceUnreadableKey`.
- `AtkOnboardRequest(string VerificationCode, string BusinessName, bool ReplaceUnreadableKey = false)`.
- `SefCredentialController` PUT and DELETE in Local: 409 `PosSefCredentialLocal`; GET returns `{ configured: true, tenantId: null, setAt: null }`.
- `HttpSefGateway` maps SEF `ClockRejected` -> 409 `PosSefClockRejected`, `RegisterRestored` -> 409 `PosSefRegisterRestored`, `TenantUnbound` -> 502 `PosSefRefused`.
- New keys: `PosSefCredentialLocal` (EN "This PC's fiscal service uses its own credential; it cannot be changed here." / SQ "Shërbimi fiskal i këtij kompjuteri përdor kredencialin e vet; nuk mund të ndryshohet këtu."), `PosSefLocalTenantTaken` (EN "The fiscal service on this PC already belongs to another company." / SQ "Shërbimi fiskal në këtë kompjuter i përket tashmë një kompanie tjetër."), `PosSefClockRejected` (EN "This PC's clock is wrong, so no fiscal coupon can be signed. Correct the Windows date and time." / SQ "Ora e këtij kompjuteri është e gabuar, prandaj nuk mund të nënshkruhet asnjë kupon fiskal. Korrigjoni datën dhe orën e Windows-it."), `PosSefRegisterRestored` (EN "This till's fiscal data came from a backup. Onboard it under a new till number to keep selling." / SQ "Të dhënat fiskale të kësaj arke erdhën nga një kopje rezervë. Regjistrojeni me një numër të ri arke për të vazhduar shitjen.").

- [ ] **Step 1: Failing tests:** `SefModeOptionsTests`: `Local_WithoutDesktop_RefusesToStart`, `Local_NonLoopbackOrHostName_Refused`, `Local_TokenMissingOrMalformed_Refused`, `Local_InProduction_NeedsNoAllowRemote`, `Remote_InProduction_StillNeedsAllowRemote`. `SefLocalModeTests` (fake handler): `Local_Issue_UsesLocalToken_NoCredentialRow`, `Local_PutCredential_409_PosSefCredentialLocal`, `Local_Link_BindsTenantBeforeCreate`, `Local_Link_OtherCompany_409_PosSefLocalTenantTaken`, `Local_Link_AfterOlderPakoRestore_AdoptsExistingSefRegister`, `Remote_Link_RegisterExists_StillConflict`, `Local_Onboard_ForwardsReplaceUnreadableKey`, `Local_Sale_StoredSefManaged_AndSyncJobRegistered`, `Local_TillSigned_Refused`, `Local_ClockRejected_MessageInBothLanguages`. End to end against a real Sef.Local (`WebApplicationFactory<LocalProgram>`, fake ATK): `Local_EndToEnd_LinkOnboardIssueSendSync_Accepted`.
- [ ] **Step 2:** Run filter `SefModeOptions|SefLocalMode`; FAIL.
- [ ] **Step 3:** Implement. Regenerate the client per `CLAUDE.md` hazard 6 with the API started `Desktop__Enabled=true` (desktop endpoints must stay in the client); fixture `apps/web/src/mocks/atk-onboard-request.json`.
- [ ] **Step 4:** Filter `Sef|Gateway|Onboard|PosFiscal|Golden|Desktop|ContractOpenApiSchemaTests`: pass. `pnpm --filter web typecheck`: pass.
- [ ] **Step 5:** Commit `feat(pos): sef local mode for the desktop`.

### Task 10: Re-onboard with an unreadable key (web)

Owner: pako-frontend (sonnet).

**Files:** Modify `apps/web/src/pages/pos/PosSetup.tsx`, `apps/web/src/i18n/messages.pos.ts`; test in the existing PosSetup test file (create `apps/web/src/pages/pos/PosSetup.test.tsx` if none).

**Interfaces:**
- Consumes: `atkOnboardRegister` with `replaceUnreadableKey` (Task 9), error text of `PosSefKeyUnreadable` (409).
- On a 409 from onboarding whose message is the server's `PosSefKeyUnreadable` text, show `useConfirm` with `pos.atk.replaceKeyConfirm` (EN "The signing key of this till cannot be read on this PC. Replace it with a new one? Coupons already signed are kept and still sent." / SQ "Çelësi i nënshkrimit të kësaj arke nuk mund të lexohet në këtë kompjuter. Ta zëvendësojmë me një të ri? Kuponët e nënshkruar ruhen dhe dërgohen."); on confirm resend with `replaceUnreadableKey: true`.

- [ ] **Step 1: Failing tests:** `reonboard_keyUnreadable_confirmThenRetriesWithReplace`, `reonboard_keyUnreadable_cancel_noSecondCall`, `onboard_firstTime_sendsReplaceFalse`.
- [ ] **Step 2:** `pnpm --filter web test -- PosSetup`; FAIL. **Step 3:** Implement with existing components (`useConfirm`, no `window.confirm`).
- [ ] **Step 4:** `pnpm --filter web test`, `typecheck`, `lint`: pass.
- [ ] **Step 5:** Commit `feat(web): replace an unreadable till key on re-onboard`.

### Task 11: Desktop secrets, Sef.Local process, API env

Owner: backend-dev (sonnet).

**Files:**
- Create: `apps/desktop/src/sefSecrets.ts`, `sefLocal.ts`, `atkConfig.ts` and their `.test.ts`.
- Modify: `apps/desktop/src/paths.ts` (+test), `api.ts` (+`api.test.ts`).

**Interfaces:**
- `paths`: `sefDir = <appData>/sef`, `sefSecretsFile = <appData>/sef-secrets.json`, `sefAtkConfig` resolved by main from `resources/sef/atk.json`.
- `loadOrCreateSefSecrets(paths, deps: { safeStorage: SafeStorageLike; fs?: ConfigFs; randomBytes?: (n: number) => Buffer; now?: () => Date }): Promise<{ ok: true; masterKey: string; token: string; created: boolean } | { ok: false; reason: 'encryption-unavailable' | 'unreadable' }>`. Master key: 32 random bytes base64. Token: `sef_<32 hex>_<43 base64url>`. Stored file `{ version: 1, sealedMasterKey, sealedToken }`, both `safeStorage.encryptString(...).toString('base64')`; never written in plain. `isEncryptionAvailable()` false -> `encryption-unavailable`, nothing written. Unseal failure -> rename the file to `sef-secrets.unreadable-<stamp>.json` (never delete or overwrite), create new secrets, return `ok: true, created: true`; main shows the "keys of this PC cannot be read, re-onboard" dialog.
- `readAtkConfig(file): Promise<{ applicationId: string; baseUrl: string; caRootPem?: string } | null>` (null when absent; throws on malformed).
- `buildSefLocalEnv(input: { port: number; dataDir: string; token: string; masterKey: string; atk: AtkConfig }): Record<string,string>` -> `SEF_LOCAL_DATA`, `SEF_LOCAL_TOKEN`, `SEF_KEY`, `SEF_ATK_APPLICATION_ID`, `SEF_ATK_BASE_URL`, `SEF_ATK_CA_ROOT_PEM` (when set), `ASPNETCORE_URLS=http://127.0.0.1:<port>`, `ASPNETCORE_ENVIRONMENT` = `Staging` when the base URL host is `fiskalizimi-test.atk-ks.org`, else `Production`.
- `class SefLocalProcess implements HealthyChild` (same shape as `ApiProcess`, `/healthz`, exit code 75 and 78 surfaced through `ChildExitError`).
- `ApiEnvInput.sef?: { url: string; token: string }` adds `Sef__Mode=Local`, `Sef__BaseUrl`, `Sef__LocalToken`.

- [ ] **Step 1: Failing tests:** `secrets: created sealed, file holds no plain value`, `secrets: second load returns the same values`, `secrets: encryption unavailable writes nothing`, `secrets: unreadable are set aside, never overwritten`, `atkConfig: absent -> null, malformed throws`, `sefEnv: loopback url, test host -> Staging, real host -> Production`, `sefEnv: key and token only in the sef child env, never in buildApiEnv's master key`, `apiEnv: sef given -> Local mode vars; absent -> no Sef vars`, `SefLocalProcess: health wait, exit 75 is a ChildExitError`.
- [ ] **Step 2:** `pnpm --filter @pako/desktop test`; FAIL. **Step 3:** Implement. **Step 4:** test and `typecheck` pass.
- [ ] **Step 5:** Commit `feat(desktop): sef.local secrets, process and env`.

### Task 12: Supervisor and startup wiring

Owner: backend-dev (sonnet).

**Files:** Modify `apps/desktop/src/supervisor.ts` (+test), `main.ts`; create `apps/desktop/src/sefStatus.ts` (+test).

**Interfaces:**
- `Supervisor` deps gain `sef?: HealthyChild`. Start order pg, sef, api; stop order api, sef, pg. A sef start or health failure does not throw from `startAll`; it emits `sef-down`. Sef exits: restart with delays 2, 4, 8, 16, 32 s; the counter resets after 10 min healthy; after the fifth failure emit `sef-down` (never `child-exited`). pg and api policy unchanged.
- `statusAlerts(prev: OutboxStatus | null, next: OutboxStatus): string[]` returns the notification texts for bands that became non-zero (Past24h, Past36h, Overdue, Rejected) and nothing for unchanged ones; `pollSefStatus` every 5 min via `GET /v1/outbox/status` with the token.
- `main.ts`: fiscal enabled when `readAtkConfig` returns a config and secrets are `ok`; then start `SefLocalProcess` on a free port, pass `sef` to `buildApiEnv`. `encryption-unavailable` or no ATK config: no Sef.Local, PAKO stays InProcess (today's behaviour). `sef-down` and alerts use Electron `Notification`, never `shutdown.fail`.

- [ ] **Step 1: Failing tests:** `startAll: sef started between pg and api`, `startAll: sef health failure emits sef-down, api still started`, `sef exit: restarts with 2/4/8/16/32 s, then sef-down`, `sef exit: counter resets after 10 min healthy`, `stopAll: api, sef, pg`, `no sef dep: behaviour unchanged` (existing tests untouched), `statusAlerts: only newly non-zero bands`.
- [ ] **Step 2:** Run; FAIL. **Step 3:** Implement. **Step 4:** desktop test and typecheck pass; `pnpm --filter @pako/desktop dev` on this Mac with `PAKO_DESKTOP_API_EXE` and a dev-built Sef.Local (`PAKO_DESKTOP_SEF_EXE` override, same `devOverride` pattern) and ATK test config: app starts, `sef` log file shows `Now listening on: http://127.0.0.1:<port>`.
- [ ] **Step 5:** Commit `feat(desktop): supervise sef.local`.

### Task 13: Backup and restore of the fiscal store

Owner: backend-dev (opus).

**Files:** Modify `apps/desktop/src/backup.ts`, `manifest.ts`, `main.ts` (restore flow), tests `backup.test.ts`; `sefLocal.ts` (CLI wrappers).

**Interfaces:**
- `manifest`: `SEF_ENTRY = 'sef.db'`; `BackupManifest.sefIncluded?: boolean`.
- `snapshotSef(ctx: { exe: string; dataDir: string; to: string; spawn: SpawnFn }): Promise<void>` and `markSefRestored(ctx: { exe; dataDir; spawn }): Promise<void>` run the Task 7 CLI.
- `createBackup` gains optional `sef?: { snapshot(to: string): Promise<void> }`: snapshot into the temp folder, zip as `sef.db`, `sefIncluded: true`. A snapshot failure logs and produces a backup without `sef.db` (`sefIncluded: false`); the secrets file is never added.
- `restoreBackup` gains optional `sef?: { liveDbExists(): Promise<boolean>; stop(); start(); place(from: string): Promise<void>; markRestored(): Promise<void> }`: after the PAKO database swap, when the backup has `sef.db` and no live `sef.db` exists, stop Sef.Local, place it, `markRestored`, start; otherwise leave the fiscal store untouched. `RestoreResult` gains `sef: 'kept' | 'restored-frozen' | 'none'`; main tells the user for `restored-frozen` that tills from the backup need a new till number.

- [ ] **Step 1: Failing tests:** `createBackup with sef: zip has sef.db and no secrets`, `createBackup sef snapshot fails: backup succeeds, sefIncluded false`, `restore: live sef.db present -> kept, never overwritten`, `restore: no live sef.db, backup has one -> placed and marked restored`, `restore: backup without sef.db -> none`, `restore failure before swap leaves sef untouched`, `old backup without sefIncluded still restores`.
- [ ] **Step 2:** Run; FAIL. **Step 3:** Implement. **Step 4:** desktop tests pass.
- [ ] **Step 5:** Commit `feat(desktop): fiscal store in backups, restore never rolls it back`.

### Task 14: Build and installer

Owner: devops (sonnet).

**Files:** Modify `scripts/build-desktop.mjs`, `scripts/build-desktop.test.mjs`, `apps/desktop/electron-builder.yml`, `apps/desktop/build/installer.nsh`, `apps/desktop/src/main.ts` (`resolveBinaries` gains `sefExe`).

**Interfaces:**
- New step "publish Sef.Local (win-x64, self-contained)": `dotnet publish sef/src/Sef.Local -r win-x64 --self-contained -c Release -o apps/desktop/resources/sef`, then `requireFile(Sef.Local.exe)` and `requireFile(e_sqlite3.dll)`.
- `atkConfigGuard({ env })`: from `PAKO_DESKTOP_SEF_ATK_APPLICATION_ID`, `PAKO_DESKTOP_SEF_ATK_BASE_URL`, optional `PAKO_DESKTOP_SEF_ATK_CA_ROOT_PEM` writes `resources/sef/atk.json`; missing -> warning "fiscal signing disabled in this build" and no file; the ATK test host is refused unless `PAKO_DESKTOP_SEF_ALLOW_TEST_ATK=1`.
- `electron-builder.yml` extraResources `resources/sef -> sef`.
- Uninstaller "No" text adds: "This also deletes fiscal coupons not yet sent to ATK and this PC's fiscal signing keys."

- [ ] **Step 1: Failing tests:** `planSteps includes the Sef.Local publish`, `atkConfigGuard: missing env warns and writes nothing`, `atkConfigGuard: test host refused without the allow flag`, `atkConfigGuard: writes atk.json with the given values`.
- [ ] **Step 2:** `pnpm test:desktop-scripts`; FAIL. **Step 3:** Implement. **Step 4:** pass; `dotnet publish sef/src/Sef.Local -r win-x64 --self-contained -c Release -o /private/tmp/claude-501/s/714858054107/scratchpad/sef-pub` succeeds on this Mac (cross-publish) and contains `Sef.Local.exe` and `e_sqlite3.dll`.
- [ ] **Step 5:** Commit `build(desktop): bundle sef.local`.

### Task 15: Runbook and repo notes

Owner: tech-writer (sonnet).

**Files:** Modify `docs/SEF_CUTOVER.md` (section 1 mode table gains `Local`; new section 11 "Sef.Local on the desktop"), `sef/README.md` (Sef.Local configuration table, CLI, exit codes 64/75/78), `CLAUDE.md` `## SEF` (Core/Hosting/Local layout, Local mode, conformance suite, `sef.db` never rolled back).

- [ ] **Step 1:** Section 11: process model, secrets file and what losing it means, `Sef:Mode=Local` rules and why `Sef:AllowRemote` does not apply, automatic sending (reverses the desktop doc's manual submit), restore rules, clock refusals and how an operator clears them, outbox status bands, the `[ERION]` steps below with their procedures, and what was verified only on macOS.
- [ ] **Step 2:** Check every command and env name in the new text against the code (grep each one).
- [ ] **Step 3:** Commit `docs: sef local runbook`.

### Task 16: Mirror into ~/dev/sef

Owner: backend-dev (sonnet).

- [ ] **Step 1:** In `~/dev/sef` (HEAD `5e05a14`, no remote; never push) re-apply every `sef/` commit of Tasks 1-8 and the `sef/README.md` part of Task 15, one commit each with the same message: `git format-patch --relative=sef <first>^..<last> -- sef` in the worktree, `git am -3` there. Keep the lifted divergences (neutral comments, `SEF_TEST_POSTGRES_CONNECTION`); `Sef.Local.Tests` needs no Postgres.
- [ ] **Step 2:** `dotnet test Sef.slnx` in `~/dev/sef` with `SEF_TEST_POSTGRES_CONNECTION` on :5434: same counts as the worktree's two SEF suites.
- [ ] **Step 3:** Update `docs/SEF_CUTOVER.md` section 9 with the new HEAD and counts; commit `docs: sef mirror status`.

---

## `[ERION]` steps (cannot be verified on this Mac)

- **E1 Clean Windows VM.** Windows 11 x64 VM, no .NET, Postgres or Node. Build on a machine with the env from E5: `pnpm build:desktop`. Install `PAKO-Setup-<v>.exe`; first launch: main PC mode, create a company, store with branch number, register with POS and fiscalization number; register page: ATK verify, onboard (ATK test environment); sell on the till; within 5 min the order shows Accepted. Check `%APPDATA%\PAKO\sef\sef.db` exists, `sef-secrets.json` has no readable value, `%APPDATA%\PAKO\logs\Sef.Local*.log` has no token or key. Automated substitute: Tasks 6b, 8, 9 end-to-end, 12.
- **E2 safeStorage / DPAPI.** On the VM: restart Windows and relaunch (secrets unseal); copy `%APPDATA%\PAKO` to a second Windows user and launch there (expect the "keys cannot be read" dialog, `sef-secrets.unreadable-*.json` kept, register shows key unavailable, re-onboard with replace works). Substitute: Task 11 test double tests.
- **E3 Clock.** On the VM with a register onboarded: sleep 10 min and hibernate 10 min, then sell (must succeed); set the Windows clock back 1 h and sell (refused with the clock message); set it right (sells again); set it 1 h ahead without restarting (refused). If sleep causes a refusal, `TickCountClock` is wrong on Windows: stop and report. Substitute: Task 7 unit tests with fake clocks.
- **E4 Power loss.** Sell, and within one second power the VM off hard; boot, launch: the coupon is in the till history and is sent. Substitute: Task 8 kill tests (process crash, not power loss).
- **E5 ATK config and certification.** Supply the Desktop Windows entry's ApplicationId and the production ATK URL (`PAKO_DESKTOP_SEF_ATK_*`) only for a release build; until then builds use the test host with `PAKO_DESKTOP_SEF_ALLOW_TEST_ATK=1`. Answer blocker (ix) (repeated send) with ATK. Confirm with ATK that Sef.Local inside the installer is the certified SEF for this entry.
- **E6 Signed installer.** Code-signing certificate (`WIN_CSC_LINK`), signed build, SmartScreen and Defender on the VM; confirm no firewall prompt (Sef.Local listens on loopback only).
- **E7 Decisions.** Confirm the reversal of "submit manually" (Decision 9) and update the untracked desktop design doc; confirm Decisions 2, 3, 4, 5.

## Self-review

- **Spec coverage (phase 5):** per-machine key sealed by safeStorage: Tasks 11, 6b (Decision 2). `ATK_*` config: Tasks 11, 14, E5. Supervisor starts the agent: Task 12. Automatic sending: Task 6b default, Task 15, Decision 9. Backup and restore: Tasks 7, 13. Clean Windows VM: E1. One core, two hosts (5.1): Tasks 2, 3, 6, 6b. Guarantees (5.4): durable commit Tasks 6, 8; idempotency Tasks 4, 8; numbering lock and floor Task 4; write-once Tasks 4, 6; audit chain Tasks 4, 6; outbox Task 4; rejected queue Task 4; deadline Task 5; clock Task 7; key custody Tasks 6b, 11. PAKO side: Tasks 9, 10. Out of scope here: escrow replication and the four reconciliation checks (phase 7), the Station (phase 6), Cloud clock guard.
- **Type consistency:** `SefStoreContext`/`ISefStoreDialect` (Task 2) used by 3, 4, 5, 6, 7; `ISigningGuard` (5) implemented in 7; `OutboxStatusResponse` (5) used by 12; `BindLocalTenantAsync` and `LocalProgram` (6b) used by 9; `ProblemCodes.ClockRejected`/`RegisterRestored` (6b) raised in 7, mapped in 9; CLI `snapshot`/`mark-restored` (7) wrapped in 13; `SefLocalProcess`/`buildSefLocalEnv` (11) used by 12 and 13.
- **Order:** every task leaves both SEF suites, the PAKO filters and the desktop tests green; Cloud parity (Task 1) guards Tasks 2-3 before any Local code exists.
- **Proportion:** signatures, test names and decisions only; no code bodies beyond the claim SQL and trigger shape the dialect must match.
