# SEF Plan 6: hardening, pilot migration and certification Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Close the SEF desktop programme: the failure modes Plan 5 deferred are pinned by chaos and soak tests, an existing cloud company can be moved onto a desktop home by a dry-run/apply/rollback service, and one command produces a reproducible certification dossier and one command gates a release.

**Architecture:** Additive only, no schema change. Chaos and soak tests extend the Plan 5 scenario harness (`backend/Pako.Tests/SyncScenarioTests.cs`: cloud factory, two home schemas, `ManualClock`, `Faults` handler) and the Plan 4 Sef.Local process harness (`sef/tests/Sef.Local.Tests/LocalProcess.cs`). `PilotMigration` is a cloud-side service in `Pako.Api/Services/Sync` behind a new admin-only controller; it reads fiscal tables and never writes them. The release gate and the dossier are Node scripts under `scripts/sef/` sharing one runner that executes the suites with TRX/JSON reporters and parses the results; the dossier is a pure function of the repository at a commit plus those results.

**Tech Stack:** .NET 10, ASP.NET Core, EF Core 10.0.11, Npgsql 10.0.3, xUnit on real Postgres; SQLite (Sef.Local, WAL); Electron 45 / vitest 4 (desktop); Node 22 `node:test` for scripts; Docker for the throwaway Postgres.

**Spec:** `docs/superpowers/specs/2026-12-09-desktop-only-and-stock-ownership-design.md` (sections 7, 10, 12; section 0 keeps base spec sections 8 chaos tests and 9 pilot migration) and `docs/superpowers/specs/2026-12-07-sef-separation-design.md` sections 8-9. Runbooks `docs/SEF_CUTOVER.md` (11.6-11.8) and `docs/STOCK_SYNC.md` (8, 10). Certification contents: `docs/ATK_CERTIFICATION_AUDIT.md` sections 14, 15, 18.

**Branch:** `feat/stock-sync` (Plan 5, with Plan 4 merged in at `3d7d8f7`). Prerequisites: Plans 4 and 5 complete per the ledger `.superpowers/sdd/2026-12-09-sef-plan-5-stock-ownership-sync/progress.md`.

## Preflight (verified 2026-12-09)

- Uploader: `SyncUploader(..., TimeProvider? clock)`, `RunOnceAsync`, `BackoffAfter(int failures)` (cap is the last `Backoff` entry, 10 min), `Retention` 90 days, `UploadGate.TryEnterAsync` (advisory lock). Ingest: `SyncIngest.ApplyAsync(homeId, SyncEventsRequest)`, `OpenEpochAsync`. Epochs: `HomeEpochs.CheckAtStartupAsync`, `OpenAsync(reason)`, `InHomeSnapshotAsync`. Checkpoint: `CheckpointJob.RunOnceAsync`, `RequestAsync`. Status flags: `HomeFlags(Offline, ClockSkew, UnsentOld, FiscalAttention)` in `HomeStatus.cs`. Network stock: `NetworkStockService.PageAsync`.
- Scenario harness: `[Trait("Category","SyncScenario")]`, 10 scenarios; `Faults` has `Down`, `TimedOut`, `DropResponses` (unused), `Duplicate`. Ledger parked items for this plan: use `DropResponses` once, a lot-tracked scenario, derive checkpoint time from the clock.
- Sef.Local process tests exist (`ProcessTests.cs`, `[Trait("Category","Process")]`: kill after issue, kill during send, second process refused). No WAL crash-image test exists.
- Cloud admin routes live in `SyncAdminController` (`api/companies/{companyId}/sync/*`); `PUT warehouse-homes/{warehouseId}` refuses `WarehouseHasCloudStock`; clearing a home has no drain check (`STOCK_SYNC.md` section 8). Home-side manual rebase: `POST api/desktop/sync/rebase` (takes the upload gate).
- No stock import endpoint exists; Opening stock enters through the existing stock-document create/post routes.
- `SyncAdminController.cs` and `SyncCheckpointTests.cs` carry uncommitted work from another session: this plan does not edit either file.
- Fiscal test classes: `FiscalKeyProtectorTests`, `FiscalCouponGoldenTests`, `FiscalNumberingTests`, `FiscalSefTests`, `PosFiscal{Golden,Hardening,Security}Tests`, `AtkClockDriftTests`, `Sef*Tests` in `backend/Pako.Tests`; `sef/tests/Sef.Tests`, `Sef.Conformance`, `Sef.Local.Tests` (`ClockGuardTests`, `RestoreTests`, `KeyLossTests`). `FiscalAtkLiveTests` is gated by `ATK_LIVE_TEST=true`.

## Decisions made (Erion to check)

1. **Pilot apply never posts stock on the cloud.** A warehouse with non-zero cloud stock is reported in the dry run (quantities per item and lot, with value) and refused by apply (`PilotWarehouseHasCloudStock`). How that stock leaves the cloud books (write-off, transfer to a holding warehouse, or an accountant's journal) is an accounting decision (Plan 5 `[ERION]` S5), executed by the operator through normal stock documents. Alternative rejected: an automatic transfer to a holding warehouse, which double-counts in network stock and silently picks an accounting treatment.
2. **The home is seeded by the existing Opening stock document.** The dry run emits, per warehouse, a ready `CreateStockDocumentRequest` (type `Opening`, item codes resolved to the home's ids via `sync_id_map` once paired) that the operator posts on the PC; then the home's existing `POST api/desktop/sync/rebase` sends the first `Rebase`. No new desktop endpoint.
3. **Idempotence from state, no new table.** Apply skips a warehouse already homed at the same home, refuses one homed elsewhere; each run stages a semantic audit event (`AuditController.Stage`, `PilotMigrationApplied` / `PilotMigrationRolledBack`). No migration in this plan.
4. **Rollback = drained check, then unhome.** Rollback refuses while the home has unacked events (from the last heartbeat's `Pending` plus ingest state) unless the home is revoked; then clears the warehouse homes. Mirror zeroing follows the existing `homes-changed` epoch path.
5. **Interpretation of "CLI/IPC-free":** a service plus three thin admin endpoints (`plan`, `apply`, `rollback`) in a new `SyncPilotController`, so it is callable from tests and curl without Electron IPC or a CLI verb. Contract change: records added to `SyncContracts.cs`, client regenerated in the same commit. No web page.
6. **Soak budgets are loose and scalable.** Time budgets are 3x the time measured on Erion's Mac at implementation, multiplied by `PAKO_SOAK_BUDGET_FACTOR` (default 1); query cost is asserted by plan shape (`EXPLAIN (FORMAT JSON)`: index use, no sequential scan of `mirror_stock_moves`/`sync_outbox`), not wall time. Soak tests carry `[Trait("Category","SyncSoak")]` and skip unless `PAKO_SOAK=1`.
7. **Postgres power loss uses a private container.** `docker kill -s KILL` on `pako-chaos-pg` (:5435, created by the test, removed after), gated by `PAKO_CHAOS_DOCKER=1`; never the shared `pako-test-pg`. Without Docker the test skips with a reason and the runbook says so.
8. **Contract fingerprint = SHA-256 of the committed generated client** (`packages/shared/src/generated/api-client.ts`) and of `sef/src/Sef.Contracts`, normalized to LF. Starting the API to hash `/openapi/v1.json` is not needed: the client is generated from it and committed in the same commit.
9. **Skips are failures unless allowlisted.** `scripts/sef/skip-allowlist.json` names each test allowed to skip and why (`FiscalAtkLiveTests` needs ATK; the Docker chaos test without Docker). A filter that matches zero tests fails.

## Global Constraints

- No merge, no push, no production change or deploy. Never set `Sef:AllowRemote`. Never drop or write `fiscal_documents`, `pos_registers.EncryptedPrivateKeyPem` or `PAKO_FISCAL_KEY*`; `PilotMigration` only reads fiscal tables (Erion's explicit go is required for anything else).
- No inline or function-level code comments. Short commit messages, no Co-Authored-By, no attribution lines, never `--no-verify`.
- Stage files by name; `git diff --cached --ignore-all-space --stat` before every commit; never `git add -A`/`git add .` (CRLF churn); commit with `git commit --only -- <paths>`. Never commit anything under `.superpowers/`. Do not edit `SyncAdminController.cs` or `SyncCheckpointTests.cs` (another session's uncommitted work).
- Localization additive: backend keys in `ErrorMessages.resx` and `ErrorMessages.sq.resx`; web keys EN and SQ only if web strings are added (none planned). Never rename or delete a key.
- No EF migration. If one becomes unavoidable, stop and announce it (one per day, generated on the current head).
- The generated client is never hand-edited: regenerate per `CLAUDE.md` hazard 6 on port **5399** with `Desktop__Enabled=true`, `ASPNETCORE_ENVIRONMENT=Development`, restore the default baseUrl, stop the API by PID.
- The stock module is read-only: no change to `Pako.Domain/Inventory/*`, `StockService`, `StockDocumentService`, `InventoryController`, `StockDocumentsController` or their tests. Plan 5 sync product code changes only as a fix commit for a failure a Plan 6 test exposes, named in the commit.
- Do not touch the `sef-separation` worktree or `~/dev/sef`; `sef/` changes here are mirrored later by Erion's step.
- Tests on real Postgres: `PAKO_TEST_POSTGRES_CONNECTION="Host=localhost;Port=5434;Database=pako_dev;Username=postgres;Password=postgres"` (throwaway `pako-test-pg`). Commands: `dotnet test backend/Pako.Tests/Pako.Tests.csproj --filter "<filter>"`, `dotnet test sef/tests/Sef.Local.Tests/Sef.Local.Tests.csproj --filter "<filter>"`, `pnpm --filter web test`, `pnpm --filter @pako/desktop test|typecheck`, `node --test scripts/sef/*.test.mjs`. Re-run a failure alone before calling it a regression (hazard 8).
- Script outputs go to `artifacts/sef/` (gitignored); never committed.

## Review Focus

1. **Dossier claims a control with no test, or with a test that did not run.** Pinned by Task 6 `Dossier_ControlWithoutTest_Fails`, `Dossier_ControlTestSkipped_Fails`, `Dossier_ControlTestMissingFromResults_Fails`.
2. **Pilot apply run twice, or after a partial failure.** Pinned by Task 4 `Apply_Twice_SecondIsNoOp_NoDuplicateAudit`, `Apply_FailsMidway_RerunCompletes`, `Rollback_ThenApply_RestoresSameHomes`.
3. **Pilot apply on a company with open transfers or unsent events.** Pinned by Task 4 `Apply_OpenHomeTransfer_Refused`, `Apply_DraftStockDocumentInWarehouse_Refused`, `Rollback_HomeHasUnackedEvents_Refused`.
4. **Soak budget flakiness on a slow laptop.** Pinned by Task 3 `Budget_FactorEnvScalesLimits`, query assertions by plan shape (Decision 6), and Task 5 `Gate_SoakSkippedWithoutEnv_Fails` (the gate sets `PAKO_SOAK=1`).
5. **Release gate passes with skipped or unmatched tests.** Pinned by Task 5 `Gate_SkippedNotAllowlisted_Fails`, `Gate_FilterMatchesZeroTests_Fails`, `Gate_NonZeroExitWithoutTrx_Fails`.

---

### Task 1: Chaos: kill mid-upload and crash before signal

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Tests/SyncChaosTests.cs` (`[Trait("Category","SyncChaos")]`), `backend/Pako.Tests/Chaos/PakoApiProcess.cs` (starts the built `Pako.Api.dll` as a child home process on a free port with a scratch schema, `Desktop__Enabled=true`, `Sync__*` pointing at an in-test Kestrel cloud; kill = process tree kill), `backend/Pako.Tests/Chaos/FakeCloudServer.cs` (Kestrel host over the real `SyncIngest` on the cloud schema; fault modes per request).
- Modify: `backend/Pako.Tests/SyncScenarioTests.cs` (expose `Faults` and site setup as `internal` for reuse; add `ApplyThenAbort` mode; use `DropResponses` in one scenario, per the ledger).

**Interfaces:**
- Consumes: `SyncUploader.RunOnceAsync`, `SyncIngest.ApplyAsync`, `HomeEpochs.CheckAtStartupAsync`, `ISyncCaptureSignal`.
- Produces: `PakoApiProcess.StartAsync(string schema, Uri cloud)`, `KillAsync()`, `RestartAsync()`; `FakeCloudServer.Mode` (`Normal`, `ApplyThenCloseSocket`, `HoldUntilReleased`); reused by Task 2 and Task 3.

- [ ] **Step 1: Write failing tests:** `KillAfterCloudApplied_BeforeAck_RestartResendsSameSeq_AppliedOnce` (process level: cloud commits the batch, closes the socket, test kills the home; on restart the same `(epoch, seq)` is sent and answered as already applied; mirror equals home), `KillDuringSequencingTxn_NoSeqConsumed_NoGap` (DB level: `pg_terminate_backend` on the uploader connection while it holds the advisory lock), `IngestConnectionKilledMidBatch_NothingApplied_RetrySucceeds`, `CrashBetweenOutboxCommitAndSignal_TickPicksUp` (capture commits, signal never fires, next timer tick uploads within one tick), `ResponseLost_Resent_AppliedOnce` (uses `DropResponses`), `LotTrackedSale_KillMidUpload_LotKeysMatch`.
- [ ] **Step 2:** Run `dotnet test backend/Pako.Tests/Pako.Tests.csproj --filter Category=SyncChaos`; expect harness failures first, then real assertions.
- [ ] **Step 3:** Implement the harness until the tests run; a product failure is fixed in its own commit `fix(sync): ...` naming the test.
- [ ] **Step 4:** Run `--filter "Category=SyncChaos|Category=SyncScenario"`; all green twice in a row.
- [ ] **Step 5:** Commit `test(sync): kill mid-upload chaos`.

### Task 2: Chaos: long offline, clock skew, power loss

Owner: pako-backend (opus).

**Files:**
- Modify: `backend/Pako.Tests/SyncChaosTests.cs`.
- Create: `sef/tests/Sef.Local.Tests/PowerLossTests.cs` (`[Trait("Category","Process")]`), `backend/Pako.Tests/Chaos/ChaosPostgres.cs` (private container `pako-chaos-pg` on :5435, `PAKO_CHAOS_DOCKER=1`).

**Interfaces:**
- Consumes: Task 1 harness; `SyncUploader.BackoffAfter`; `HomeFlags`; `SyncHomeStatusJob` evaluation; Sef.Local `LocalProcess`, `LocalStore`.
- Produces: `ChaosPostgres.StartAsync()`, `KillAsync()`, `StartAgainAsync()`, `ConnectionString`.

- [ ] **Step 1: Write failing tests (offline, skew):** `Offline48h_ManualClock_5000Events_DrainInSeqOrder` (clock advanced in 10-minute steps; queue order by `(epoch, seq)`), `Offline48h_BackoffNeverExceedsCap` (every `RetryAt - now` <= `BackoffAfter(int.MaxValue)`), `Offline_UnsentOldRaisedAfter1h_ClearedAfterDrain`, `Offline48h_UploaderLoadsAtMostOneBatch` (rows materialized per round <= batch size 200, asserted by a counting interceptor, not process memory), `ClockJumpsBack2h_DuringOutage_UploadResumes_NoStall`, `ClockJumpsForward6h_ClockSkewFlagged_OrderUnchanged`.
- [ ] **Step 2: Write failing tests (power loss):** `WalCrashImage_DuringIssueLoop_ReopensIntegrityOk_NoGap` (copy `sef.db`, `-wal`, `-shm` while four clients issue; open the copy with `LocalStore`; `PRAGMA integrity_check` = `ok`; coupon numbers contiguous; every row signed), `WalLost_DbOnly_ReopensAtEarlierConsistentPoint`, `PostgresKilledMidIngestBatch_RestartedCloud_ResumesAppliedOnce` (skips with reason when `PAKO_CHAOS_DOCKER` is not `1`), `PostgresKilledMidCapture_HomeReopens_OutboxMatchesMoves`.
- [ ] **Step 3:** Run `--filter Category=SyncChaos` and `dotnet test sef/tests/Sef.Local.Tests/Sef.Local.Tests.csproj --filter FullyQualifiedName~PowerLoss`; fix harness, product failures as separate fix commits.
- [ ] **Step 4:** Commit `test(sync): offline, skew and power-loss chaos`.

### Task 3: Soak and performance budgets

Owner: qa-engineer (sonnet).

**Files:**
- Create: `backend/Pako.Tests/SyncSoakTests.cs` (`[Trait("Category","SyncSoak")]`), `backend/Pako.Tests/Chaos/SoakBudget.cs`, `backend/Pako.Tests/Chaos/QueryPlan.cs`.

**Interfaces:**
- Consumes: Task 1 sites; `CheckpointJob.RunOnceAsync`; `NetworkStockService.PageAsync`; the heartbeat race-check query in `SyncHeartbeat`/`HomeStatus`.
- Produces: `SoakBudget.Time(string name, TimeSpan baseline)` (applies 3x and `PAKO_SOAK_BUDGET_FACTOR`), `QueryPlan.ExplainAsync(DbContext, IQueryable|string sql)` returning node types, `QueryPlan.AssertNoSeqScan(plan, params string[] tables)`; `[SoakFact]` that skips unless `PAKO_SOAK=1`.

- [ ] **Step 1: Write failing tests:** `Budget_FactorEnvScalesLimits` (pure), `Soak_50kStockEvents_UploadAndIngest_WithinBudget_MirrorEqualsHome` (bulk-seeded via the capture path in batches, managed allocation delta after full GC below a stated bound), `Soak_NightlyCheckpoint_20kItems_WithinBudget_NoDiscrepancy`, `Soak_NetworkStock_50kRows_PageWithinBudget_NoSeqScan`, `Soak_RaceCheckQuery_UsesIndex_NoSeqScan`.
- [ ] **Step 2:** Run with `PAKO_SOAK=1 --filter Category=SyncSoak`; record measured times in the test file's baseline constants (no comments: the constant names carry the unit).
- [ ] **Step 3:** Confirm without `PAKO_SOAK` the tests report skipped, and the default suite time is unchanged.
- [ ] **Step 4:** Commit `test(sync): soak and query budgets`.

### Task 4: Pilot migration (dry run, apply, rollback)

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/PilotMigration.cs`, `backend/Pako.Api/Controllers/SyncPilotController.cs` (`api/companies/{companyId}/sync/pilot`, admin-only, cloud side only, gated the same way as `SyncAdminController`), `backend/Pako.Tests/PilotMigrationTests.cs`, `apps/web/src/mocks/sync-pilot-plan.json`.
- Modify: `backend/Pako.Api/Contracts/SyncContracts.cs` (append), `backend/Pako.Api/Program.cs` (register), `ErrorMessages.resx` + `ErrorMessages.sq.resx` (`PilotWarehouseHasCloudStock`, `PilotWarehouseHomedElsewhere`, `PilotOpenTransfers`, `PilotDraftStockDocuments`, `PilotHomeNotDrained`), `packages/shared/src/generated/api-client.ts` (regenerated), `docs/STOCK_SYNC.md` (new section "Pilot migration").

**Interfaces:**
- Consumes: `HomeRegistry`, warehouse-home assignment rules, `HomeTransfers` states, `sync_id_map`, `AuditController.Stage`.
- Produces: records `PilotPlanRequest(Guid HomeId, List<Guid> WarehouseIds)`, `PilotPlanResponse(List<PilotWarehouseLine> Warehouses, List<PilotStockLeftLine> StockLeftBehind, List<PilotUnmappedItem> UnmappedItems, List<PilotRegisterCoupons> Coupons, List<CreateStockDocumentRequest> OpeningDocuments, List<string> Blockers)`, `PilotApplyResponse(List<Guid> Homed, List<Guid> AlreadyHomed)`, `PilotRollbackRequest(Guid HomeId, List<Guid> WarehouseIds)`; service `PilotMigration.PlanAsync(companyId, PilotPlanRequest)`, `ApplyAsync(...)`, `RollbackAsync(...)`. Routes `POST plan` (read-only), `POST apply`, `POST rollback`. Coupons section: per register, `fiscal_documents` count, unsent, last number (read-only query; never selects key columns).

- [ ] **Step 1: Contract commit:** records, stub actions marked `// CONTRACT STUB — replaced in Task 4`, fixture JSON, regenerated client; `ContractOpenApiSchemaTests` green. Commit `feat(sync): pilot migration contract`.
- [ ] **Step 2: Write failing tests:** `Plan_ReportsStockLeftUnmappedAndCoupons_WritesNothing` (row counts of every table unchanged), `Plan_NeverReadsKeyColumns` (SQL captured by interceptor contains no `EncryptedPrivateKeyPem`), `Plan_OpeningDocuments_MatchCloudBalancesPerLot`, `Apply_WarehouseWithCloudStock_Refused`, `Apply_WarehouseHomedElsewhere_Refused`, `Apply_OpenHomeTransfer_Refused`, `Apply_DraftStockDocumentInWarehouse_Refused`, `Apply_Twice_SecondIsNoOp_NoDuplicateAudit`, `Apply_FailsMidway_RerunCompletes`, `Rollback_HomeHasUnackedEvents_Refused`, `Rollback_RevokedHome_Allowed`, `Rollback_ThenApply_RestoresSameHomes`, `Pilot_NonAdmin_403`, `Pilot_HiddenOnDesktop_404`, `Pilot_FiscalTablesUntouched` (hash of `fiscal_documents` and `pos_registers` rows before and after apply and rollback).
- [ ] **Step 3:** Run `--filter FullyQualifiedName~PilotMigration`; FAIL.
- [ ] **Step 4:** Implement; replace the stubs.
- [ ] **Step 5:** Run the filter plus `--filter Category=SyncScenario` and one scenario `Pilot_EndToEnd_PlanApplySeedRebase_MirrorEqualsHome` added to `SyncScenarioTests` (plan, apply, post the opening documents on the home, `POST api/desktop/sync/rebase`, drain).
- [ ] **Step 6:** Write the runbook section (dry run, accounting step for stock left behind, apply, seed, rebase, verify, rollback). Commit `feat(sync): pilot migration`.

### Task 5: Release gate

Owner: qa-engineer (sonnet).

**Files:**
- Create: `scripts/sef/run-suites.mjs` (runner + TRX and vitest JSON parsing), `scripts/sef/release-gate.mjs`, `scripts/sef/suites.json` (ordered suites: backend filters `Category=SyncScenario|SyncChaos|SyncSoak`, `FullyQualifiedName~Fiscal|~Sef|~Atk|~Sync|~Pilot|~Audit`, then the full backend suite; `sef/Sef.slnx`; `pnpm --filter web test|typecheck|lint`; `pnpm --filter @pako/desktop test|typecheck`; `pnpm test:desktop-scripts`), `scripts/sef/skip-allowlist.json`, `scripts/sef/release-gate.test.mjs`.
- Modify: root `package.json` (`"sef:release-gate": "node scripts/sef/release-gate.mjs"`, add the new test to `test:desktop-scripts`), `.gitignore` (`artifacts/`).

**Interfaces:**
- Produces: `runSuites(suites, { env, outDir }) -> SuiteResult[]` with `{ name, passed, failed, skipped: [{ test, reason }], matched, exitCode, trxPath }`; `evaluate(results, allowlist) -> { ok, reasons[] }`; `writeSummary(results, verdict, outDir)` writes `artifacts/sef/release-gate/summary.md` and `summary.json` (sorted, no durations in the JSON). Gate sets `PAKO_SOAK=1` and the test Postgres env; exits 1 on any failing reason.

- [ ] **Step 1: Write failing tests** (fixtures of TRX/JSON files, no real runs): `Gate_AllGreen_Passes`, `Gate_OneFailure_Fails`, `Gate_SkippedNotAllowlisted_Fails`, `Gate_SkippedAllowlisted_PassesAndListsReason`, `Gate_FilterMatchesZeroTests_Fails`, `Gate_NonZeroExitWithoutTrx_Fails`, `Gate_SoakSkippedWithoutEnv_Fails`, `Summary_SameInputs_ByteIdentical`.
- [ ] **Step 2:** Run `node --test scripts/sef/release-gate.test.mjs`; FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run `pnpm sef:release-gate` once for real against `pako-test-pg`; attach the verdict to the ledger; a red suite is reported, not fixed here.
- [ ] **Step 5:** Commit `chore(sef): release gate`.

### Task 6: Certification dossier

Owner: qa-engineer (sonnet).

**Files:**
- Create: `scripts/sef/dossier.mjs`, `scripts/sef/dossier.test.mjs`, `docs/certification/controls.json` (each control: id, title, ATK article, code paths, test FQNs; at least key protection `FiscalKeyProtector`, write-once `trg_fiscal_documents_write_once`, clock guard PAKO and Sef.Local, restore rules, offline coupon rules 5 min / 48 h, offline queue Art. 32(3)/44, audit trail Art. 35, numbering, sync restore safety), `docs/certification/atk-checklist.json` (section 14 items plus ATK credentials, `FiscalAtkLiveTests`, live VerifyTests, Art. 7(4) notification; status `done | pending-erion | pending-atk` with the doc path that covers it).
- Modify: root `package.json` (`"sef:dossier": "node scripts/sef/dossier.mjs"`).

**Interfaces:**
- Consumes: `runSuites` and `evaluate` from Task 5 (fiscal-related suites only, or `--results <dir>` to reuse a gate run).
- Produces: `artifacts/sef/dossier/<shortSha>/` with `build.json` (commit sha, commit date, dirty flag, dotnet/node/pnpm versions, package versions), `contract.json` (Decision 8 hashes), `evidence/<suite>.json` (normalized: test name, outcome; no durations, no machine paths), `controls.md` (control -> code -> tests -> outcome), `runbooks/` (copies of `SEF_CUTOVER.md`, `STOCK_SYNC.md`, `AUDIT_TRAIL.md`, `ATK_CERTIFICATION_AUDIT.md` section 18), `atk-checklist.md`, `MANIFEST.sha256`. Refuses to write a dossier from a dirty tree unless `--allow-dirty` (then marked in `build.json`).

- [ ] **Step 1: Write failing tests:** `Dossier_ControlWithoutTest_Fails`, `Dossier_ControlTestSkipped_Fails`, `Dossier_ControlTestMissingFromResults_Fails`, `Dossier_ControlCodePathMissing_Fails`, `Dossier_SameCommitSameResults_ManifestIdentical`, `Dossier_NormalizesCrlf_ContractHashStable`, `Dossier_DirtyTree_RefusedWithoutFlag`, `Dossier_ChecklistPendingItems_Listed`.
- [ ] **Step 2:** Run `node --test scripts/sef/dossier.test.mjs`; FAIL.
- [ ] **Step 3:** Implement; fill `controls.json` by reading the code (every test FQN must exist: the generator checks).
- [ ] **Step 4:** Run `pnpm sef:dossier --results artifacts/sef/release-gate` twice; `MANIFEST.sha256` identical.
- [ ] **Step 5:** Commit `chore(sef): certification dossier generator`.

### Task 7: Final docs and repo notes

Owner: tech-writer (sonnet).

**Files:**
- Modify: `docs/SEF_CUTOVER.md` (11.6 verified-on list gains the chaos and power-loss tests; 11.8 parked items updated; new "12. Release gate and dossier"), `docs/STOCK_SYNC.md` (section 8 known limits: what the chaos and soak tests now pin and the measured budgets; section 10 adds the `[ERION]` steps below; cross-links), `CLAUDE.md` ("Things that already exist": `PilotMigration` reads fiscal tables only; `pnpm sef:release-gate`, `pnpm sef:dossier`, `scripts/sef/skip-allowlist.json`; chaos/soak traits and env vars), `docs/ATK_CERTIFICATION_AUDIT.md` section 14 status column pointing at the dossier.

- [ ] **Step 1:** Check every claim against code and the latest gate summary; mark anything not verified as unverified.
- [ ] **Step 2:** Run `node --test scripts/sef/*.test.mjs` (docs paths referenced by `controls.json` still resolve).
- [ ] **Step 3:** Commit `docs(sef): plan 6 runbooks and notes`.

## `[ERION]` steps

- **E1 Windows power loss.** On a Windows PC with the installer: pull the power during a sale burst; on boot the app starts, Sef.Local reopens, the coupon sequence has no gap, the uploader resends and the cloud shows no duplicates.
- **E2 Real process kill on Windows.** Task Manager end-process on `Pako.Api` mid-upload; restart; one apply.
- **E3 Pilot company.** Review the dry-run report for the pilot company; decide with the partner accounting firm how stock left behind leaves the cloud books (Decision 1, Plan 5 S5); then run apply on staging. Running it on production is a production change: explicit go needed.
- **E4 Fiscal data.** Whether pilot `fiscal_documents` and PAKO fiscal keys are kept or archived after the pilot moves to Sef.Local. Nothing is dropped by this plan; dropping needs Erion's explicit go.
- **E5 ATK.** Credentials and ApplicationId for the Desktop entry; run `FiscalAtkLiveTests` with `ATK_LIVE_TEST=true` and the VerifyTests portal checks; set checklist items to done; submit the dossier contents with the section 14 documents (technical description, ownership, user manual, installation, compliance statement) that only Soloop can sign; Art. 7(4) notification question (Plan 5 S6); repeated-send idempotence (blocker ix).
- **E6 Release.** Run `pnpm sef:release-gate` on the release commit, then decide merge order (`feat/sef-separation`, then `feat/stock-sync`, squash the merge commit `3d7d8f7` and the scratch commit `c9c1521`), mirror `sef/` changes into `~/dev/sef`, and approve any staging or production deploy.

## Self-review

- **Scope coverage:** (1) chaos: Tasks 1, 2; (2) soak: Task 3; (3) pilot migration with dry run, idempotent apply, rollback and runbook: Task 4; (4) dossier: Task 6; (5) release gate: Task 5; (6) docs: Task 7.
- **Fiscal safety:** Task 4 `Plan_NeverReadsKeyColumns` and `Pilot_FiscalTablesUntouched`; no task writes fiscal tables or keys.
- **Type consistency:** `PakoApiProcess`, `FakeCloudServer` (1) used by 2, 3; `runSuites`/`evaluate` (5) used by 6; pilot records defined once in Task 4 step 1.
- **Order:** 1, 2, 3, 4, 5, 6, 7. Every task leaves the full PAKO suite green; soak tests skip without `PAKO_SOAK=1`.
- **Proportion:** interfaces, test names and decisions; no code bodies.
