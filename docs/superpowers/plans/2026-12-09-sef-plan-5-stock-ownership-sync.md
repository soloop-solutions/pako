# SEF Plan 5: stock ownership sync Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Each desktop main PC (a "home") replicates its stock movements and signed coupons to the cloud PAKO through an ordered, idempotent, epoch-safe queue; the cloud owns master data, mirrors every home's stock, runs a nightly per-item check and shows homes, staleness and discrepancies, without changing how stock is posted.

**Architecture:** Additive only. Capture lives in `PakoDbContext.SaveChanges` beside the audit capture: added `StockMove`/`StockMoveLot`/`FiscalDocument` rows become `sync_outbox` rows in the same transaction, and a guard refuses any move on a warehouse homed elsewhere. A desktop `SyncUploader` (one worker per home, advisory lock) assigns `(epoch, sequence)` to committed rows oldest first and posts batches to new cloud endpoints under `api/sync/*`, authenticated with a per-home token sealed by Electron outside the database. The cloud applies in order into separate quantity-only mirror tables (`mirror_stock_moves`, `mirror_stock_balances`, `mirror_fiscal_coupons`), never into its own stock ledger. Master data flows down by a change feed. A restored desktop database is detected by an epoch witness file and a cloud content check and handled by a new epoch that starts with a snapshot rebase.

**Tech Stack:** .NET 10, ASP.NET Core, EF Core 10.0.11, Npgsql 10.0.3, xUnit on real Postgres; Vite 7, React 19, react-intl, vitest; Electron 45, TypeScript 5.9, vitest 4.

**Spec:** `docs/superpowers/specs/2026-12-09-desktop-only-and-stock-ownership-design.md` (all sections). Base: `docs/superpowers/specs/2026-12-07-sef-separation-design.md` as amended. Plan 4 (`docs/superpowers/plans/2026-12-09-sef-plan-4-local-desktop.md`) is a prerequisite for the coupon leg (Tasks 9 and 11 consume `Sef:Mode=Local`, `GET /v1/outbox/status`, `sef-secrets.json`).

## Preflight

Verified in code at `9ac060f` (worktree `feat/sef-separation`):

- `StockMove` (`backend/Pako.Domain/Inventory/StockMove.cs:28-58`): `Guid Id` (`:30`) set as `Guid.CreateVersion7` (`backend/Pako.Api/Services/StockService.cs:291`); `long Sequence` (`:33`) is `UseIdentityAlwaysColumn` (`backend/Pako.Infrastructure/Configurations/InventoryConfigurations.cs:70`): increasing per database, not per company, and assigned at insert, not commit. Moves carry `FromLocationId`, `ToLocationId`, `Quantity`, `SourceType` (`Bill`, `Invoice`, `StockDocument`, `Pos`), `SourceId`, `SourceLineId`, `Reference`.
- Moves are "never edited once written" (`StockMove.cs:24`) for quantity and source, **but** a back-dated posting rewrites `UnitCost`, `Value`, `ValueDelta`, `Correction`, `QtyAfter`, `AvgCostAfter`, `ValueAfter` of later moves (`StockService.cs:318-334`). Nothing deletes a `StockMove` (no `StockMoves.Remove`/`RemoveRange`/`ExecuteDelete` in `backend/Pako.Api` or `Pako.Infrastructure`). So: replicate quantity and source fields only.
- Stock documents: drafts are editable and discardable; posted ones are not (`StockDocumentsController.cs:199-210`, "a posted document is corrected with another document"). Transfers are one document created and posted in one call (`StockDocumentsController.cs:133-136,156`), moving stock straight from one warehouse's stock location to another's (`StockDocumentService.cs:280-285`). `LocationUsage.Transit` exists (`Warehouse.cs:27`) but no code in `Pako.Api` creates a transit location.
- `StockSettings.NegativeStock` defaults to `Block` (`StockSettings.cs:25`); `Warn` allows negative stock and corrects cost later (`:10-11`); set by `PUT .../inventory/settings` (`InventoryController.cs:202-215`).
- Offline arrival: `PosOrder.CreatedOffline` (`PosOrder.cs:50`) lets an order into a closed session or inactive register (`PosService.cs:203-205`). Not used by this plan: tills on the LAN sell through the main PC, so the main PC's database is always the writer.
- Capture point: `PakoDbContext.SaveChanges`/`SaveChangesAsync` (`backend/Pako.Infrastructure/PakoDbContext.cs:232-330`) already runs `AuditCapture.Capture` and adds audit rows in the same transaction, with a Postgres advisory lock per company. A sibling capture fits there without touching stock code.
- Desktop identity: a company is created with `Guid.NewGuid()` (`CompaniesController.cs:96`); first-run setup creates only the administrator (`DesktopSetupController.cs:32-54`). Desktop and cloud company ids therefore differ; there is no link between them today.
- No sync exists: no desktop to cloud upload anywhere in `backend/Pako.Api` or `apps/desktop/src` (grep `sync|upload|cloud`); the untracked desktop design states "No sync of any kind" (`/Users/erionavdiu/dev/pako/docs/superpowers/specs/2026-11-16-desktop-app-design.md:19`). Backups are `pg_dump` plus manifest; restore swaps the database (`apps/desktop/src/backup.ts:315-372`).
- Desktop database is bundled Postgres 16, so advisory locks and `pg_current_xact_id()` exist on both sides.
- Coupons on the desktop: in `Sef:Mode=Local` (Plan 4 Task 9) PAKO stores `fiscal_documents` rows as `SefManaged` and `SefCouponSync` updates `AtkStatus` from the SEF (`backend/Pako.Api/Services/Sef/SefCouponSync.cs:30,92`; job every 10 s, `SefCouponSyncJob.cs:9`). Fields: `FiscalDocument.cs:27-58`.
- Desktop API surface rules: `TillNetworkMiddleware` lets till devices reach only the till; `/api/desktop/*` is refused on the till port (`TillNetworkMiddleware.cs:19-41`).
- Tests: `PostgresTestDatabase.CreateAsync` makes one schema per test (`backend/Pako.Tests/PostgresTestDatabase.cs:56`), so a test can hold a "cloud" and a "home" database side by side. Factory tests exist (`DesktopModeTests.cs`, `SefModeOptionsTests.cs`).
- Last PAKO migration on this branch: `20261208161603_AddSefRemoteSupport` (unmerged). `main` HEAD `206bb45`.

Unknown, pinned by a test or an `[ERION]` step:

- Whether EF Core picks up entities added inside the `SaveChanges` override before `base.SaveChanges` in all paths that use `ExecuteUpdate`/raw SQL for stock (Task 5 asserts every move source produces an event; a source that bypasses the change tracker fails that test).
- `safeStorage` behaviour for a second sealed file on Windows (`[ERION]` E2 of Plan 4 covers the mechanism).
- Real two-PC behaviour on a shop LAN with a flaky uplink (`[ERION]` S1).

## Decisions made (Erion to check)

1. **Mirror = separate quantity-only tables.** Mirrored stock never goes through `StockService`; no journal entries or cost in the cloud for homed stock. Cloud stock pages keep reading their own tables; a new combined "network stock" endpoint unions cloud-homed `stock_balances` with `mirror_stock_balances` (Task 14). Cost if wrong: a later ledger consolidation needs its own design.
2. **Sequence at upload, not capture.** Capture writes unsequenced rows; the uploader assigns `(epoch, seq)` under `pg_advisory_xact_lock(hashtextextended('sync-home:'||homeId,0))` to committed rows ordered by local identity, commits, then sends. Gapless, stable on retry, no counter contention on sales.
3. **Restore safety in three layers:** epoch witness `sync-epoch.json` in the desktop data directory (outside backups); cloud refuses `(epoch, seq)` reuse with a different event id (`SequenceConflict`); either opens a new epoch whose first event is a `Rebase` snapshot; cloud rebases the mirror and records `RestoreRebase` discrepancies.
4. **Credential:** one-time pairing code (10 min, single use) then a per-home token `pkh_<32 hex>_<43 base64url>`, SHA-256 hashed on the cloud, sealed by Electron `safeStorage` in `sync-secrets.json` on the desktop, passed to the API as `Sync__HomeToken`; never in the database. New auth scheme `HomeToken` reaches only `api/sync/*`.
5. **One event per source posting** (`StockPosted` with all its move lines), plus `CouponIssued`, `CouponStatus`, `Checkpoint`, `Rebase`, `TransferEvent`. Payload is versioned JSON (`v: 1`).
6. **Master data by change feed** (`sync_master_changes`, served only below `pg_snapshot_xmin(pg_current_snapshot())`); accounts and taxes by code; items and warehouses by cloud id with `sync_id_map` for pre-existing local rows (matched by code at pairing).
7. **Inter-home transfer posting is gated on the stock owner.** Plan 5 ships the state machine, requests, approvals and inbox, and calls `IInterHomeStockPoster`; until the owner lands two document types, the registered poster refuses with `InterHomeTransferUnavailable` (409) and the UI says so.
8. **One migration** `AddStockSync` with every table in Task 2, generated after rebasing on `main`, dated the day it is generated (2026-12-09 or later), announced.
9. Defaults: push tick 60 s, backoff 5 s/30 s/2 min/10 min, batch 200, master pull 5 min and at shift open, checkpoint 02:00 local, offline flag 6 h, skew flag 5 min, unsent-event alert 1 h, acked rows kept 90 days.

## Global Constraints

- No inline or function-level code comments. Short commit messages, no Co-Authored-By, no attribution lines, never `--no-verify`.
- Stage files by name; `git diff --cached --ignore-all-space --stat` before every commit; never `git add -A`/`git add .`. Another agent may share the worktree: commit with `git commit --only -- <paths>`.
- The stock module is read-only for this plan: no change to `Pako.Domain/Inventory/*`, `StockService`, `StockDocumentService`, `InventoryController`, `StockDocumentsController`, posting rules or their tests.
- Contract before implementation (`CLAUDE.md`, `.claude/rules/backend.md`): records in `Pako.Api/Contracts/SyncContracts.cs`, stub actions marked `// CONTRACT STUB — replaced in <task>`, fixtures in `apps/web/src/mocks/sync-*.json`, client regenerated per `CLAUDE.md` hazard 6 with the API started `Desktop__Enabled=true`, committed together. No `Guid X = default` in records (`ContractOpenApiSchemaTests`).
- Migrations: only `AddStockSync` (Task 2). Never edit `AddSefRemoteSupport` or any merged migration; never `dotnet ef migrations remove`; regenerate an unmerged migration by deleting its three files by hand.
- Never set `Sef:AllowRemote`; no production change or deploy (the `api/sync/*` endpoints are a hosted change: deploying them is Erion's go); never drop `fiscal_documents`, `pos_registers.EncryptedPrivateKeyPem` or `PAKO_FISCAL_KEY*`; no merge, no push.
- Home tokens, pairing codes and `sync-secrets.json` contents never appear in a response (except the one pairing answer), log, exception, audit detail, backup or test output.
- Localization additive: backend keys in `ErrorMessages.resx` and `ErrorMessages.sq.resx`; web keys EN and SQ in `apps/web/src/i18n/messages.sync.ts` (new) registered like `messages.inventory.ts`. Quantities are displayed, never computed, in the browser.
- Web: `DataGrid` + `usePagedGrid` for lists, `EmptyState`, `TabButton`, `useConfirm`, theme tokens, links via `apps/web/src/lib/entityLinks.ts`.
- Tests: `PAKO_TEST_POSTGRES_CONNECTION="Host=localhost;Port=5434;Database=pako_dev;Username=postgres;Password=postgres"`; `dotnet test backend/Pako.Tests/Pako.Tests.csproj --filter "<filter>"`; `pnpm --filter web test|typecheck|lint`; `pnpm --filter @pako/desktop test|typecheck`.

## Review Focus

1. **Applied twice or never.** Duplicate batches, lost acks, kill between sequence commit and send, gap rewind. Pinned by Task 9 `Ingest_SameBatchTwice_AppliedOnce`, `Ingest_Gap_AnswersExpectedSeq_NothingApplied`, Task 8 `Upload_KillAfterSequenceCommit_ResendsSameSeq`.
2. **Restore rolls the cloud back.** Pinned by Task 7 `Startup_WitnessAhead_OpensNewEpoch`, `Startup_WitnessMissingButSequencesAssigned_OpensNewEpoch`, Task 9 `Ingest_SameSeqDifferentEventId_SequenceConflict`, `Ingest_Rebase_SetsBalances_RecordsDifferences`.
3. **Capture misses a move source.** Pinned by Task 5 `Capture_EveryMoveSourceProducesEvent` (bill, invoice, stock document of every type, POS sale, return, cancel).
4. **Cloud writes foreign stock.** Pinned by Task 4 `Guard_CloudPostingIntoHomedWarehouse_Refused_NothingSaved` for invoice, bill, stock document and POS.
5. **Token leakage and scope.** Pinned by Task 3 `HomeToken_OtherHomesEpoch_403`, `HomeToken_UserApi_401`, `Pairing_TokenNeverLogged`.

---

### Task 1: Contract

Owner: pako-backend (sonnet).

**Files:**
- Create: `backend/Pako.Api/Contracts/SyncContracts.cs`, `backend/Pako.Api/Controllers/SyncController.cs` (home-facing, `api/sync`), `SyncAdminController.cs` (user-facing, `api/companies/{companyId}/sync`), `DesktopSyncController.cs` (`api/desktop/sync`, desktop only); `apps/web/src/mocks/sync-homes.json`, `sync-home-status.json`, `sync-discrepancies.json`, `sync-network-stock.json`, `sync-transfers.json`, `sync-desktop-status.json`, `sync-events-request.json`, `sync-events-response.json`, `sync-master-response.json`.
- Modify: `packages/shared/src/generated/api-client.ts`.
- Test: `backend/Pako.Tests/SyncContractTests.cs`.

**Interfaces (Produces):**
- Home-facing: `POST api/sync/pair` (anonymous) `PairHomeRequest(string Code, string MachineName)` -> `PairHomeResponse(Guid HomeId, Guid CloudCompanyId, string Token)`; `POST api/sync/events` `SyncEventsRequest(Guid HomeId, Guid EpochId, IReadOnlyList<SyncEventDto> Events)` -> `SyncEventsResponse(long AppliedThrough, string Outcome, long? ExpectedSeq)` (`Outcome`: `Applied`, `Gap`, `SequenceConflict`, `EpochClosed`); `SyncEventDto(Guid EventId, long Seq, string Kind, DateTimeOffset OccurredAt, JsonElement Payload)`; `POST api/sync/epochs` `OpenEpochRequest(Guid EpochId, Guid? PreviousEpochId, string Reason)` -> 204; `POST api/sync/heartbeat` `HeartbeatRequest(DateTimeOffset ClockUtc, int UnsentEvents, DateTimeOffset? OldestUnsentAt, SefOutboxBands? Fiscal, string AppVersion)`; `GET api/sync/master?cursor=` -> `MasterDataResponse(long Cursor, IReadOnlyList<MasterItemDto> Items, IReadOnlyList<MasterPriceListDto> PriceLists, IReadOnlyList<MasterTaxDto> Taxes, IReadOnlyList<MasterWarehouseDto> Warehouses, IReadOnlyList<HomeTransferDto> Inbox)`; `POST api/sync/transfers/{id}/approve|ship|receive`.
- User-facing: `GET sync/homes` (paged) -> `HomeResponse(Guid Id, string Name, DateTimeOffset? LastSeenAt, bool Offline, long? ClockSkewMs, int UnsentEvents, DateTimeOffset? OldestUnsentAt, SefOutboxBands? Fiscal, Guid? CurrentEpochId, long AppliedThrough, DateTimeOffset? RevokedAt, int OfflineAfterHours)`; `POST sync/homes` `CreateHomeRequest(string Name)`; `POST sync/homes/{id}/pairing-code` -> `PairingCodeResponse(string Code, DateTimeOffset ExpiresAt)`; `POST sync/homes/{id}/revoke`; `PUT sync/homes/{id}/settings` `HomeSettingsRequest(int OfflineAfterHours)`; `PUT sync/warehouse-homes/{warehouseId}` `WarehouseHomeRequest(Guid? HomeId)`; `GET sync/discrepancies` (paged, `state=open|acknowledged`, `homeId`, `kind`) -> `DiscrepancyResponse(Guid Id, Guid HomeId, string Kind, Guid? WarehouseId, Guid? ItemId, string? LotNumber, decimal? HomeQuantity, decimal? MirrorQuantity, long? AsOfSeq, DateTimeOffset DetectedAt, DateTimeOffset? AcknowledgedAt, string? AcknowledgedBy, string? Note)`; `POST sync/discrepancies/{id}/acknowledge` `AcknowledgeRequest(string? Note)`; `GET sync/network-stock` (paged, `warehouseId`, `search`, `negativeOnly`) -> `NetworkStockRow(Guid WarehouseId, Guid ItemId, string ItemCode, string ItemName, decimal Quantity, decimal InTransit, Guid? HomeId, DateTimeOffset? AsOf)`; `GET|POST sync/transfers`, `POST sync/transfers/{id}/cancel`.
- Desktop: `GET api/desktop/sync/status` -> `DesktopSyncStatusResponse(bool Paired, Guid? HomeId, string? CloudUrl, Guid? EpochId, long LastAckedSeq, int Unsent, DateTimeOffset? OldestUnsentAt, DateTimeOffset? LastAckAt, string? LastError, int HeldMasterRows)`.
- `SefOutboxBands(int Pending, int Past24h, int Past36h, int Overdue, int Rejected)`.

- [ ] **Step 1:** Write `SyncContractTests`: each stub returns its fixture (`Stub_<Route>_ReturnsFixture`), `OpenApi_HasNoDefaultedStructs` covered by the existing `ContractOpenApiSchemaTests`, `DesktopSync_HiddenWhenDesktopDisabled`. Run: FAIL.
- [ ] **Step 2:** Implement records and stubs returning the fixtures; write fixtures.
- [ ] **Step 3:** Regenerate the client (hazard 6, `Desktop__Enabled=true`, port 5398, scratch DB, restore baseUrl, stop API by PID, drop DB). `pnpm --filter web typecheck`: pass.
- [ ] **Step 4:** Filter `SyncContract|ContractOpenApiSchemaTests`: pass.
- [ ] **Step 5:** Commit `contract(sync): homes, events, master, discrepancies, network stock`.

### Task 2: Schema `AddStockSync`

Owner: db-specialist (opus).

**Files:**
- Create: `backend/Pako.Domain/Sync/` `SyncHome.cs`, `SyncHomeCredential.cs`, `SyncPairingCode.cs`, `WarehouseHome.cs`, `SyncHomeEpoch.cs`, `SyncReceivedEvent.cs`, `MirrorStockMove.cs`, `MirrorStockBalance.cs`, `MirrorFiscalCoupon.cs`, `SyncDiscrepancy.cs`, `HomeTransfer.cs` (+ `HomeTransferLine`), `SyncMasterChange.cs`, `SyncLink.cs`, `SyncOutboxRow.cs`, `SyncIdMap.cs`; `backend/Pako.Infrastructure/Configurations/SyncConfigurations.cs`; migration `<yyyyMMddHHmmss>_AddStockSync.*`.
- Modify: `backend/Pako.Infrastructure/PakoDbContext.cs` (DbSets only), model snapshot (generated).
- Test: `backend/Pako.Tests/SyncSchemaTests.cs`.

**Interfaces (Produces), key shapes:**
- `sync_received_events` PK `(HomeId, EpochId, Seq)`, unique `EventId`. `mirror_stock_moves` PK `MoveId` (the home's `StockMove.Id`), columns `CompanyId, HomeId, EpochId, Seq, WarehouseId, ItemId, LotNumber, Date, QuantityDelta numeric(18,4), Kind, SourceType, SourceId, Reference`. `mirror_stock_balances` PK `(HomeId, WarehouseId, ItemId, LotKey)` with `LotKey` `''` for none, `Quantity numeric(18,4)`, `AsOfSeq`, `UpdatedAt`. `mirror_fiscal_coupons` unique `(CompanyId, RegisterId, CouponId)`, signed fields write-once by trigger `trg_mirror_fiscal_coupons_write_once` (status columns may change). `sync_outbox` local identity `Id`, unique `EventId`, partial index `(Id) WHERE "Seq" IS NULL AND "SupersededAt" IS NULL`, index `(EpochId, Seq)`. `sync_master_changes` identity `Id`, `Xid xid8 DEFAULT pg_current_xact_id()`, index `(CompanyId, Id)`. `sync_link` single row (check `Id = 1`). `warehouse_homes` PK `WarehouseId`, FK to `warehouses` restrict.
- Enums as strings: `SyncEventKind { StockPosted, CouponIssued, CouponStatus, Checkpoint, Rebase, TransferEvent }`, `DiscrepancyKind { CheckpointMismatch, RestoreRebase, TransferQuantity, CouponMissingOnHome, UnmappedItem }`, `HomeTransferState { Requested, Approved, Shipped, Received, Cancelled }`.

- [ ] **Step 1:** Failing tests: `Model_NoPendingChanges`, `ReceivedEvents_DuplicateSeq_UniqueViolation`, `MirrorCoupon_SignedColumnUpdate_Refused`, `MirrorCoupon_StatusUpdate_Allowed`, `MasterChange_XidDefaulted`, `SyncLink_SecondRow_Refused`.
- [ ] **Step 2:** Rebase the branch on `main` first (announce "one migration today: AddStockSync"), then `dotnet ef migrations add AddStockSync --project backend/Pako.Infrastructure --startup-project backend/Pako.Api`; add trigger SQL by hand in `Up`/`Down`.
- [ ] **Step 3:** Run filter `SyncSchema`: pass; full `dotnet build backend/Pako.Api/Pako.Api.csproj`.
- [ ] **Step 4:** Commit `feat(sync): schema` (body: "migration AddStockSync, announced").

### Task 3: Homes, pairing and the home token (cloud)

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/HomeRegistry.cs`, `HomeTokens.cs`, `backend/Pako.Api/Auth/HomeTokenAuthenticationHandler.cs`.
- Modify: `SyncAdminController.cs`, `SyncController.cs` (pair), `Program.cs` (scheme `HomeToken`, policy `SyncHome`), resx EN/SQ.
- Test: `backend/Pako.Tests/SyncHomeTests.cs`.

**Interfaces:**
- `HomeTokens.Generate() -> (string Token, string Hash)`, `HomeTokens.IsWellFormed(string)`, `HomeTokens.Hash(string)` (SHA-256 hex), compare with `CryptographicOperations.FixedTimeEquals`.
- `HomeRegistry.CreateAsync(companyId, name)`, `IssuePairingCodeAsync(homeId) -> (code, expiresAt)` (8 chars, Crockford base32, hash stored, 10 min, revokes earlier unused codes), `PairAsync(code, machineName) -> PairHomeResponse` (single use; revokes previous credentials of the home), `RevokeAsync(homeId)`.
- Claims: `home_id`, `company_id`. Policy `SyncHome` only on `SyncController` (except `pair`); user JWTs never satisfy it and home tokens never satisfy user policies.
- Admin endpoints require `RequireCompanyAccess(module: AccessModule.Inventory, approve: true)`.
- Keys: `SyncPairingCodeInvalid` (EN "This pairing code is wrong or has expired. Create a new one in the cloud." / SQ "Ky kod çiftimi është i gabuar ose ka skaduar. Krijoni një të ri në cloud."), `SyncHomeRevoked` (EN "This PC is no longer paired with the cloud. Pair it again." / SQ "Ky kompjuter nuk është më i çiftuar me cloud-in. Çiftojeni përsëri.").

- [ ] **Step 1:** Failing tests: `Pair_ValidCode_ReturnsTokenOnce_SecondUse_400`, `Pair_ExpiredCode_400_SyncPairingCodeInvalid`, `Pair_RevokesPreviousCredential`, `HomeToken_Valid_ReachesSyncRoutes`, `HomeToken_Revoked_401_SyncHomeRevoked`, `HomeToken_UserApi_401`, `UserJwt_SyncRoutes_401`, `HomeToken_OtherHomesEpoch_403`, `Pairing_TokenNeverLogged` (captured logs), `Token_StoredOnlyAsHash`.
- [ ] **Step 2:** Run filter `SyncHome`; FAIL. **Step 3:** Implement. **Step 4:** pass, plus `Auth|Desktop`.
- [ ] **Step 5:** Commit `feat(sync): homes, pairing and home token`.

### Task 4: Warehouse homes and the foreign-home guard

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Infrastructure/Sync/HomeGuard.cs`, `backend/Pako.Infrastructure/Sync/ISyncSide.cs` (`Cloud`, `Home(Guid homeId)`, `Off`).
- Modify: `PakoDbContext.cs` (call `HomeGuard.Check` in both `SaveChanges` overrides before `base.SaveChanges`), `SyncAdminController.cs` (`PUT warehouse-homes`), `Program.cs` (registers `ISyncSide`: `Off` unless sync configured; cloud = `Cloud` when `Desktop:Enabled` is false and `Sync:CloudEnabled` is true), resx.
- Test: `backend/Pako.Tests/SyncHomeGuardTests.cs`.

**Interfaces:**
- Guard: for every added `StockMove`, resolve both locations' `WarehouseId` (internal and transit only) and refuse when `warehouse_homes` names a home other than this side's (cloud: any home; desktop: any home but its own). Throws `HomeGuardException` -> 409 `WarehouseHomedElsewhere` (EN "This warehouse is managed on another PC. Request a transfer instead." / SQ "Kjo magazinë menaxhohet në një kompjuter tjetër. Kërkoni një transferim në vend të kësaj."), mapped by the existing exception middleware pattern. `Off` = no check (every existing test unaffected).
- Assigning a home to a warehouse that already has moves in the cloud database is refused (`WarehouseHasCloudStock`).

- [ ] **Step 1:** Failing tests: `Guard_CloudPostingIntoHomedWarehouse_Refused_NothingSaved` (Theory: invoice, bill, stock document Opening/Transfer/Count/WriteOff, POS sale), `Guard_CloudHomedWarehouse_PostsAsToday`, `Guard_DesktopPostingIntoOtherHome_Refused`, `Guard_Off_NoChange`, `AssignHome_WarehouseWithCloudMoves_409`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** filter `SyncHomeGuard|Stock|Inventory|Pos`: pass (stock module tests unchanged).
- [ ] **Step 5:** Commit `feat(sync): warehouse homes and foreign-home guard`.

### Task 5: Event capture on the home

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Infrastructure/Sync/SyncCapture.cs`, `backend/Pako.Domain/Sync/SyncPayloads.cs` (`StockPostedPayload`, `MoveLine`, `CouponIssuedPayload`, `CouponStatusPayload`).
- Modify: `PakoDbContext.cs` (call `SyncCapture.Capture(this, side)` after `HomeGuard`, before `base.SaveChanges`, both overrides; when no audit transaction is open the single `SaveChanges` is already atomic).
- Test: `backend/Pako.Tests/SyncCaptureTests.cs`.

**Interfaces:**
- Only when `ISyncSide` is `Home`. Groups added `StockMove`s by `(SourceType, SourceId)`; one `sync_outbox` row `StockPosted` per group: `{ v:1, sourceType, sourceId, reference, date, lines:[{ moveId, itemId, warehouseId, lotNumber, quantityDelta, kind }] }` where a move between two stock locations yields two lines (−q at source warehouse, +q at destination) and a move to or from a virtual location yields one; lots from the added `StockMoveLot` rows; cost fields never included. Added `FiscalDocument` -> `CouponIssued` (register id, branch, POS, coupon id, daily number, type, reference coupon id, verification no, issued at, `PosCouponDetails`, signature, QR, ATK status); modified `FiscalDocument.AtkStatus`/`AtkTransactionNo`/`AtkError`/`SentAt` -> `CouponStatus`.
- Local ids are written as they are; translation to cloud ids happens at upload (Task 8).

- [ ] **Step 1:** Failing tests: `Capture_EveryMoveSourceProducesEvent` (Theory over bill, invoice, every `StockDocumentType` that moves stock, POS sale, return, cancel, van sale), `Capture_TransferWithinHome_TwoLinesNetZero`, `Capture_RolledBackPosting_NoOutboxRow`, `Capture_BackdatedReplay_NoNewEvent_ForRewrittenMoves`, `Capture_CouponIssuedAndStatusChange`, `Capture_SideOff_NoRows`, `Capture_PayloadHasNoCostFields`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. If any source bypasses the change tracker, stop and report it (do not change the stock module).
- [ ] **Step 4:** filter `SyncCapture|Stock|Pos|Invoice|Bill`: pass.
- [ ] **Step 5:** Commit `feat(sync): capture stock moves and coupons into the outbox`.

### Task 6: Pairing on the desktop (Electron and link)

Owner: backend-dev (sonnet).

**Files:**
- Create: `apps/desktop/src/syncSecrets.ts` (+test), `apps/desktop/src/syncPair.ts` (+test); `backend/Pako.Api/Services/Sync/SyncLinkService.cs`; `backend/Pako.Api/Sync/SyncOptions.cs`.
- Modify: `apps/desktop/src/api.ts` (+test), `ipcChannels.ts`, `ipcGuard.ts` (+test), `preload.ts`, `main.ts`; `DesktopSyncController.cs`; `Program.cs`; `InventoryController` untouched (Warn is set through `PUT inventory/settings` from `SyncLinkService` via the same service method the controller uses, `StockService.SettingsAsync` then save).
- Test: `backend/Pako.Tests/SyncLinkTests.cs`.

**Interfaces:**
- `loadSyncSecrets(paths, deps) -> { ok: true; homeId; cloudUrl; localCompanyId; token } | { ok: false; reason: 'absent' | 'encryption-unavailable' | 'unreadable' }`, file `sync-secrets.json` `{ version: 1, homeId, cloudUrl, localCompanyId, sealedToken }`; unreadable is renamed `sync-secrets.unreadable-<stamp>.json`, never overwritten.
- IPC `sync:pair(cloudUrl, code, localCompanyId)` (admin only through the existing guard): main calls `POST <cloudUrl>/api/sync/pair`, seals the token, writes the file, restarts the API. IPC `sync:unpair` deletes the file after `useConfirm` in the page.
- `buildApiEnv` adds `Sync__CloudUrl`, `Sync__HomeId`, `Sync__HomeToken`, `Sync__LocalCompanyId` when paired. `SyncOptions.From(config, desktop)`: https only outside Development; token well-formed.
- `SyncLinkService.EnsureAsync()` at startup: creates `sync_link` (epoch null) for a new pairing; a different `HomeId` than the stored one opens a new epoch on next upload; sets `NegativeStock = Warn` for the local company; matches local items and warehouses to cloud ones by code into `sync_id_map` on the first master pull.

- [ ] **Step 1:** Failing tests: desktop `syncSecrets: sealed, no plain token`, `syncSecrets: unreadable set aside`, `syncPair: posts code, seals token, writes file, restarts api`, `syncPair: cloud 400 surfaces message, writes nothing`, `apiEnv: paired adds Sync vars`, `ipcGuard: sync channels need the main window`; backend `Link_FirstStart_CreatesLink_SetsNegativeWarn`, `Link_HomeChanged_MarksNewEpochNeeded`, `SyncOptions_HttpOutsideDevelopment_Refused`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** desktop test and typecheck, filter `SyncLink`: pass.
- [ ] **Step 5:** Commit `feat(desktop): pair a home with the cloud`.

### Task 7: Home epochs and the restore witness

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/EpochWitness.cs`, `HomeEpochs.cs`.
- Modify: `Program.cs` (startup check before the uploader starts); `apps/desktop/src/main.ts` restore flow calls `POST api/desktop/sync/after-restore` after the swap.
- Test: `backend/Pako.Tests/SyncEpochTests.cs`.

**Interfaces:**
- `EpochWitness(string dataDirectory)`: `Read() -> (Guid EpochId, long HighSeq)?`, `Write(epochId, highSeq)` (temp file, flush, atomic replace).
- `HomeEpochs.CheckAtStartupAsync()`: new epoch when link has no epoch; witness epoch differs; DB high seq < witness high seq; witness missing while the DB has assigned sequences; or the after-restore call was made. `OpenAsync(reason)` under the home lock: new `EpochId`, `NextSeq = 1`; outbox rows unacked from older epochs: `StockPosted`/`Checkpoint`/`Rebase`/`TransferEvent` get `SupersededAt`, coupon rows get `EpochId = null, Seq = null` (re-sequenced); inserts `Rebase` payload `{ v:1, previousEpochId, reason, balances:[{ warehouseId, itemId, lotNumber, quantity }] }` from `stock_balances`/`lot_balances` of homed warehouses as the first row; writes the witness; the uploader announces the epoch (`POST api/sync/epochs`) before its first batch.

- [ ] **Step 1:** Failing tests: `Startup_NoEpoch_OpensFirstEpochWithRebase`, `Startup_WitnessAhead_OpensNewEpoch`, `Startup_WitnessOtherEpoch_OpensNewEpoch`, `Startup_WitnessMissingButSequencesAssigned_OpensNewEpoch`, `Startup_WitnessMatches_NoNewEpoch`, `NewEpoch_SupersedesStock_ResequencesCoupons`, `Rebase_EqualsStockBalancesOfHomedWarehouses`, `AfterRestore_Endpoint_RefusedOnTillPort`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(sync): home epochs and restore witness`.

### Task 8: Uploader

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/SyncUploader.cs`, `SyncUploadJob.cs` (`BackgroundService`), `SyncCloudClient.cs` (typed `HttpClient`, `Authorization: HomeToken <token>`), `IdTranslator.cs`.
- Modify: `Program.cs` (registered only when the link and token exist), `DesktopSyncController.cs` (status real), resx.
- Test: `backend/Pako.Tests/SyncUploaderTests.cs` (cloud is a `WebApplicationFactory<Program>` on its own schema, the home a second schema).

**Interfaces:**
- `SyncUploader.RunOnceAsync(ct) -> UploadResult(int Sent, long AppliedThrough, string? Error)`: under `pg_try_advisory_lock` for the home (skip if held); assign sequences to up to 200 committed unsequenced rows ordered by `Id` in one transaction, update witness; send the oldest unacked batch; on `Applied` mark acked; on `Gap` set the send cursor to `ExpectedSeq` (if that row no longer exists, `HomeEpochs.OpenAsync("gap-unrecoverable")`); on `SequenceConflict` or `EpochClosed` open a new epoch; on 401 stop and record `SyncHomeRevoked`; network errors back off 5 s, 30 s, 2 min, 10 min.
- `SyncUploadJob`: wakes on a channel signal from `SyncCapture` commits (in-process notify after `SaveChanges`) or every 60 s.
- `IdTranslator`: local item and warehouse ids to cloud ids via `sync_id_map`; an unmapped item keeps the event unsent with `LastError = UnmappedItem:<code>` and blocks later events (order matters), surfaced in status.

- [ ] **Step 1:** Failing tests: `Upload_OldestFirst_SequencesGapless_UnderConcurrentSales` (20 parallel POS sales), `Upload_KillAfterSequenceCommit_ResendsSameSeq` (fault-injecting handler throws after the commit), `Upload_AckLost_RetrySameBatch_AppliedOnce`, `Upload_Gap_RewindsToExpected`, `Upload_GapBeyondRetention_OpensNewEpoch`, `Upload_Revoked_StopsAndReports`, `Upload_CloudDown_BacksOff_5_30_120_600`, `Upload_UnmappedItem_HoldsQueue_StatusShowsCode`, `Upload_TwoWorkers_OneSends`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(sync): uploader`.

### Task 9: Cloud ingest and mirror

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/SyncIngest.cs`, `MirrorApplier.cs`.
- Modify: `SyncController.cs` (`events`, `epochs`).
- Test: `backend/Pako.Tests/SyncIngestTests.cs`.

**Interfaces:**
- `SyncIngest.ApplyAsync(homeId, SyncEventsRequest) -> SyncEventsResponse`: one transaction, `pg_advisory_xact_lock` on the home; epoch must be open for the home (unknown epoch without an `epochs` announcement: `EpochClosed`); per event in order: `seq <= applied` and same `EventId` -> skip; different `EventId` -> rollback, `SequenceConflict`, flag home; `seq > applied + 1` -> rollback of nothing pending, `Gap` with `ExpectedSeq`; else apply and record `sync_received_events`.
- `MirrorApplier`: `StockPosted` -> `mirror_stock_moves` (insert-if-absent by `MoveId`) and `mirror_stock_balances` (+delta); every line's warehouse must be homed at this home, else the batch is refused `WarehouseNotHomedHere` and flagged. `Rebase` -> close the previous epoch (`AppliedThroughSeq`, reason), compute differences against current balances, set balances to the snapshot, write one `RestoreRebase` discrepancy per differing row (none for the very first epoch). `CouponIssued` -> upsert by `(CompanyId, RegisterId, CouponId)` (signed fields identical or `CouponMismatch` flag); `CouponStatus` -> forward-only status (`Accepted` is final). `Checkpoint` handled in Task 12; `TransferEvent` in Task 13.
- `POST api/sync/epochs`: opens the epoch; idempotent for the same id.

- [ ] **Step 1:** Failing tests: `Ingest_InOrder_AppliesMovesAndBalances`, `Ingest_SameBatchTwice_AppliedOnce`, `Ingest_Gap_AnswersExpectedSeq_NothingApplied`, `Ingest_SameSeqDifferentEventId_SequenceConflict`, `Ingest_UnannouncedEpoch_EpochClosed`, `Ingest_LineInForeignWarehouse_Refused`, `Ingest_Rebase_SetsBalances_RecordsDifferences`, `Ingest_FirstEpochRebase_NoDiscrepancies`, `Ingest_CouponTwice_OneRow_StatusForwardOnly`, `Ingest_CouponSignedFieldsDiffer_Flagged`, `Ingest_ConcurrentBatchesSameHome_Serialised`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass, plus Task 8's tests end to end.
- [ ] **Step 5:** Commit `feat(sync): cloud ingest and quantity mirror`.

### Task 10: Master data feed, pull and local edit refusal

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Infrastructure/Sync/MasterChangeCapture.cs` (cloud side: added or modified `Item`, `PriceList` and its lines, `TaxDefinition`, `Warehouse`, `WarehouseHome` -> `sync_master_changes`), `backend/Pako.Api/Services/Sync/MasterFeed.cs`, `MasterPuller.cs`, `MasterApplier.cs`, `backend/Pako.Api/Sync/CloudOwnedMasterDataFilter.cs`.
- Modify: `PakoDbContext.cs` (call on cloud side), `SyncController.cs` (`master`), `SyncUploadJob.cs` (pull every 5 min), `PosController` shift-open path triggers a pull through the job signal (no logic change), `Program.cs` (filter registered when the side is `Home`), resx.
- Test: `backend/Pako.Tests/SyncMasterTests.cs`.

**Interfaces:**
- `MasterFeed.ReadAsync(companyId, homeId, cursor) -> MasterDataResponse`: rows with `Id > cursor` and `Xid < pg_snapshot_xmin(pg_current_snapshot())`, latest version per entity, up to 500, plus the home's inbox.
- `MasterApplier`: upsert by cloud id or `sync_id_map`; accounts and tax definitions resolved by code; an item whose account code is missing is not applied and counted in `HeldMasterRows` with a `UnmappedItem` discrepancy upstream on next heartbeat; warehouses from other homes are created locally inactive-for-posting (guard from Task 4 refuses posting).
- `CloudOwnedMasterDataFilter`: on a paired home, write actions of `ItemsController`, `ItemVariantsController`, `PriceListsController`, `TaxesController` and warehouse create/update answer 409 `MasterDataOwnedByCloud` (EN "Items, prices and taxes are managed in the cloud for this PC. Change them there." / SQ "Artikujt, çmimet dhe tatimet për këtë kompjuter menaxhohen në cloud. Ndryshojini atje."). Unpaired desktops and the cloud: unchanged.

- [ ] **Step 1:** Failing tests: `Feed_InFlightTransaction_NotServedUntilCommitted_NoSkip`, `Feed_LatestVersionOnly`, `Pull_NewItem_SameCloudId_AccountsByCode`, `Pull_ExistingLocalItem_MatchedByCode_Mapped`, `Pull_MissingAccountCode_Held`, `Pull_Twice_Idempotent`, `Pull_InboxCarriesTransferRequests`, `Paired_ItemCreate_409_MasterDataOwnedByCloud`, `Unpaired_ItemCreate_Allowed`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass, plus filter `Item|PriceList|Tax`.
- [ ] **Step 5:** Commit `feat(sync): master data from the cloud`.

### Task 11: Heartbeat, staleness and alerts

Owner: pako-backend (sonnet).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/HomeStatus.cs`.
- Modify: `SyncController.cs` (`heartbeat`), `SyncAdminController.cs` (`homes` real, `settings`), `SyncUploadJob.cs` (heartbeat each tick, reads Sef.Local's `GET /v1/outbox/status` through the existing `SefClientFactory` in Local mode), `DesktopSyncController.cs`, `backend/Pako.Api/Services/Notifications/BackgroundJobs.cs` (cloud job every 10 min writing in-app notifications), resx.
- Test: `backend/Pako.Tests/SyncStatusTests.cs`.

**Interfaces:**
- `HomeStatus.Evaluate(home, now) -> HomeFlags(bool Offline, bool ClockSkew, bool UnsentOld, bool FiscalAttention)`: offline when `now - LastSeenAt > OfflineAfterHours` (default 6); skew when `|ClockUtc - receivedAt| > 5 min`; unsent old when `OldestUnsentAt` older than 1 h; fiscal attention when any of `Past24h`, `Past36h`, `Overdue`, `Rejected` > 0.
- Notifications keys `SyncHomeOffline`, `SyncHomeClockSkew`, `SyncHomeUnsentEvents`, `SyncHomeFiscalPending` (EN and SQ), one per flag transition.

- [ ] **Step 1:** Failing tests: `Heartbeat_UpdatesLastSeenAndStatus`, `Flags_OfflineAfterConfiguredHours`, `Flags_SkewOverFiveMinutes`, `Flags_FiscalBandsNonZero`, `Notification_OncePerTransition`, `DesktopStatus_ShowsUnsentAndLastAck`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(sync): heartbeat, staleness and alerts`.

### Task 12: Nightly checkpoint and discrepancies

Owner: pako-backend (sonnet).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/CheckpointJob.cs` (home), `CheckpointComparer.cs` (cloud, pure, in `Pako.Domain/Sync`).
- Modify: `MirrorApplier.cs` (`Checkpoint`), `SyncAdminController.cs` (discrepancies list and acknowledge real).
- Test: `backend/Pako.Tests/SyncCheckpointTests.cs`.

**Interfaces:**
- Home: at 02:00 local (and on demand from `POST api/desktop/sync/checkpoint`) inserts a `Checkpoint` outbox row whose payload `{ v:1, rows:[{ warehouseId, itemId, lotNumber, quantity }] }` is computed **at sequence assignment** under the home lock (the uploader fills it), so it means "everything before this seq".
- Cloud: `CheckpointComparer.Compare(homeRows, mirrorRows) -> IReadOnlyList<Difference>` (exact decimal compare, missing rows as zero); one `CheckpointMismatch` discrepancy per difference; nothing in the mirror changes. Acknowledge records user and note; a "resync" is a home-side `POST api/desktop/sync/rebase` (opens a new epoch with reason `manual`), never a cloud write.

- [ ] **Step 1:** Failing tests: `Comparer_Equal_NoDifferences`, `Comparer_MissingRowCountsAsZero`, `Checkpoint_AfterLostEvent_FlagsItem_DoesNotCorrect`, `Checkpoint_PayloadMatchesBalancesAtItsSeq` (sales posted while assigning land after it), `Acknowledge_RecordsUserAndNote`, `Discrepancies_Paged_FilterByHomeKindState`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(sync): nightly checkpoint and discrepancies`.

### Task 13: Transfers between homes

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/HomeTransfers.cs`, `IInterHomeStockPoster.cs`, `UnavailableInterHomeStockPoster.cs`.
- Modify: `SyncAdminController.cs`, `SyncController.cs` (`approve|ship|receive`), `MirrorApplier.cs` (`TransferEvent`), `MasterFeed.cs` (inbox), resx.
- Test: `backend/Pako.Tests/SyncTransferTests.cs`.

**Interfaces:**
- State machine on the cloud: `Requested -> Approved` (sending home or, for a cloud-homed source, a cloud user) `-> Shipped -> Received`, or `Cancelled` from Requested/Approved. Shipping and receiving are home-side actions recorded by `TransferEvent` payloads `{ v:1, transferId, half: 'out'|'in', lines:[{ itemId, lotNumber, quantity }] }` carried on the queue after the poster commits.
- `IInterHomeStockPoster { Task<Guid> PostOutAsync(Guid companyId, HomeTransfer t, CancellationToken ct); Task<Guid> PostInAsync(Guid companyId, HomeTransfer t, IReadOnlyList<HomeTransferLine> received, CancellationToken ct); }`. Registered implementation `UnavailableInterHomeStockPoster` throws 409 `InterHomeTransferUnavailable` (EN "Transfers between shops need an update of the stock module that is not installed yet." / SQ "Transferimet ndërmjet dyqaneve kërkojnë një përditësim të modulit të stokut që nuk është instaluar ende."). Within one home, transfers stay the existing stock document.
- Cloud in-transit per transfer = shipped minus received; receiving less or more writes a `TransferQuantity` discrepancy.
- `[OWNER]` ask to the stock module owner (send as a written brief, do not implement here): document types `TransferOut` (Cr inventory, Dr inter-home clearing account, stock to a per-warehouse transit location) and `TransferIn` (Dr inventory, Cr clearing, from transit), with the clearing account code chosen with the accounting firm.

- [ ] **Step 1:** Failing tests (fake poster): `Transfer_CloudRequest_ReachesSourceInbox`, `Transfer_ApproveShipReceive_StatesAndInTransit`, `Transfer_ReceiveShort_TransferQuantityDiscrepancy`, `Transfer_CancelAfterShip_Refused`, `Transfer_ShipByNonSourceHome_403`, `Transfer_DefaultPoster_409_InterHomeTransferUnavailable`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(sync): transfer requests and halves between homes`.

### Task 14: Network stock

Owner: pako-backend (sonnet).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/NetworkStockService.cs`.
- Modify: `SyncAdminController.cs` (`network-stock` real, plus `/export` with `[ProducesXlsx]` and `ExportLabels` keys `Export_NetworkStock_*` in both resx).
- Test: `backend/Pako.Tests/SyncNetworkStockTests.cs`.

**Interfaces:**
- Rows = cloud-homed warehouses from `stock_balances` (internal locations, `HomeId` null, `AsOf` now) union `mirror_stock_balances` (`AsOf` = home's last applied event time) plus `InTransit` from Task 13. Paged, searchable, `negativeOnly`. Reads `stock_balances` directly; `InventoryController` and `StockReportDataService` are untouched.

- [ ] **Step 1:** Failing tests: `NetworkStock_UnionsCloudAndMirror`, `NetworkStock_NegativeOnly`, `NetworkStock_AsOfPerHome`, `NetworkStock_Export_LabelsInSq`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(sync): network stock view`.

### Task 15: Web: Homes page

Owner: pako-frontend (sonnet).

**Files:**
- Create: `apps/web/src/pages/sync/Homes.tsx`, `HomeDetail.tsx`, `apps/web/src/pages/sync/Homes.test.tsx`, `apps/web/src/i18n/messages.sync.ts`.
- Modify: router, `config/navLayout.ts` (Inventory category, after stock items; nothing removed), i18n registration.

**Interfaces:** consumes `sync/homes`, `pairing-code`, `revoke`, `settings`, `warehouse-homes`. List via `DataGrid` + `usePagedGrid`; status chips with theme tokens (`bg-success`, `text-warning-foreground`, destructive for offline/fiscal); pairing code shown once in a dialog with expiry countdown; revoke behind `useConfirm`; warehouse home assignment with `Select`. Keys under `sync.homes.*` EN and SQ.

- [ ] **Step 1:** Failing tests: `homes_listsStatusFromFixture`, `homes_pairingCode_shownOnce`, `homes_revoke_confirmsThenCalls`, `homes_assignWarehouseHome`, `homes_emptyState`.
- [ ] **Step 2:** `pnpm --filter web test -- Homes`; FAIL. **Step 3:** Implement. **Step 4:** `test`, `typecheck`, `lint`: pass.
- [ ] **Step 5:** Commit `feat(web): homes and sync status`.

### Task 16: Web: Discrepancies, Network stock, Transfers

Owner: pako-frontend (sonnet).

**Files:**
- Create: `apps/web/src/pages/sync/Discrepancies.tsx`, `NetworkStock.tsx`, `HomeTransfers.tsx` and tests.
- Modify: `messages.sync.ts`, router, `navLayout.ts`.

**Interfaces:** discrepancies grid (filters home, kind, state; acknowledge with note dialog); network stock grid with "as of" per row, negative filter, Export button, item links via `itemPath`; transfers grid with new request form (source and destination warehouse, lines), cancel via `useConfirm`, the `InterHomeTransferUnavailable` message shown as an inline notice.

- [ ] **Step 1:** Failing tests: `discrepancies_acknowledgeWithNote`, `discrepancies_filterByKind`, `networkStock_asOfAndNegativeFilter`, `networkStock_itemLink`, `transfers_requestCreated`, `transfers_unavailableNoticeShown`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(web): discrepancies, network stock and transfers`.

### Task 17: Web (desktop): sync status and pairing

Owner: pako-frontend (sonnet).

**Files:**
- Modify: `apps/web/src/pages/settings/` desktop section (pair form, status, unpair, "resync" via `POST api/desktop/sync/rebase` behind `useConfirm`), the till's status area (unsent events count and age next to the fiscal status, warning colour after 1 h), `messages.sync.ts`; tests beside `Settings.desktop.test.tsx`.

**Interfaces:** consumes `api/desktop/sync/status`, IPC `sync:pair`/`sync:unpair` through the existing preload bridge (absent in the browser: section hidden).

- [ ] **Step 1:** Failing tests: `desktopSync_pairForm_callsIpc`, `desktopSync_statusShowsUnsentAndLastAck`, `desktopSync_unpairConfirms`, `till_unsentOverOneHour_warning`, `browser_noBridge_sectionHidden`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(web): desktop sync status and pairing`.

### Task 18: Scenario tests that pin Plan 5

Owner: qa-engineer (sonnet).

**Files:** Create `backend/Pako.Tests/SyncScenarioTests.cs` (cloud factory + two home schemas, fault-injecting `HttpMessageHandler`), `[Trait("Category","SyncScenario")]`.

- [ ] **Step 1:** Tests: `TwoHomes_SalesWhileCloudDown_DrainAfter_MirrorEqualsHomes`, `DuplicateDelivery_EveryBatchTwice_MirrorUnchanged`, `RestoreOlderBackup_NewEpoch_MirrorRebased_DifferencesListed` (snapshot schema, post more, restore copy, delete witness), `RestoreUndetectedByWitness_CaughtBySequenceConflict`, `NightlyCheck_AfterInjectedLoss_FlagsOnlyThatItem`, `CouponsCopied_ViaQueue_StatusFollows`.
- [ ] **Step 2:** Run `--filter Category=SyncScenario`; fix harness issues only, product failures go back to their task. Kill-mid-upload at process level, 48 h offline, and power loss belong to Plan 6.
- [ ] **Step 3:** Commit `test(sync): scenarios`.

### Task 19: Runbook and repo notes

Owner: tech-writer (sonnet).

**Files:** Create `docs/STOCK_SYNC.md` (model, tables, protocols, epochs, pairing, alerts, what the cloud may not do, the `[OWNER]` ask, `[ERION]` steps); modify `CLAUDE.md` "Things that already exist" (sync capture in `SaveChanges`, foreign-home guard, mirror tables are quantity-only, `sync-secrets.json` outside backups).

- [ ] **Step 1:** Write; grep every named type, route, env var and key against the code.
- [ ] **Step 2:** Commit `docs: stock sync runbook`.

---

## `[ERION]` steps

- **S1 Two real machines.** Windows PC A (home) and the hosted staging cloud. Build with Plan 4 E5 test config. On staging create a home, assign the shop warehouse, pair PC A with the code. Sell 20 items on a LAN till PC; within 2 min staging network stock shows them. Pull the network cable for 1 h, sell 50 more, plug back: all arrive, Homes page showed "offline" after the configured hours (set to 1 for the test), no duplicates. Needs Erion: staging deploy of `api/sync/*` (hosted change).
- **S2 Restore on a real PC.** On PC A take a backup, sell 10, restore the backup in the app: the Homes page shows a new epoch and `RestoreRebase` discrepancies for exactly those items; acknowledge them.
- **S3 Production.** Deploying `api/sync/*` and the migration `AddStockSync` to production, and pairing any real shop: Erion's explicit go.
- **S4 Decisions.** Confirm the design's section 11 decisions, especially the quantity-only mirror (no ledger consolidation), Warn on homes, and cloud-owned master data blocking local item edits for paired PCs.
- **S5 Accounting.** With the partner accounting firm: is each desktop company the same legal entity as the cloud company, and the clearing account for inter-home transfers (feeds the `[OWNER]` ask).
- **S6 ATK.** Whether the cloud copy of signed coupons needs any notification under Art. 7(4) (it changes no generation, storage or transmission to ATK).

## Self-review

- **Spec coverage:** ownership rule 1: Tasks 2, 4; rule 2 (movements, sequence, epochs, idempotent apply): Tasks 5, 7, 8, 9; rule 3 transfers: Task 13 (posting gated on `[OWNER]`); rule 4 allocation: transfers within the cloud use the existing stock document, between homes Task 13; rule 5 negative allowed and flagged: Tasks 6 (Warn), 14 (`negativeOnly`); rule 6 master data: Task 10; rule 7 frequency and nightly check: Tasks 8, 10, 12; rule 8 coupons on the queue: Tasks 5, 9; heartbeat and alerts: Tasks 11, 17; security: Tasks 3, 6; cloud may not post: Task 4; UI: Tasks 15-17; failure modes: Tasks 8, 9, 18.
- **Stock module untouched:** capture and guard live in `PakoDbContext` and `Pako.Infrastructure/Sync`; reads only. Task 5 stops rather than modifying a source that bypasses the tracker.
- **Type consistency:** `SyncEventsRequest/Response` (1) used by 8, 9; `ISyncSide` (4) used by 5, 10; `HomeEpochs.OpenAsync` (7) used by 8, 12; `IInterHomeStockPoster` (13) only; `SefOutboxBands` (1) filled in 11 from Plan 4's `OutboxStatusResponse`.
- **Order:** 1 contract, 2 schema, then cloud identity (3, 4), home capture and transport (5-8), cloud apply (9), then features (10-14), web (15-17), scenarios and docs (18, 19). Every task leaves the full PAKO suite green.
- **Proportion:** interfaces, test names and decisions; no code bodies.
