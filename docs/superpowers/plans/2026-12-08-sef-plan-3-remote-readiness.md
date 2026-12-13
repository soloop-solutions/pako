# SEF Plan 3: Remote readiness Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make `Sef:Mode=Remote` safe to enable for a pilot by closing the runbook blockers in `docs/SEF_CUTOVER.md` section 8, so that Erion can later lift `Sef:AllowRemote` himself.

**Architecture:** PAKO stops acting as a second sender for SEF-issued coupons (new `AtkStatus.SefManaged`, state read back from the SEF), signs nothing before its own refusals are done, and talks to the SEF with one encrypted credential per company (SEF tenant id = PAKO company id, ruling option A). The SEF gains a numbering floor, a rejected-coupon queue, a coupon list, credential expiry/`LastUsedAt`/rate limiting and a hash-chained audit log. Nothing here sets `Sef:AllowRemote` in any hosted environment or removes PAKO's fiscal tables or keys.

**Tech Stack:** .NET 10, ASP.NET Core (built-in rate limiter), EF Core and Npgsql, xUnit on real Postgres.

**Spec:** `docs/superpowers/specs/2026-12-07-sef-separation-design.md` (sections 5.4, 5.6, 5.7, 7 phase 4). Inputs: `docs/SEF_CUTOVER.md` sections 3, 8, 9; ledger `.superpowers/sdd/2026-12-08-sef-plan-2-core-cloud-cutover/progress.md` and its task-11/12/13 reports. Plan 2 is the base of this plan.

## Global Constraints

- No inline or function-level code comments. Short commit messages, no Co-Authored-By, no attribution lines, never `--no-verify`.
- Stage files by name; check `git diff --cached --ignore-all-space --stat` first (CRLF churn); never `git add -A`.
- `Sef.*` projects never reference any `Pako.*` project. `Sef.Fiscal.Xk` keeps `Google.Protobuf` as its only package dependency.
- Golden coupon bytes never change (`FiscalCouponGoldenTests`, `PosFiscalGoldenTests`, `Golden/*.json`; never `GOLDEN_UPDATE`).
- Key blob format `fk1.<keyId>.<nonce>.<ct>.<tag>` and the AAD prefix `pako-fiscal-key:` are frozen; any new use of the key store gets its own AAD prefix.
- Never set `Sef:AllowRemote` outside test hosts; never drop or rewrite `fiscal_documents`, `pos_registers.EncryptedPrivateKeyPem` or `PAKO_FISCAL_KEY*` (production data, Erion's go, blocker (iv)).
- Credentials and tokens never appear in a response body after creation, a log line, an exception message or an audit detail.
- Localization additive: every new PAKO key in `ErrorMessages.resx` and `ErrorMessages.sq.resx`; never rename a key.
- Migrations, one per project for this plan: PAKO's `20261208105531_AddPosRegisterSefRegisterId` and SEF's `20261208111606_InitialSefSchema` are both on `feat/sef-separation`, unmerged and never deployed. Task 1 replaces the PAKO one by a regenerated `AddSefRemoteSupport` (same `SefRegisterId` column plus this plan's schema); Tasks 6 and 8 regenerate the SEF `InitialSefSchema` with its custom trigger SQL carried verbatim. Each regeneration: `has-pending-model-changes` clean and a `pg_dump --schema-only` diff showing only the task's additions; scratch DBs dropped.
- Tests on real Postgres: `PAKO_TEST_POSTGRES_CONNECTION="Host=localhost;Port=5434;Database=pako_dev;Username=postgres;Password=postgres"` (throwaway container, `CLAUDE.md` hazard 5). PAKO runs: `dotnet test backend/Pako.Tests/Pako.Tests.csproj --filter "<filter>"`; SEF runs: `dotnet test sef/tests/Sef.Tests/Sef.Tests.csproj`. The known pre-existing failure `Order_NetTotal_EqualsTheTaxTableAndTheCouponsTotalNoTax_ForSaleReturnAndCancel` is not a regression.

## Review Focus

- Double send: a Remote coupon is never picked by `AtkCouponRetryJob`, the controller post-commit send, `TrySendToAtkAsync`, the manual retry endpoint or the re-onboard pending check, in any state the read-back sync can write (Task 2 and 3 tests).
- Lost coupon after the SEF signed: PAKO's final `SaveChanges`/commit fails; the till's resend with the same `ClientUuid` adopts the same SEF coupon, and a coupon never resent shows in the orphan report (Task 4).
- Cross-tenant credential use: company B's sale, sync or onboarding is never sent with company A's token, and a token minted for another tenant cannot be stored for a company (Task 1).
- Till-signed duplicate numbers: a linked Remote register accepts no till-signed coupon, and the SEF never issues a `CouponId` at or below PAKO's highest for that branch/POS, Training included (Tasks 5 and 6).
- Credential leak: the stored token is encrypted with the company id as AAD, never returned, logged or audited; an expired or revoked credential gets 401 and failed attempts are rate limited (Tasks 1 and 8).

---

### Task 1: Per-company SEF credential

**Files:**
- Modify: `sef/src/Sef.Core/Keys/AesGcmKeyStore.cs`, `IKeyStore.cs` (purpose-bound overloads); `sef/src/Sef.Cloud/Controllers/` new `TenantController.cs` (`GET /v1/tenant`); `sef/src/Sef.Client/SefClient.cs`; `sef/src/Sef.Contracts/V1.cs` (`TenantResponse`); `sef/README.md` (tenant bootstrap).
- Create: `backend/Pako.Domain/Pos/SefCredential.cs`, `backend/Pako.Api/Services/Sef/SefCredentialStore.cs`, `SefClientFactory.cs`; config in `backend/Pako.Infrastructure/Configurations/PosConfigurations.cs`; migration `AddSefRemoteSupport` replacing `20261208105531_AddPosRegisterSefRegisterId`.
- Modify: `HttpSefGateway.cs`, `ShadowSefGateway.cs`, `SefModeOptions.cs`, `Program.cs`, `PosController.cs` (onboarding actions take `SefClientFactory` instead of `SefClient`), `PosController` new actions; resx keys.
- Test: `sef/tests/Sef.Tests/KeyStoreTests.cs`, `TenantApiTests.cs`; `backend/Pako.Tests/SefCredentialTests.cs`, existing `HttpSefGatewayTests`, `SefOnboardingTests`, `SefModeOptionsTests`.

**Interfaces:**
- Produces (Sef.Core): `string Protect(string plaintext, string purpose, Guid id)` and `string Unprotect(string stored, string purpose, Guid id)` with AAD `purpose + ":" + id`; the existing two-argument methods keep `pako-fiscal-key` byte-identical.
- Produces (SEF): `GET /v1/tenant` returning `TenantResponse(Guid TenantId, Guid? RegisterId)` for the calling credential; `SefClient.GetTenantAsync(CancellationToken)`. Tenant bootstrap stays the existing CLI: `mint-credential --tenant <PAKO company id>`; no tenants table.
- Produces (PAKO): entity `SefCredential(Guid CompanyId [key], string ProtectedToken, Guid TenantId, DateTime SetAt, Guid SetByUserId)`, table `sef_credentials`, not `[Audited]`. `SefCredentialStore.GetTokenAsync(Guid companyId, CancellationToken)` returns the token or throws `SefCredentialMissingException`; purpose `pako-sef-credential`. `SefClientFactory.ForCompanyAsync(Guid companyId, CancellationToken)` returns a `SefClient` built from the named HttpClient `"sef"` with that company's Bearer token. Routes (platform admin only, as `PlatformAdminController`): `PUT api/companies/{companyId}/pos/sef-credential` body `{ token }`, `GET` returning `{ configured, tenantId, setAt }` only, `DELETE`. Semantic audit `SefCredentialSet`/`SefCredentialCleared` via `AuditController.Stage`, detail without the token.
- `Sef:ApiKey` is retired: if set, PAKO refuses to start with a message naming `sef-credential`. New keys: `PosSefCredentialMissing` (EN "No fiscal service credential is set for this company." / SQ "Nuk është vendosur kredenciali i shërbimit fiskal për këtë kompani."), `PosSefCredentialTenantMismatch` (EN "This credential belongs to another company." / SQ "Ky kredencial i përket një kompanie tjetër.").

- [ ] **Step 1: Failing tests.** SEF: `PurposeOverload_RoundTrips_AndWrongIdOrPurposeFails`, `LegacyOverload_StillUnprotectsFrozenBlob`, `Tenant_ReturnsCallersTenantAndRegisterScope`. PAKO: `PutCredential_TokenOfOtherTenant_Returns409_AndStoresNothing`, `PutCredential_StoresOnlyCiphertext_GetNeverReturnsToken`, `PutCredential_NonPlatformAdmin_Forbidden`, `Remote_Issue_UsesTheCompanysOwnToken` (two companies, fake handler asserts each `Authorization`), `Remote_Issue_NoCredential_Refused_PosSefCredentialMissing_NoSefCall`, `Onboard_UsesTheCompanysToken`, `SefApiKeySet_RefusesToStart`, `CredentialNeverLogged` (captured logs contain no token substring).
- [ ] **Step 2:** Run both suites with the new tests; expect compile failures / FAIL.
- [ ] **Step 3:** Implement. Map `SefCredentialMissingException` to 502 `PosSefCredentialMissing` through the existing `PosSefRefusedException` path. Regenerate the PAKO migration as `AddSefRemoteSupport` (`dotnet ef migrations remove` of the plan-2 one, then add; it must still add `pos_registers.SefRegisterId`).
- [ ] **Step 4:** Run SEF suite and PAKO filter `Sef|Gateway|Onboard|ContractOpenApiSchemaTests`; all pass. `pnpm generate:api-client` per hazard 6 for the new PAKO routes, fixture `apps/web/src/mocks/sef-credential.json`.
- [ ] **Step 5:** Commit `feat(sef): per-company sef credential`.

### Task 2: SefManaged status, PAKO stops sending SEF coupons

**Files:**
- Modify: `backend/Pako.Domain/Pos/FiscalDocument.cs` (enum), `PosService.cs` (`FiscalizeAsync` server-signed branch, `TrySendToAtkAsync` guard, session report count), `AtkCouponRetryJob.cs` (unchanged SQL, asserted), `PosController.cs` (post-commit send, manual retry, re-onboard pending check, unsent export); resx.
- Test: `backend/Pako.Tests/SefManagedStatusTests.cs`.

**Interfaces:**
- Produces: `AtkStatus.SefManaged` appended (stored as string, max 16, no migration). Set when `!_gateway.HoldsKeysLocally` and the coupon is not Training; such rows have `NextRetryAt = null`, `SendBy = IssuedAt + 48h`. Only transition PAKO may write: `SefManaged -> Accepted` (Task 3). Manual retry on a `SefManaged` row returns 409 `PosSefManagedCoupon` (EN "This coupon is sent by the fiscal service; retry it there." / SQ "Ky kupon dërgohet nga shërbimi fiskal; riprovojeni atje."). The re-onboard pending check and session report count `Pending` plus `SefManaged`.

- [ ] **Step 1: Failing tests:** `Remote_Sale_StoredAsSefManaged_NoNextRetry`, `RetryJob_NeverClaimsSefManaged` (row with past `NextRetryAt` forced by SQL), `SubmitOrder_Remote_NoPostCommitAtkCall` (fake ATK handler counts 0), `TrySendToAtk_SefManaged_IsNoOp`, `ManualRetry_SefManaged_Returns409`, `ReonboardPendingCheck_CountsSefManaged`, `Shadow_And_InProcess_StillPending`, `Training_Remote_StillNotSent`.
- [ ] **Step 2:** Run filter `SefManagedStatusTests`; expect FAIL.
- [ ] **Step 3:** Implement; `TrySendToAtkAsync` keeps its `Pending or Rejected` guard (asserted, not widened).
- [ ] **Step 4:** Filter `SefManaged|RetryJob|PosFiscal|Golden|Gateway|Sef`; all pass.
- [ ] **Step 5:** Commit `feat(pos): sef-managed coupons are not sent by pako`.

### Task 3: Read SEF coupon state back into PAKO

**Files:**
- Create: `backend/Pako.Api/Services/Sef/SefCouponSyncJob.cs` (hosted service, registered only in Remote mode), `SefCouponSync.cs` (one-shot logic); `PosController` action `POST api/companies/{companyId}/pos/sef/sync` (admin, one-shot).
- Test: `backend/Pako.Tests/SefCouponSyncTests.cs`.

**Interfaces:**
- Consumes: `SefClientFactory.ForCompanyAsync` (Task 1), `SefClient.GetCouponByKeyAsync`, key `{register.Id:N}:{order.ClientUuid:N}:{Kind}` as built in `PosService.IssueAsync`.
- Produces: `SefCouponSync.RunAsync(Guid? companyId, int batch, CancellationToken)` returning `(int Checked, int Accepted, int StillOpen)`. Picks `SefManaged` rows older than 2 min, oldest first, batch 100, `FOR UPDATE SKIP LOCKED` lease like `AtkCouponRetryJob`. SEF `Accepted` -> `AtkStatus.Accepted`, `AtkTransactionNo` copied. `Rejected` or `NotSent` -> stays `SefManaged`, `AtkError` set to `"SEF:" + state + ":" + AtkError`. Missing coupon (404) -> Error log `SefCouponMissing` (ids only), row unchanged. Decoded `CouponId` disagreement -> Error `SefCouponIdMismatch`, row unchanged. Interval 5 min.

- [ ] **Step 1: Failing tests:** `Sync_Accepted_SetsAcceptedAndTransactionNo`, `Sync_Rejected_KeepsSefManaged_WithError`, `Sync_UsesEachCompanysCredential`, `Sync_Missing_LogsAndLeavesRow`, `Sync_TwoRunnersConcurrently_EachRowOnce`, `Sync_AfterAccepted_RetryJobStillIgnores`, `Sync_WriteOnceTriggerAllowsTheUpdate`.
- [ ] **Step 2:** Run; FAIL. **Step 3:** Implement. **Step 4:** Filter `SefCouponSync|SefManaged`; PASS.
- [ ] **Step 5:** Commit `feat(pos): read sef coupon state back`.

### Task 4: Fiscalize last, orphan coupon report

**Files:**
- Modify: `backend/Pako.Api/Services/PosService.cs` (`SubmitOrderAsync` lines ~349-406), `PosController.SubmitOrder` (commit failure path); `sef/src/Sef.Cloud/Controllers/CouponsController.cs`, `CouponService.cs` (list), `Sef.Client`, `Sef.Contracts` (`CouponListItem`); PAKO `PosController` orphan report action.
- Test: `backend/Pako.Tests/SefOrderingTests.cs`, `sef/tests/Sef.Tests/CouponListTests.cs`.

**Decision (reorder, not void):** a SEF void needs an ATK cancel coupon and the spec leaves voids to Plan 5. `FiscalizeAsync` moves to the end of `SubmitOrderAsync`, after `ApplyPackages/Tickets/Memberships/GiftCards/Serials/Loyalty`, `CountProgramUsesAsync`, `MoveStockAsync` and the posted-session `PostOrdersAsync` (lock dates), in every mode, so any PAKO refusal happens before the SEF signs. The only remaining gap is the controller's final `SaveChanges`/`Commit`: it is closed by idempotency (the till resends the same `ClientUuid`, the gateway adopts the stored coupon) and detected by the orphan report.

**Interfaces:**
- Produces (SEF): `GET /v1/coupons?from=&to=&page=&pageSize=` (IssuedAt window max 31 days, pageSize max 500, tenant filter, register-scoped credential sees its register only) returning `{ items: CouponListItem(Guid Id, string IdempotencyKey, long CouponId, string Kind, DateTimeOffset IssuedAt, CouponState State), total, page, pageSize }`; `SefClient.ListCouponsAsync(DateTimeOffset from, DateTimeOffset to, int page, int pageSize, CancellationToken)`.
- Produces (PAKO): `GET api/companies/{companyId}/pos/sef/orphans?from=&to=` (admin) listing SEF coupons whose `(CouponId)` has no PAKO `fiscal_documents` row for that company (Training excluded), with key, CouponId, IssuedAt, state. On a commit failure after a Remote issue, the controller logs Error `SefCouponUncommitted` with idempotency key and CouponId only, then rethrows.

- [ ] **Step 1: Failing tests:** `Remote_GiftCardRefusal_NoSefCall`, `Remote_SerialRefusal_NoSefCall`, `Remote_LoyaltyRefusal_NoSefCall`, `Remote_TicketRefusal_NoSefCall`, `Remote_MembershipRefusal_NoSefCall`, `Remote_LockDateRefusal_PostedSession_NoSefCall` (fake SEF counts 0 issues each), `CommitFails_ResendSameClientUuid_AdoptsSameCoupon`, `OrphanReport_ListsSefCouponWithoutPakoRow`, `OrphanReport_IgnoresTraining`; SEF `List_TenantAndRegisterScoped`, `List_WindowTooWide_400`. Goldens unchanged.
- [ ] **Step 2:** Run; FAIL. **Step 3:** Implement the move (no change to `FiscalizeAsync` itself; it must not depend on state the moved block creates other than the order). **Step 4:** SEF suite; PAKO filter `SefOrdering|PosTests|Golden|PosFiscal|Gateway|Sef`; PASS.
- [ ] **Step 5:** Commit `feat(pos): sign after every pako refusal, orphan report`.

### Task 5: Remote register rules: no till-signed coupons, order time is coupon time

**Files:** Modify `PosService.FiscalizeAsync`, `SubmitOrderAsync`, `PosRegisterResponse` in `Pako.Api.Contracts` (additive), resx. Test `backend/Pako.Tests/SefRemoteRulesTests.cs`.

**Interfaces:**
- Rule: when `!_gateway.HoldsKeysLocally` and `request.Fiscal is not null` (till-signed), refuse before any SEF call with `PosSefTillSignedRefused` (EN "This till is fiscalized by the fiscal service and cannot sign offline coupons." / SQ "Kjo arkë fiskalizohet nga shërbimi fiskal dhe nuk mund të nënshkruajë kupona offline."). Holds until Plan 5.
- Policy (blocker (iii)): an online server-signed Remote order (`Fiscal is null`, `!CreatedOffline`) takes `order.OrderedAt = issued.IssuedAt` (SEF clock, the legal coupon time). Offline orders keep the till's time (Neni 26.5, `ServerSignedCoupon_UsesTheServerClock_NotTheTills_Neni26_5` unchanged). InProcess and Shadow unchanged.
- `PosRegisterResponse` gains trailing `bool SefManaged = false` (register linked and mode Remote) so the till can stop offline signing; the web change is Plan 5.

- [ ] **Step 1: Failing tests:** `Remote_TillSigned_Refused_NoSefCall_NoRows`, `Remote_TillSigned_MessageInBothLanguages`, `Remote_Online_OrderedAtEqualsCouponIssuedAt`, `Remote_CreatedOffline_KeepsTillTime_Neni26_5`, `InProcess_TillSigned_StillAccepted`, `RegisterResponse_SefManagedFlag`.
- [ ] **Step 2:** Run; FAIL. **Step 3:** Implement; regenerate the API client (hazard 6). **Step 4:** Filter `SefRemoteRules|Neni26_5|PosFiscal|ContractOpenApiSchemaTests`; PASS.
- [ ] **Step 5:** Commit `feat(pos): remote registers refuse till-signed coupons`.

### Task 6: SEF numbering floor, seeded at link time

**Files:** Modify `sef/src/Sef.Cloud/Data/Entities.cs` (`SefRegister`), `SefNumbering.cs`, `OnboardingService.cs`, `RegistersController.cs`, `Sef.Contracts` (`CreateRegisterRequest`, new `NumberingFloorRequest`), `Sef.Client`; migration regeneration; PAKO `PosController.LinkSefRegisterAsync`. Tests `sef/tests/Sef.Tests/NumberingFloorTests.cs`, `backend/Pako.Tests/SefOnboardingTests.cs`.

**Interfaces:**
- `SefRegister` gains `long CouponIdFloor` (default 0), `int DailyNumberFloor`, `DateOnly? DailyNumberFloorDate` (Kosovo day).
- `CreateRegisterRequest` gains trailing `long? CouponIdFloor = null, int? DailyNumberFloor = null, DateOnly? DailyNumberFloorDate = null`; `PUT /v1/registers/{id}/numbering-floor` with `NumberingFloorRequest(long CouponIdFloor, int DailyNumberFloor, DateOnly DailyNumberFloorDate)`.
- Guards (409 `Validation`): floor outside the branch/POS range `CouponIdFor(branch, pos, 1..9_999_999_999)`; floor lower than the current floor or the register range's current max; PUT after any non-Training coupon exists on the register (`NumberingFloorLocked`, new problem code). Audit `NumberingFloorSet`.
- `SefNumbering.ReserveNextAsync`: next CouponId = max(range max, `CouponIdFloor`) + 1; DailyNumber = max(today's max, floor when `DailyNumberFloorDate` is today) + 1.
- PAKO link computes the floor from `fiscal_documents` of the company for that branch/POS range, Training included, and today's highest DailyNumber, and sends it on create.

- [ ] **Step 1: Failing tests:** SEF `Reserve_StartsAboveFloor`, `Reserve_DailyFloorOnlyForThatDay`, `Floor_OutsideRange_409`, `Floor_Lowered_409`, `Floor_AfterRealCoupon_409_NumberingFloorLocked`, `Floor_AfterTrainingOnly_Allowed`, `Floor_Audited`. PAKO `Remote_Link_SendsFloorAboveMaxCouponId_IncludingTraining`.
- [ ] **Step 2:** Run; FAIL. **Step 3:** Implement; regenerate `InitialSefSchema` per Global Constraints. **Step 4:** SEF suite, PAKO filter `Onboard|Sef`; PASS.
- [ ] **Step 5:** Commit `feat(sef): numbering floor at cutover`.

### Task 7: Register link integrity

**Files:** Modify `PosConfigurations.cs` (index), regenerate `AddSefRemoteSupport`; `PosController` store update (~line 102-118) and register update (~640-672); `CompaniesController` update (BusinessNumber/FiscalNumber). resx. Test `backend/Pako.Tests/SefLinkIntegrityTests.cs`.

**Interfaces:**
- Unique filtered index `IX_pos_registers_SefRegisterId` on `SefRegisterId` where not null.
- Once a register has `SefRegisterId`, PAKO refuses changes to its `FiscalPosNumber`, `FiscalizationNumber`, its store's `FiscalBranchNumber`, and the company's `BusinessNumber`/`FiscalNumber` with 409 `PosSefRegisterFieldsFrozen` (EN "This value is fixed while a till is linked to the fiscal service." / SQ "Kjo vlerë është e fiksuar përderisa një arkë është e lidhur me shërbimin fiskal."). Unchanged values pass.

- [ ] **Step 1: Failing tests:** `SefRegisterId_Duplicate_Refused_ByIndex`, `LinkedRegister_PosNumberChange_409`, `LinkedRegister_FiscalizationNumberChange_409`, `LinkedStore_BranchChange_409`, `LinkedCompany_NuiChange_409`, `UnlinkedRegister_EditsAllowed`, `SameValues_Allowed`.
- [ ] **Step 2:** Run; FAIL. **Step 3:** Implement. **Step 4:** Filter `SefLinkIntegrity|Onboard|Companies`; PASS.
- [ ] **Step 5:** Commit `feat(pos): freeze fiscal identity of linked registers`.

### Task 8: SEF hardening: rejected queue, credentials, audit chain

**Files:** Modify `sef/src/Sef.Cloud/Auth/ApiKeyAuthenticationHandler.cs`, `CredentialCli.cs`, `CredentialTokens.cs`, `Program.cs` (rate limiter), `Data/Entities.cs`, `Data/SefDbContext.cs` (audit append), `Controllers/CouponsController.cs`, `Services/CouponDispatcher.cs`; migration regeneration; new CLI `verify-audit`. Tests `sef/tests/Sef.Tests/RejectedQueueTests.cs`, `AuthTests.cs`, `AuditChainTests.cs`.

**Interfaces:**
- `GET /v1/coupons/rejected` exposes `CouponDispatcher.ListRejectedAsync`; a register-scoped credential sees only its register; each read writes audit `RejectedQueueViewed` (count only). `SefClient.ListRejectedAsync(CancellationToken)`.
- `SefApiCredential` gains `DateTime? ExpiresAt`, `DateTime? LastUsedAt`; mint gains `--expires-days <n>`; expired -> 401 like revoked; `LastUsedAt` written at most once per minute per credential.
- Rate limit: per client IP, failed authentications 10 per minute, then 429 for the rest of the window; successful requests are not limited.
- `SefAuditEvent` gains `long Sequence`, `string PrevHash`, `string Hash` (SHA-256 hex over `PrevHash|TenantId|Sequence|Kind|At:O|CredentialId|RegisterId|Detail`), chained per tenant, appended under a per-tenant advisory transaction lock, same approach as PAKO `audit_entries` (`docs/AUDIT_TRAIL.md`); write-once trigger kept. `verify-audit --tenant <guid>` prints the first broken sequence or `OK`.

- [ ] **Step 1: Failing tests:** `Rejected_ListsOnlyRejected_TenantAndRegisterScoped`, `Rejected_ViewAudited`, `ExpiredCredential_401`, `LastUsedAt_Updated_Throttled`, `FailedAuth_RateLimited_429`, `ValidAuth_NotRateLimited`, `AuditChain_TwoConcurrentWriters_ContiguousSequence`, `AuditChain_TamperedRow_VerifyReportsIt` (trigger disabled in the test only), `AuditChain_PerTenant`.
- [ ] **Step 2:** Run; FAIL. **Step 3:** Implement; regenerate `InitialSefSchema`. **Step 4:** SEF suite; PASS.
- [ ] **Step 5:** Commit `feat(sef): rejected queue, credential expiry, audit chain`.

### Task 9: PAKO hardening and shadow soak counts

**Files:** Modify `backend/Pako.Api/Program.cs` (`FiscalKeyProtector.From` call), test host setup in `backend/Pako.Tests` (the factory that sets `Testing`), `ShadowSefGateway.cs`; create entity `SefShadowResult` and config; regenerate `AddSefRemoteSupport`; `PosController` action. Tests `backend/Pako.Tests/PosFiscalHardeningTests.cs`, `SefShadowSoakTests.cs`.

**Interfaces:**
- `allowDevFallback` becomes `IsDevelopment() || config["Pako:AllowDevFiscalKey"] == "true"` and the flag is refused (startup error) outside Development and Testing; PAKO test hosts set it explicitly.
- `SefShadowResult(Guid Id, Guid CompanyId, Guid OrderId, string Outcome, string? Fields, DateTime At)`, table `sef_shadow_results`, `Outcome` in `Matched|Mismatch|Failed`; written by the shadow background task through `IServiceScopeFactory`, never failing the sale.
- `GET api/companies/{companyId}/pos/sef/shadow-summary?days=7` (admin) returning per Kosovo day `{ date, matched, mismatch, failed }`.

- [ ] **Step 1: Failing tests:** `Testing_WithoutFlag_NoDevKey`, `AllowDevFiscalKey_InProduction_RefusesToStart`, `Shadow_Match_WritesMatchedRow`, `Shadow_Mismatch_WritesFieldNamesOnly`, `Shadow_SefDown_WritesFailed_SaleStillSaved`, `ShadowSummary_GroupsByKosovoDay`.
- [ ] **Step 2:** Run; FAIL. **Step 3:** Implement. **Step 4:** Full PAKO run (plain `dotnet test`, re-run failures alone, hazard 8); PASS.
- [ ] **Step 5:** Commit `feat(pos): shadow soak counts, explicit dev fiscal key`.

### Task 10: Runbook closure and acceptance checklist

**Files:** Modify `docs/SEF_CUTOVER.md` (sections 1, 2, 3, 6, 8, new 10), `CLAUDE.md` `## SEF`, `sef/README.md`.

- [ ] **Step 1:** Section 8: mark (i), (ii), (iii), (v), (vii), (viii), (x), (xi), (xii) closed with the commit that closed each; (iv) and (ix) stay open; (vi) narrowed (per-company credential, mode still process-wide). Section 3 replaces manual seeding by the link-time floor. Section 2 uses `shadow-summary`; section 6 uses the orphan report and sync.
- [ ] **Step 2:** New section 10 "Acceptance before `Sef:AllowRemote`": checklist, each item with the command or endpoint that proves it: per-company credential set and `GET /v1/tenant` equals company id; shadow summary N=200 over >=3 days with zero mismatch/failed; drain query zero; floor above PAKO max; orphan report empty after 24 h of pilot; sync job running and no `SefManaged` older than 36 h; rejected queue empty or triaged; `verify-audit` OK; ATK duplicate-send answer (ix) confirmed `[ERION TO CONFIRM]`; Erion's written go for the pilot company.
- [ ] **Step 3:** Commit `docs: sef remote readiness runbook`.

### Task 11: Mirror into ~/dev/sef

- [ ] **Step 1:** In `~/dev/sef` (no remote; never push) re-apply, as separate commits with the same messages, every in-repo `sef/` change not yet there (`~/dev/sef` HEAD `49794f8`): `62256e7`, the README audit-events sentence of `13da572`, and Tasks 1, 4, 6, 8 SEF parts (`git format-patch --relative=sef` from the worktree, `git am -3` there). Keep the lifted copy's divergences (neutral comments, `SEF_TEST_POSTGRES_CONNECTION`).
- [ ] **Step 2:** `dotnet test Sef.slnx` in `~/dev/sef` with `SEF_TEST_POSTGRES_CONNECTION` on :5434: all pass, same count as the worktree suite.
- [ ] **Step 3:** Update `docs/SEF_CUTOVER.md` section 9 with the new `~/dev/sef` HEAD; commit `docs: sef mirror status`.

---

## Self-review

- **Coverage:** blockers (i) Task 4, (ii) Tasks 2-3, (iii) Task 5, (v) Task 6, (vii) Task 1, (viii) Task 5, (x) Task 8, (xi) Task 7, (xii) Tasks 8-9; soak and checklist Tasks 9-10; mirror Task 11. Left open on purpose: (iv) production data, (ix) ATK answer, (vi) process-wide mode, SEF void path and offline station (Plan 5).
- **Type consistency:** `SefClientFactory.ForCompanyAsync` (Task 1) is used by Tasks 3, 4, 6; `AtkStatus.SefManaged` (Task 2) by Tasks 3, 5; `AddSefRemoteSupport` is regenerated by Tasks 7 and 9; `InitialSefSchema` by Tasks 6 and 8.
- **Proportion:** about 250 lines against a 275-line spec; code only as signatures and test names.
