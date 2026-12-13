# SEF Plan 2: Sef.Core, Sef.Cloud, contract v1 and the PAKO cutover Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Turn the host-free issuing code from Plan 1 into a deployable SEF service (Sef.Cloud, contract v1, own database, own keys), switch PAKO to call it behind a flag, prove byte parity in shadow mode, and lift `sef/` into its own git repository with history.

**Architecture:** A new top-level `sef/` folder inside the PAKO repo (approach 1 of the spec: split first, lift out last) holds `Sef.Fiscal.Xk` (the renamed `Pako.Fiscal.Xk`), `Sef.Core` (key store, issuing, outbox sender, state machine), `Sef.Contracts` (v1 records), `Sef.Cloud` (ASP.NET host, Postgres schema `sef`), `Sef.Client` (typed HTTP client) and `Sef.Tests`. PAKO reaches the SEF through `ISefGateway` with an in-process and an HTTP implementation, selected by `Sef:Mode` (`InProcess` default, `Shadow`, `Remote`).

**Tech Stack:** .NET 10, ASP.NET Core, EF Core and Npgsql, xUnit on real Postgres, Google.Protobuf (only dependency of `Sef.Fiscal.Xk`).

**Spec:** `docs/superpowers/specs/2026-12-07-sef-separation-design.md` (sections 5.1, 5.3, 5.4, 5.6, 5.7, 7 phases 3 and 4). Plan 1 (`2026-12-07-sef-plan-1-gates-harden-extract.md`) is merged into the base of this plan.

## Global Constraints

- No inline or function-level code comments (owner rule). Short commit messages, no Co-Authored-By, no attribution lines.
- Stage files by name; check `git diff --cached --ignore-all-space --stat` first (CRLF churn); never `git add -A`.
- `Sef.Fiscal.Xk` keeps `Google.Protobuf` as its only package dependency. `Sef.*` projects never reference any `Pako.*` project.
- Signed coupon bytes must not change: `FiscalCouponGoldenTests`, `PosFiscalGoldenTests` and their `Golden/*.json` pass unchanged (the files may move with the tests, their content never changes; `GOLDEN_UPDATE` is never used to make a test pass).
- Key blob format stays `fk1.<keyId>.<nonce>.<ct>.<tag>` with the register id as AAD, and env names `PAKO_FISCAL_KEY`, `PAKO_FISCAL_KEY_<ID>`, `PAKO_FISCAL_KEY_ACTIVE` are read by the PAKO host unchanged. The SEF host reads `SEF_KEY`, `SEF_KEY_<ID>`, `SEF_KEY_ACTIVE` with the same rules.
- `sef.coupons` signed fields are write-once through a trigger (as `trg_fiscal_documents_write_once`); only state, ATK result, attempts, `SentAt`, `NextRetryAt` change. The SEF DB role must not own the tables.
- Every SEF row carries `TenantId`; every query filters on it. A request authenticated for tenant A can never read, create or send tenant B data.
- Localization additive (EN and SQ) for any PAKO-side message. Money math stays in the domain; the SEF validates and signs but does not price.
- Tests run on real Postgres (`PAKO_TEST_POSTGRES_CONNECTION`, throwaway container on :5434; see `CLAUDE.md` hazard 5). One EF migration per project per day.
- Never touch production data or push a branch: the repo lift-out (Task 13) is local only.

## Review Focus

- A repeated `POST /v1/coupons` with the same idempotency key, also two at the same instant, returns the same coupon and creates exactly one row and one number.
- Tenant isolation: the same idempotency key under two tenants yields two coupons; a credential for one tenant gets 404 for the other's coupon ids.
- SEF unreachable or slow at sale time (`Remote` mode): PAKO refuses the sale with a localized message and writes no order and no fiscal row.
- A crash between "coupon committed" and "response sent": the retry with the same key returns the committed coupon, never a second one.
- Key store missing or wrong key: register shows as unusable, issue returns a clear 503-class error, nothing is signed with a different key.
- Clock: a coupon time in the future beyond the existing 5-minute bound is refused by the SEF for till-signed kinds; server-signed use the SEF clock.

---

### Task 1: Move Pako.Fiscal.Xk to sef/ and rename it Sef.Fiscal.Xk

**Files:**
- Move: `backend/Pako.Fiscal.Xk/` to `sef/src/Sef.Fiscal.Xk/` (`git mv`); create `sef/Sef.slnx`.
- Modify: every `using Pako.Fiscal.Xk` and `namespace Pako.Fiscal.Xk` in `backend/` (grep), `backend/Pako.slnx`, project references in `backend/Pako.Api`, `backend/Pako.Tests`, `Pako.Localization.Xk` if it references it.

**Interfaces:**
- Produces: assembly and namespace `Sef.Fiscal.Xk` (and `Sef.Fiscal.Xk.Issuing`) with unchanged type names and members.

- [ ] **Step 1:** `git mv` the folder, rename the project file to `Sef.Fiscal.Xk.csproj`, replace the namespace text mechanically with sed over `*.cs` (including generated `Atk/AtkModels.cs`, whose `csharp_namespace`/proto option must be checked), fix project references.
- [ ] **Step 2:** `dotnet build backend/Pako.Api/Pako.Api.csproj` and `dotnet build sef/src/Sef.Fiscal.Xk/Sef.Fiscal.Xk.csproj` clean.
- [ ] **Step 3:** Run `--filter "FullyQualifiedName~Golden|FullyQualifiedName~FiscalSef|FullyQualifiedName~CouponIssuer"`: all pass, golden JSON untouched (`git diff --stat` shows no `Golden/*.json` change).
- [ ] **Step 4:** Commit `refactor(sef): move Pako.Fiscal.Xk to sef/ as Sef.Fiscal.Xk`.

### Task 2: Sef.Core key store

**Files:**
- Create: `sef/src/Sef.Core/Sef.Core.csproj` (references `Sef.Fiscal.Xk`), `sef/src/Sef.Core/Keys/IKeyStore.cs`, `AesGcmKeyStore.cs`, `KeyStoreExceptions.cs`
- Move/adapt: `backend/Pako.Api/Services/Fiscal/FiscalKeyProtector.cs` logic moves to `AesGcmKeyStore`; `FiscalKeyProtector` in Pako.Api becomes a thin subclass or wrapper reading `PAKO_FISCAL_KEY*` so existing `IFiscalKeyProtector` callers and `FiscalKeyMigration` keep working.
- Test: `sef/tests/Sef.Tests/KeyStoreTests.cs` (project created here, references Sef.Core), plus existing `FiscalKeyProtectorTests` stay green.

**Interfaces:**
- Produces: `public interface IKeyStore { bool HasKey { get; } string Protect(string privateKeyPem, Guid registerId); string Unprotect(string stored, Guid registerId); bool IsProtected(string stored); }`, `AesGcmKeyStore.From(IConfiguration config, bool allowDevFallback, string envPrefix)`, exceptions `KeyNotConfiguredException`, `KeyUnreadableException`.

- [ ] **Step 1:** Port the existing `FiscalKeyProtector` tests to `KeyStoreTests` (same assertions with prefix `SEF_KEY`): round trip, wrong register id fails, default-active rules (`v1` default, several keys none `v1` throws), "configured twice", dev key only when none configured.
- [ ] **Step 2:** Move the implementation; keep the blob format byte-identical (a fixed blob produced by the old class must still unprotect).
- [ ] **Step 3:** Run key tests in both test projects and `PosFiscalHardeningTests`; commit `refactor(sef): key store in Sef.Core`.

### Task 3: Sef.Cloud database (schema sef, write-once coupons)

**Files:**
- Create: `sef/src/Sef.Cloud/Sef.Cloud.csproj` (Web SDK), `Data/SefDbContext.cs`, `Data/Entities.cs`, `Data/Migrations/*` (one initial migration), `sef/db-roles.sql`, test `sef/tests/Sef.Tests/SefDatabase.cs` (throwaway-Postgres helper modelled on `PostgresTestDatabase`).

**Interfaces:**
- Produces entities in schema `sef`: `SefRegister(Id, TenantId, Branch, Pos, BusinessId, NuiOrFiscalNo, StoreLocation, EncryptedPrivateKeyPem, CertificatePem, ApplicationId, IsActive, CreatedAt)`; `SefCoupon(Id, TenantId, RegisterId, IdempotencyKey, Kind, CouponId long, DailyNumber, ReferenceCouponId long?, VerificationNo, IssuedAt, PosCouponDetails, Signature, QrCode, State, AtkTransactionNo ulong?, AtkError, SentAt, Attempts, SendBy, NextRetryAt, CreatedAt)` with unique index `(TenantId, IdempotencyKey)` and unique `(TenantId, RegisterId, CouponId)`; `SefTransmissionLog`; `SefApiCredential(Id, TenantId, KeyHash, RegisterId?, CreatedAt, RevokedAt)`. `enum CouponState { Issued, Pending, Sent, Accepted, Rejected, NotSent }`.

- [ ] **Step 1:** Test `Migration_WriteOnceTrigger_RefusesUpdateOfSignedFieldsAndDelete` (update `PosCouponDetails` fails, update `State` and `NextRetryAt` succeeds, delete fails) and `Schema_UniqueIdempotencyKeyPerTenant`.
- [ ] **Step 2:** Implement context, mappings and migration with the trigger (model it on the existing `trg_fiscal_documents_write_once` migration SQL, columns renamed). `db-roles.sql` mirrors `backend/db-roles.sql` for schema `sef`.
- [ ] **Step 3:** Tests pass; commit `feat(sef): Sef.Cloud schema with write-once coupons`.

### Task 4: Contract v1 records, stub controller, fixtures

**Files:**
- Create: `sef/src/Sef.Contracts/Sef.Contracts.csproj` (no dependencies), `V1.cs` (records), `sef/src/Sef.Cloud/Controllers/V1StubController.cs` (temporary, replaced in Task 6), fixtures `sef/tests/Sef.Tests/Fixtures/*.json`, `ContractFixtureTests.cs`, `ContractOpenApiTests.cs`.

**Interfaces:**
- Produces records: `IssueCouponRequest(string IdempotencyKey, Guid RegisterId, CouponKind Kind, DateTimeOffset Time, string OperatorId, IReadOnlyList<IssueLine> Lines, IReadOnlyList<IssuePayment> Payments, long? ReferenceCouponId, decimal TotalDiscount)`; `IssueLine(string Name, decimal Quantity, decimal UnitPrice, decimal LineTotal, string TaxLetter, string? CategoryCode, string? ItemCode)` (mirror `FiscalCouponLine`, read it first); `IssuePayment(PaymentKind Kind, decimal Amount)`; `CouponResponse(Guid Id, long CouponId, int DailyNumber, string VerificationNo, DateTimeOffset IssuedAt, string QrCode, string Details, string Signature, CouponState State, DateTimeOffset? SendBy, ulong? AtkTransactionNo, string? AtkError)`; `RegisterResponse`; `ProblemCodes` string constants (`KeyUnavailable`, `CertificateExpired`, `RangeExhausted`, `Validation`, `DuplicateKeyDifferentPayload`).
- Routes (v1): `POST /v1/coupons`, `GET /v1/coupons/{id}`, `GET /v1/registers`, `POST /v1/registers`, `POST /v1/registers/{id}/verify`, `.../onboard`, `PUT .../certificate`, `POST /v1/coupons/{id}/retry`.

- [ ] **Step 1:** Fixture tests: each fixture deserializes into its record and re-serializes to the same JSON; `/openapi/v1.json` builds (no non-nullable struct with default) as `ContractOpenApiSchemaTests` in PAKO.
- [ ] **Step 2:** Implement records, the stub returning fixtures, fixtures (realistic: sale, cancel, return, rejected). Commit `feat(sef): contract v1 records and fixtures`.

### Task 5: Tenant-scoped numbering and register store

**Files:**
- Create: `sef/src/Sef.Cloud/Services/SefNumbering.cs` (implements `IFiscalNumbering` from `Sef.Fiscal.Xk.Issuing`), `RegisterStore.cs`; tests `SefNumberingTests.cs`.

**Interfaces:**
- Consumes `IFiscalNumbering.ReserveNextAsync(Guid companyId, Guid registerId, int branch, int pos, DateTimeOffset time, CancellationToken ct)` (the `companyId` argument carries the tenant id here).
- Produces: `RegisterStore.GetUsableAsync(Guid tenantId, Guid registerId, CancellationToken)` returning the register with a readable key and an unexpired certificate, or throwing `SefProblemException(code, status)`.

- [ ] **Step 1:** Port the Plan 1 numbering tests to the SEF context (`ReserveNext_...` set including the range guard, concurrency under the advisory lock, Kosovo-day daily number) plus `ReserveNext_IsScopedPerTenant`.
- [ ] **Step 2:** Implement with the same SQL and lock keys scheme `tenant:branch:pos`; requires a current transaction. Commit `feat(sef): tenant-scoped numbering`.

### Task 6: POST /v1/coupons with idempotency, GET endpoints

**Files:**
- Create: `sef/src/Sef.Cloud/Services/CouponService.cs`, `Controllers/CouponsController.cs` (replaces the stub); tests `CouponsApiTests.cs` using `WebApplicationFactory`.
- Delete: `V1StubController.cs`.

**Interfaces:**
- Produces: `CouponService.IssueAsync(Guid tenantId, IssueCouponRequest request, CancellationToken)` returning `(CouponResponse Response, bool Replayed)`; HTTP 201 for new, 200 for replay, 409 `DuplicateKeyDifferentPayload` when the same key arrives with a different payload hash (store the request hash), 404 for foreign tenant.

- [ ] **Step 1:** Tests: `Issue_NewKey_Returns201_AndPersistsOneRow`, `Issue_SameKeyTwice_Returns200_SameCoupon`, `Issue_SameKeyConcurrently_CreatesOneCoupon` (`Task.WhenAll` of 8), `Issue_SameKeyDifferentPayload_Returns409`, `Issue_SameKeyTwoTenants_TwoCoupons`, `Issue_RegisterWithUnreadableKey_Returns503_KeyUnavailable_AndSignsNothing`, `Issue_ExpiredCertificate_Refused_Neni26_5`, `Issue_CommittedBeforeResponse` (response built from the committed row), `Issue_TrainingKind_NeverPending`, and a byte-parity test: the signed `PosCouponDetails` equals what `CouponIssuer` produces for the Task 10 golden `sale` fixture request (compare decoded fields except `VerificationNo`).
- [ ] **Step 2:** Implement: transaction, idempotency lookup then insert with unique index as the arbiter (catch the unique violation and re-read), `RegisterStore`, `CouponIssuer` from Plan 1, state `Pending` with `SendBy = IssuedAt + 48h` and `NextRetryAt = now + 2 min` for sendable kinds. Commit `feat(sef): POST /v1/coupons with idempotency`.

### Task 7: Outbox sender in the SEF

**Files:**
- Create: `sef/src/Sef.Core/Sending/CouponSender.cs`, `sef/src/Sef.Cloud/Services/CouponSendJob.cs` (hosted service), tests `SendJobTests.cs`.

**Interfaces:**
- Produces: `CouponSender.SendAsync(SefCoupon coupon, CancellationToken)` applying the state machine and the transmission log; the job claims with the lease pattern from `backend/Pako.Api/Services/AtkCouponRetryJob.cs` (single UPDATE ... FOR UPDATE SKIP LOCKED ... RETURNING, commit before any ATK call, per-coupon session advisory send lock, backoff 1/5/15/60 min, max 10 attempts, Rejected goes to the human queue).

- [ ] **Step 1:** Port the Plan 1 retry tests (overlap sends once, grace window, lease committed before send, Rejected terminal, backoff) against a fake ATK client, plus `Send_TwoJobInstances_SendEachCouponOnce`.
- [ ] **Step 2:** Port the logic; the ATK client is `Sef.Fiscal.Xk.AtkFiscalClient` via `IHttpClientFactory`; ATK options read from `SEF_ATK_*` with the same strict-production checks as `AtkOptions.From`. Commit `feat(sef): outbox sender with lease`.

### Task 8: Register onboarding in the SEF

**Files:**
- Create: `sef/src/Sef.Cloud/Controllers/RegistersController.cs`, `Services/OnboardingService.cs`; tests `RegistersApiTests.cs`.
- Reference (read first): `backend/Pako.Api/Controllers/PosController.cs` register certificate, `atk-verify`, `atk-onboard` actions (lines ~181-372) and the CSR code in `Sef.Fiscal.Xk.FiscalPki`.

**Interfaces:**
- Produces the register routes of Task 4: verify (NUI check), onboard (generate key, CSR, sign with ATK, store certificate and encrypted key), certificate upload (validated: subject, held key matches, optional `ATK_CA_ROOT_PEM`), list. The private key is never returned or logged.

- [ ] **Step 1:** Tests with a fake ATK: onboard stores an `fk1.` blob and a certificate; the response and logs contain no key material; upload of a certificate for a different key is refused; list never exposes the key column.
- [ ] **Step 2:** Port the logic from the PAKO controller (copy then adapt; PAKO's copy is removed in Task 12). Commit `feat(sef): register onboarding`.

### Task 9: Authentication and tenant scoping

**Files:**
- Create: `sef/src/Sef.Cloud/Auth/ApiKeyAuthHandler.cs`, `TenantContext.cs`; tests `AuthTests.cs`.

**Interfaces:**
- Produces: `Authorization: Bearer <key>` verified by SHA-256 hash against `SefApiCredential` (constant-time compare), sets `TenantContext.TenantId` and optional `RegisterId` scope; a register-scoped credential can issue only for its register; revoked credentials get 401. Every controller reads the tenant from `TenantContext`, never from the body.

- [ ] **Step 1:** Tests: no header 401, revoked 401, tenant A credential on tenant B coupon id 404, register-scoped credential on another register 403, keys are stored only as hashes.
- [ ] **Step 2:** Implement; add an admin-only CLI command or documented SQL to mint a credential (print once). Commit `feat(sef): tenant api keys`.

### Task 10: Sef.Client and PAKO ISefGateway (in-process)

**Files:**
- Create: `sef/src/Sef.Client/Sef.Client.csproj` (references `Sef.Contracts` only), `SefClient.cs`; `backend/Pako.Api/Services/Sef/ISefGateway.cs`, `InProcessSefGateway.cs`; modify `PosService.cs` (`FiscalizeAsync` server-signed and Training branches call the gateway); tests `SefClientTests.cs` (against `WebApplicationFactory<Sef.Cloud>`), plus existing PosTests.

**Interfaces:**
- Produces: `SefClient(HttpClient http)` with `IssueCouponAsync(IssueCouponRequest, CancellationToken)` returning `CouponResponse` (throws `SefUnavailableException` on timeout or 5xx, `SefProblemException(code)` on 4xx/503 problem codes) and the other v1 calls; `public interface ISefGateway { Task<IssuedCoupon> IssueAsync(IssueRequest request, Guid registerId, ECDsa? trainingKey, CancellationToken ct); }` where `IssuedCoupon` is the Plan 1 record; `InProcessSefGateway` wraps `CouponIssuer` and the key store exactly as `PosService` does today (no behaviour change; golden tests prove it).

- [ ] **Step 1:** Contract test: `SefClient` against the in-memory Sef.Cloud returns what the fixture shapes say; timeouts map to `SefUnavailableException`.
- [ ] **Step 2:** Introduce the gateway with the in-process implementation only; `PosService` takes `ISefGateway`. Full PAKO fiscal test filters, goldens unchanged. Commit `refactor(pos): PosService issues through ISefGateway`.

### Task 11: HttpSefGateway, Sef:Mode and shadow comparison

**Files:**
- Create: `backend/Pako.Api/Services/Sef/HttpSefGateway.cs`, `ShadowSefGateway.cs`, `SefModeOptions.cs`; modify `Program.cs` DI by `Sef:Mode`; localized error keys `PosSefUnavailable` in `ErrorMessages.resx` and `.sq.resx` (EN "The fiscal service is unreachable. The sale was not saved.", SQ "Shërbimi fiskal nuk arrihet. Shitja nuk u ruajt."); tests `SefGatewayTests.cs`.

**Interfaces:**
- Produces: `Sef:Mode=InProcess` (default, unchanged), `Remote` (HTTP only; `SefUnavailableException` becomes `PosException("PosSefUnavailable")` and the surrounding transaction rolls back so no order or fiscal row is written), `Shadow` (in-process result is authoritative and stored; the HTTP call is made for Training registers only, in a background-safe way, and `ShadowSefGateway` logs a structured mismatch when decoded `PosCoupon` fields differ except `VerificationNo`, `Time` and signature). `Remote` and `Shadow` need `Sef:BaseUrl` and `Sef:ApiKey`.

- [ ] **Step 1:** Tests: `Remote_SefDown_RefusesSale_AndWritesNoOrderNoFiscalRow`, `Remote_ReplayedIdempotencyKey_ReturnsSameCoupon`, `Shadow_ReportsMismatch_WhenPayloadsDiffer`, `Shadow_NeverFailsTheSale_WhenSefIsDown`, `InProcessMode_IsDefault`.
- [ ] **Step 2:** Implement; idempotency key is `order.Id + ":" + kind`. Commit `feat(pos): remote and shadow SEF gateways`.

### Task 12: Remote cutover groundwork (behind the flag)

**Files:**
- Modify: `backend/Pako.Api/Controllers/PosController.cs` (register onboarding actions delegate to `SefClient` when `Sef:Mode=Remote`, keep the in-process path otherwise), `docs/SEF_CUTOVER.md` (new runbook).

**Interfaces:**
- Produces: the written cutover procedure only; no table or key removal from PAKO happens in this plan. Removing `fiscal_documents`, `EncryptedPrivateKeyPem` and `PAKO_FISCAL_KEY` from PAKO is a production-data change and needs Erion's explicit go (pilot only, per spec 9); the runbook lists the steps, the pilot re-onboarding, the order check query and the rollback.

- [ ] **Step 1:** Test: with `Sef:Mode=Remote` the onboarding actions call the client and never read `EncryptedPrivateKeyPem` locally.
- [ ] **Step 2:** Write `docs/SEF_CUTOVER.md` (shadow soak criteria: N training sales with zero mismatches; switch; rollback by flag). Commit `feat(pos): onboarding through the SEF in Remote mode`.

### Task 13: Lift sef/ into its own local repository

**Files:**
- Create (in the new repo only): `.github/workflows/ci.yml`, `.github/CODEOWNERS`, `README.md`, `docs/` copies of `FISCAL_KEY_ESCROW.md` and `ATK_QUESTIONS_DRAFT.md`.

- [ ] **Step 1:** In the worktree: `git subtree split -P sef -b sef-lift` (history of `sef/` preserved). `git init` a new directory `~/dev/sef`, `git pull` the lifted branch into it. Do not add a remote and do not push.
- [ ] **Step 2:** CI workflow: restore, build, test on Postgres service, plus a job that fails the build with an advisory message when files under `src/Sef.Fiscal.Xk`, `src/Sef.Core/Sending` or `src/Sef.Cloud/Data` change (Conditions Art. 7(4) prompt). CODEOWNERS lists fiscal-surface paths with a `[ERION TO FILL: owners]` placeholder.
- [ ] **Step 3:** `dotnet test` in `~/dev/sef` passes standalone (no reference to PAKO). Commit in the new repo `chore: ci, codeowners and readme`.

---

## Self-review

- **Spec coverage:** phase 2 remainder and phase 3 (Tasks 1 to 9, 13), phase 4 up to the flag (Tasks 10 to 12). The destructive part of phase 4 (dropping PAKO's fiscal tables and key) and phase 9 are deliberately not here (production data, Erion's go). Sef.Local, Station, replication, reconciliation hub, chaos tests are Plans 3 to 6. Reconciliation endpoint stays a contract stub in Task 4 and is implemented in Plan 5.
- **Type consistency:** `IFiscalNumbering`, `CouponIssuer`, `IssueRequest` and `IssuedCoupon` come from Plan 1 and are renamed only by namespace in Task 1; `IssueCouponRequest` (HTTP, Task 4) and `IssueRequest` (library) are distinct on purpose and mapped in `CouponService` (Task 6) and `HttpSefGateway` (Task 11).
- **Proportion:** about 230 lines against a 275-line spec; code appears only as signatures and test names.
- **Known unknowns:** whether ATK accepts a repeated send (Task 7 inherits the open question), the exact `FiscalCouponLine` shape (Task 4 reads it first), the NSwag-versus-handwritten client choice (this plan chooses a hand-written typed client with fixture contract tests so the new repo has no generated code).
