# SEF Plan 5: stock ownership sync Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Each desktop main PC (a "home") replicates its stock movements and signed coupons to the cloud PAKO through an ordered, idempotent, epoch-safe queue; the cloud owns master data, mirrors every home's stock, runs a nightly per-item check and shows homes, staleness and discrepancies, without changing how stock is posted.

**Architecture:** Additive only. Capture lives in `PakoDbContext.SaveChanges` beside the audit capture: added `StockMove`/`StockMoveLot` rows in warehouses homed at this home and added or status-changed `FiscalDocument` rows become `sync_outbox` rows in the same `SaveChanges`, and a guard refuses any move on a warehouse homed elsewhere. A desktop `SyncUploader` (one worker per home, advisory lock) assigns `(epoch, sequence)` to committed rows oldest first and posts batches to new cloud endpoints under `api/sync/*`, authenticated with a per-home token sealed by Electron outside the database. The cloud applies in order into separate quantity-only mirror tables (`mirror_stock_moves`, `mirror_stock_balances`, `mirror_fiscal_coupons`), never into its own stock ledger. Master data flows down by a change feed. A restored desktop database is detected by an epoch witness file and a cloud content check and handled by a new epoch that starts with a snapshot rebase.

**Tech Stack:** .NET 10, ASP.NET Core, EF Core 10.0.11, Npgsql 10.0.3, xUnit on real Postgres; Vite 7, React 19, react-intl, vitest; Electron 45, TypeScript 5.9, vitest 4.

**Spec:** `docs/superpowers/specs/2026-12-09-desktop-only-and-stock-ownership-design.md` (all sections). Base: `docs/superpowers/specs/2026-12-07-sef-separation-design.md` as amended. Plan 4 (`docs/superpowers/plans/2026-12-09-sef-plan-4-local-desktop.md`) is a prerequisite for the coupon leg (Tasks 9 and 11 consume `Sef:Mode=Local`, `GET /v1/outbox/status`, `sef-secrets.json`).

**Branch:** `feat/stock-sync`, stacked on unmerged `feat/sef-separation`. Merge order: `feat/sef-separation` first, then `feat/stock-sync`.

## Preflight

Verified in code at `2466c6a` (worktree `stock-sync`, branch `feat/stock-sync`; supersedes the earlier check at `9ac060f`). Line numbers below are current; cite current lines when they drift.

- `StockMove` (`backend/Pako.Domain/Inventory/StockMove.cs:28-58`): `Guid Id` (`:30`) set as `Guid.CreateVersion7` (`backend/Pako.Api/Services/StockService.cs:291`); `long Sequence` (`:33`) is `UseIdentityAlwaysColumn` (`backend/Pako.Infrastructure/Configurations/InventoryConfigurations.cs:70`): increasing per database, not per company, and assigned at insert, not commit. Moves carry `FromLocationId`, `ToLocationId`, `Quantity`, `Kind` (`Receipt`, `Issue`, `Transfer`, `Revaluation`), `SourceType` (`Bill`, `Invoice`, `StockDocument`, `Pos`; van sales have no source of their own), `SourceId`, `SourceLineId`, `Reference`.
- Moves are "never edited once written" (`StockMove.cs:24`) for quantity and source, **but** a back-dated posting rewrites `UnitCost`, `Value`, `ValueDelta`, `Correction`, `QtyAfter`, `AvgCostAfter`, `ValueAfter` of later moves (`StockService.cs:321-334`). Nothing deletes a `StockMove` (no `StockMoves.Remove`/`RemoveRange`/`ExecuteDelete` in `backend/Pako.Api` or `Pako.Infrastructure`); no raw SQL or `ExecuteUpdate` writes `stock_moves`, `stock_move_lots`, `stock_balances`, `lot_balances` or fiscal status columns. So: replicate quantity and source fields only.
- Lots: `stock_balances` is keyed `(ItemId, LocationId)` with no lot; lots live in `lot_balances (LotId, LocationId)` and `stock_move_lots (StockMoveId, LotId, Quantity)` with the number on `lots.Number`. Hence the shared lot-key rule (Decision 10).
- Stock documents: drafts are editable and discardable; posted ones are not (`StockDocumentsController.cs:199-210`). Transfers are one document created and posted in one call (`StockDocumentsController.cs:133-136,156`), moving stock straight from one warehouse's stock location to another's (`StockDocumentService.cs:280-285`). `LocationUsage.Transit` exists (`Warehouse.cs:27`) but no code in `Pako.Api` creates a transit location. Stock-moving `StockDocumentType`s: `Opening`, `Transfer`, `Count`, `WriteOff`, `Receipt`, `Delivery`, `SiteIssue` (`WriteDown` moves none).
- `StockSettings.NegativeStock` defaults to `Block` (`StockSettings.cs:25`); `Warn` allows negative stock and corrects cost later (`:10-11`); set by `PUT .../inventory/settings` (`InventoryController.cs:203-216`).
- Offline arrival: `PosOrder.CreatedOffline` (`PosOrder.cs:50`) lets an order into a closed session or inactive register (`PosService.cs:203-205`). Not used by this plan: tills on the LAN sell through the main PC, so the main PC's database is always the writer.
- Capture point: `PakoDbContext.SaveChanges` (`backend/Pako.Infrastructure/PakoDbContext.cs:232-278`) and `SaveChangesAsync` (`:280-335`) run `AuditCapture.Capture` (`:237`, `:286`) and, **only when audit entries are pending**, open a transaction with a per-company advisory lock (`:254`, `:303-304`); otherwise they return `base.SaveChanges` early (`:239-241`, `:288-291`). Stock and fiscal entities carry no `[Audited]` attribute, so the sync guard and capture must sit after `AuditCapture.Capture` and **before** that early return; a single `SaveChanges` is atomic on its own. Constructor today: `(options, IAuditContext? auditContext = null)` (`:25`).
- Desktop identity: a company is created with `Guid.NewGuid()` (`CompaniesController.cs:96`); first-run setup creates only the administrator (`DesktopSetupController.cs:32-54`). Desktop and cloud company ids therefore differ; there is no link between them today.
- Desktop-only controllers are hidden on the hosted cloud by an explicit type list in `DesktopControllerFeatureProvider` (`backend/Pako.Api/Controllers/DesktopLicenseController.cs:33-44`, list at `:41`), not by convention. `DesktopAuditController` (`[Route("api/desktop/audit-verify")]`, `[AllowAnonymous]`, protected by `LaunchSecretMiddleware`) is called by Electron with the launch cookie (`apps/desktop/src/main.ts:302-305`).
- No sync exists: no desktop to cloud upload anywhere in `backend/Pako.Api` or `apps/desktop/src` (grep `sync|upload|cloud`); the untracked desktop design states "No sync of any kind" (`/Users/erionavdiu/dev/pako/docs/superpowers/specs/2026-11-16-desktop-app-design.md:19`). Backups are `pg_dump` plus manifest and zip only the dump, the Sef store and the manifest (`apps/desktop/src/backup.ts:126-129`), so files in `dataDir` (`sync-secrets.json`, `sync-epoch.json`) are outside backups; restore swaps the database (`restoreBackup`, `backup.ts:358`; restore flow `main.ts:383-420`, kept/put-back decided by `settleVerify`).
- Desktop database is bundled Postgres 16, so advisory locks and `pg_current_xact_id()` exist on both sides.
- Coupons on the desktop: in `Sef:Mode=Local` (Plan 4 Task 9) PAKO stores `fiscal_documents` rows as `SefManaged` and `SefCouponSync` updates `AtkStatus`/`AtkTransactionNo`/`AtkError` through tracked entities (`backend/Pako.Api/Services/Sef/SefCouponSync.cs:85-95`; raw SQL there only leases `NextRetryAt`, `:25-35`; job every 10 s, `SefCouponSyncJob.cs:9`). Fields: `FiscalDocument.cs:27-58`.
- Desktop API surface rules: `TillNetworkMiddleware` lets till devices reach only the till; `/api/desktop/*` is refused on the till port (`backend/Pako.Api/Desktop/TillNetworkMiddleware.cs:15-40`).
- Auth: one `AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(...)` (`Program.cs:271-295`) and `AddAuthorization()` with no policies (`:297`). `AuthRateLimit.Policy` exists (`backend/Pako.Api/Auth/AuthRateLimit.cs:12`).
- Background jobs: dedicated `BackgroundService` registered under `BackgroundJobs:Enabled` (`SefCouponSyncJob`, `Program.cs:193-198`), or daily `IScheduledJob` (runs at most once per UTC day, `BackgroundJobs.cs:10-14,229-275`).
- Tests: `PostgresTestDatabase.CreateAsync` makes one schema per test (`backend/Pako.Tests/PostgresTestDatabase.cs:56`), so a test can hold a "cloud" and a "home" database side by side. Factory tests exist (`DesktopModeTests.cs`, `SefModeOptionsTests.cs`).
- Last PAKO migration on this branch: `20261208161603_AddSefRemoteSupport` (unmerged). `main` HEAD `206bb45`.

Unknown, pinned by a test or an `[ERION]` step:

- Whether EF Core picks up entities added inside the `SaveChanges` override before `base.SaveChanges` in all paths (Task 5 asserts every move source produces an event; a source that bypasses the change tracker fails that test). Not expected to trigger: no bypass found at `2466c6a`.
- `safeStorage` behaviour for a second sealed file on Windows (`[ERION]` E2 of Plan 4 covers the mechanism).
- Real two-PC behaviour on a shop LAN with a flaky uplink (`[ERION]` S1).

## Decisions made (Erion to check)

1. **Mirror = separate quantity-only tables.** Mirrored stock never goes through `StockService`; no journal entries or cost in the cloud for homed stock. Cloud stock pages keep reading their own tables; a new combined "network stock" endpoint unions cloud-homed `stock_balances` with `mirror_stock_balances` (Task 14). `mirror_stock_moves` is keyed `(MoveId, WarehouseId, LotKey)` because one move yields two lines (transfer) or one line per lot. Cost if wrong: a later ledger consolidation needs its own design.
2. **Sequence at upload, not capture.** Capture writes unsequenced rows; the uploader assigns `(epoch, seq)` under `pg_advisory_xact_lock(hashtextextended('sync-home:'||homeId,0))` to committed rows ordered by local identity, commits, then sends. Gapless, stable on retry, no counter contention on sales. Two snapshot points run as one `REPEATABLE READ` transaction under that lock: opening an epoch (Task 7: supersede every unacked stock-kind row visible in the snapshot, sequenced or not, and read the `Rebase` balances in the same snapshot) and sequencing a `Checkpoint` (Task 12: sequence every visible unsequenced row first, ignoring the batch cap, then the checkpoint last with balances from the same snapshot). So a snapshot always means "everything up to its sequence".
3. **Restore safety in three layers:** epoch witness `sync-epoch.json` in the desktop data directory (outside backups), written after the sequencing transaction commits; cloud refuses `(epoch, seq)` reuse with a different event id (`SequenceConflict`); either opens a new epoch whose first event is a `Rebase` snapshot; cloud rebases the mirror and records `RestoreRebase` discrepancies. Any new pairing (even of the same home id) also opens a new epoch.
4. **Credential:** one-time pairing code (10 min, single use, rate limited) then a per-home token `pkh_<32 hex>_<43 base64url>`, SHA-256 hashed on the cloud, sealed by Electron `safeStorage` in `sync-secrets.json` on the desktop, passed to the API as `Sync__HomeToken`; never in the database. New auth scheme `HomeToken` reaches only `api/sync/*`.
5. **One event per source posting per `SaveChanges` call** (`StockPosted` with its move lines in warehouses homed here), plus `CouponIssued`, `CouponStatus`, `Checkpoint`, `Rebase`, `TransferEvent`. Payload is versioned JSON (`v: 1`). Lines in warehouses not homed here are not captured (spec 5.3); the desktop status counts them so the gap is visible.
6. **Master data by change feed** (`sync_master_changes`, served only below `pg_snapshot_xmin(pg_current_snapshot())`); accounts and taxes by code; items and warehouses by cloud id with `sync_id_map` for pre-existing local rows (matched by code on the first master pull). On the desktop `warehouse_homes` is keyed by the local warehouse id. A change in which warehouses are homed here opens a new epoch so the mirror gets a baseline.
7. **Inter-home transfer posting is gated on the stock owner.** Plan 5 ships the state machine, requests, approvals and inbox. On the cloud `Shipped`/`Received` change only when a `TransferEvent` half is ingested (ordered with stock); the `ship|receive` routes go through `IInterHomeStockPoster`, which in Plan 5 is `UnavailableInterHomeStockPoster` (409 `InterHomeTransferUnavailable`). No desktop inbox UI in Plan 5.
8. **One migration** `AddStockSync` with every table and column in Task 2, generated on top of the current head `20261208161603_AddSefRemoteSupport` (no rebase on `main`: this branch is stacked on unmerged `feat/sef-separation`), timestamp later than it, announced. Cost if wrong: the migration may need regenerating at merge.
9. Defaults: push tick 60 s, backoff 5 s/30 s/2 min/10 min, batch 200, master pull 5 min and at shift open, checkpoint 02:00 local, offline flag 6 h, skew flag 5 min, unsent-event alert 1 h, acked rows kept 90 days, cloud status job every 10 min.
10. **One lot-key rule** (`backend/Pako.Domain/Sync/SyncLotKey.cs`) for capture, rebase, mirror and checkpoint: a lot-tracked quantity is keyed by `lots.Number` (from `stock_move_lots`/`lot_balances`); any remainder (move quantity minus the sum of its lot quantities, or `stock_balances` minus the sum of `lot_balances` per location) is keyed `''`; zero rows are omitted.
11. **Deferred, listed in the runbook:** `CouponMissingOnHome` is an enum value no task produces (the `Rebase` payload carries no coupon list); `PriceChange` documents are not blocked on paired homes; no desktop UI for the transfer inbox.

## Global Constraints

- No inline or function-level code comments. Short commit messages, no Co-Authored-By, no attribution lines, never `--no-verify`.
- Stage files by name; `git diff --cached --ignore-all-space --stat` before every commit; never `git add -A`/`git add .`. Another agent may share the worktree: commit with `git commit --only -- <paths>`. Never commit anything under `.superpowers/`.
- Never touch the other worktree `/Users/erionavdiu/dev/pako/.claude/worktrees/sef-separation`. Local ports: API for client regeneration on **5399** (not 5398 or 5248); test Postgres is the shared `pako-test-pg` on :5434 (schema per test).
- The stock module is read-only for this plan: no change to `Pako.Domain/Inventory/*`, `StockService`, `StockDocumentService`, `InventoryController`, `StockDocumentsController`, posting rules or their tests.
- Contract before implementation (`CLAUDE.md`, `.claude/rules/backend.md`): records in `Pako.Api/Contracts/SyncContracts.cs`, stub actions marked `// CONTRACT STUB — replaced in <task>`, fixtures in `apps/web/src/mocks/sync-*.json`, client regenerated per `CLAUDE.md` hazard 6 with the API started `Desktop__Enabled=true`, `ASPNETCORE_ENVIRONMENT=Development` on port 5399, committed together. No `Guid X = default` in records (`ContractOpenApiSchemaTests`). Paged lists return the existing paged shape (`ListContracts.cs`) with `page/pageSize/search/sort`. No response shape changes after Task 1 without saying so.
- Migrations: only `AddStockSync` (Task 2). Never edit `AddSefRemoteSupport` or any merged migration; never `dotnet ef migrations remove`; regenerate an unmerged migration by deleting its three files by hand.
- Never set `Sef:AllowRemote`; no production change or deploy (the `api/sync/*` endpoints are a hosted change: deploying them is Erion's go); never drop `fiscal_documents`, `pos_registers.EncryptedPrivateKeyPem` or `PAKO_FISCAL_KEY*`; no merge, no push.
- Home tokens, pairing codes and `sync-secrets.json` contents never appear in a response (except the one pairing answer), log, exception, audit detail, backup or test output. The Sef.Local child (`inheritEnv: false`, allowlist in `spawn.ts`) never receives `Sync__*`.
- Localization additive: backend keys in `ErrorMessages.resx` and `ErrorMessages.sq.resx`; web keys EN and SQ in `apps/web/src/i18n/messages.sync.ts` (new) registered in `messages.ts` like `messages.inventory`; Albanian with proper diacritics. Quantities are displayed, never computed, in the browser.
- Web: `DataGrid` + `usePagedGrid` for lists, `EmptyState`, `TabButton`, `useConfirm`, `Select` (tests use `chooseOption`), theme tokens, links via `apps/web/src/lib/entityLinks.ts`, desktop bridge via `apps/web/src/lib/desktopBridge.ts` (`window.pakoDesktop`).
- Tests: `PAKO_TEST_POSTGRES_CONNECTION="Host=localhost;Port=5434;Database=pako_dev;Username=postgres;Password=postgres"`; `dotnet test backend/Pako.Tests/Pako.Tests.csproj --filter "<filter>"`; `pnpm --filter web test|typecheck|lint`; `pnpm --filter @pako/desktop test|typecheck`. Re-run a failure alone before calling it a regression.

## Review Focus

1. **Applied twice or never.** Duplicate batches, lost acks, kill between sequence commit and send, gap rewind, two lines of one move. Pinned by Task 9 `Ingest_SameBatchTwice_AppliedOnce`, `Ingest_Gap_AnswersExpectedSeq_NothingApplied`, `Ingest_TransferMoveTwoLines_BothApplied`, `Ingest_MoveWithTwoLots_BothApplied`, Task 8 `Upload_KillAfterSequenceCommit_ResendsSameSeq`.
2. **Restore rolls the cloud back, or a snapshot counts a row twice.** Pinned by Task 7 `Startup_WitnessAhead_OpensNewEpoch`, `Startup_WitnessMissingButSequencesAssigned_OpensNewEpoch`, `NewEpoch_UnsequencedStockRowInSnapshot_Superseded_CountedOnceInRebase`, Task 9 `Ingest_SameSeqDifferentEventId_SequenceConflict`, `Ingest_Rebase_SetsBalances_RecordsDifferences`, Task 12 `Checkpoint_SequencedLast_AfterEveryVisibleRow_IgnoresBatchCap`, Task 18 `RestoreUndetectedByWitness_CaughtBySequenceConflict`.
3. **Capture misses a move source, or never runs.** Pinned by Task 5 `Capture_EveryMoveSourceProducesEvent` (bill, invoice, stock document of every stock-moving type, POS sale, return, cancel), `Capture_NoAuditedEntityInSave_RowStillWritten`, Task 6 `SyncSide_PairedOptions_RegistersHome`.
4. **Cloud writes foreign stock.** Pinned by Task 4 `Guard_CloudPostingIntoHomedWarehouse_Refused_NothingSaved` for invoice, bill, every stock-moving stock document type and POS, and `AssignHome_SideNotCloud_409`.
5. **Token leakage and scope.** Pinned by Task 3 `HomeToken_OtherHomesEpoch_403`, `HomeToken_UserApi_401`, `Pairing_TokenNeverLogged`; Task 1 `DesktopSync_HiddenWhenDesktopDisabled`.

---

**Execution order:** 1, 2, 3, 4, 5, 6, 7, **9, 8**, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19. Task numbers are stable (SDD scripts extract a task by its number); Task 9 runs **before** Task 8 so the uploader's tests run against the real cloud ingest. Wherever a task below says "Task 8" or "Task 9", it means the task by that number, whatever its position in the order.

### Task 1: Contract

Owner: pako-backend (sonnet).

**Files:**
- Create: `backend/Pako.Api/Contracts/SyncContracts.cs`, `backend/Pako.Api/Controllers/SyncController.cs` (home-facing, `api/sync`), `SyncAdminController.cs` (user-facing, `api/companies/{companyId}/sync`), `DesktopSyncController.cs` (`api/desktop/sync`, desktop only); `apps/web/src/mocks/sync-homes.json`, `sync-home-status.json`, `sync-discrepancies.json`, `sync-network-stock.json`, `sync-transfers.json`, `sync-desktop-status.json`, `sync-events-request.json`, `sync-events-response.json`, `sync-master-response.json`.
- Modify: `backend/Pako.Api/Controllers/DesktopLicenseController.cs` (add `typeof(DesktopSyncController)` to the hidden list in `DesktopControllerFeatureProvider`, `:41`); `packages/shared/src/generated/api-client.ts`.
- Test: `backend/Pako.Tests/SyncContractTests.cs`.

**Interfaces (Produces).** Every record below is final: later tasks implement these shapes and do not change them. `Kind`, `Outcome` and `State` strings are the enum names of Task 2.

- Home-facing (`SyncController`, `api/sync`):
  - `POST api/sync/pair` (anonymous) `PairHomeRequest(string Code, string MachineName)` -> `PairHomeResponse(Guid HomeId, Guid CloudCompanyId, string Token)`.
  - `POST api/sync/events` `SyncEventsRequest(Guid HomeId, Guid EpochId, IReadOnlyList<SyncEventDto> Events)` -> `SyncEventsResponse(long AppliedThrough, string Outcome, long? ExpectedSeq, string? Reason)`; `Outcome`: `Applied`, `Gap`, `SequenceConflict`, `EpochClosed`, `Refused` (`Reason` = the `DiscrepancyKind` name that refused the batch, e.g. `WarehouseNotHomedHere`; null otherwise). `SyncEventDto(Guid EventId, long Seq, string Kind, DateTimeOffset OccurredAt, JsonElement Payload)` (check the NSwag output type for `JsonElement`).
  - `POST api/sync/epochs` `OpenEpochRequest(Guid EpochId, Guid? PreviousEpochId, string Reason)` -> 204.
  - `POST api/sync/heartbeat` `HeartbeatRequest(DateTimeOffset ClockUtc, int UnsentEvents, DateTimeOffset? OldestUnsentAt, SefOutboxBands? Fiscal, string AppVersion, int HeldMasterRows, IReadOnlyList<string>? UnmappedItemCodes)` -> 204.
  - `GET api/sync/master?cursor=` -> `MasterDataResponse(long Cursor, IReadOnlyList<MasterItemDto> Items, IReadOnlyList<MasterPriceListDto> PriceLists, IReadOnlyList<MasterTaxDto> Taxes, IReadOnlyList<MasterWarehouseDto> Warehouses, IReadOnlyList<HomeTransferDto> Inbox)`.
  - `POST api/sync/transfers/{id}/approve` -> `HomeTransferDto`; `POST api/sync/transfers/{id}/ship` -> `HomeTransferDto`; `POST api/sync/transfers/{id}/receive` `ReceiveHomeTransferRequest` -> `HomeTransferDto`.
- Master and transfer records:
  - `MasterItemDto(Guid Id, int Code, string Name, string Unit, string Type, bool TrackInventory, bool TrackLots, string? RevenueAccountCode, string? ExpenseAccountCode, string? InventoryAccountCode, string? TaxCode, decimal? DefaultUnitPrice, bool IsActive, long Version)` (cloud id; accounts and tax by code; `Version` = the `sync_master_changes.Id` it was served from).
  - `MasterPriceListDto(Guid Id, string Name, Guid? WarehouseId, bool IsCustomerList, bool IsActive, long Version, IReadOnlyList<MasterPriceListLineDto> Lines)`; `MasterPriceListLineDto(Guid ItemId, decimal Price, decimal MinQuantity, DateOnly ValidFrom)`.
  - `MasterTaxDto(string Code, string Name, decimal Rate, string Type, bool IsActive, long Version)` (by code).
  - `MasterWarehouseDto(Guid Id, string Code, string Name, bool IsActive, Guid? HomeId, long Version)` (cloud id; `HomeId` null = cloud-homed).
  - `HomeTransferLineDto(Guid ItemId, string? LotNumber, decimal Quantity)`.
  - `HomeTransferDto(Guid Id, Guid SourceWarehouseId, Guid DestinationWarehouseId, Guid? SourceHomeId, Guid? DestinationHomeId, string State, DateTimeOffset RequestedAt, string? Note, IReadOnlyList<HomeTransferLineDto> Lines)`.
  - `CreateHomeTransferRequest(Guid SourceWarehouseId, Guid DestinationWarehouseId, string? Note, IReadOnlyList<HomeTransferLineDto> Lines)`.
  - `HomeTransferResponse(Guid Id, Guid SourceWarehouseId, string SourceWarehouseName, Guid DestinationWarehouseId, string DestinationWarehouseName, Guid? SourceHomeId, Guid? DestinationHomeId, string State, int LineCount, decimal ShippedQuantity, decimal ReceivedQuantity, DateTimeOffset RequestedAt, string? RequestedBy, DateTimeOffset? ApprovedAt, DateTimeOffset? ShippedAt, DateTimeOffset? ReceivedAt, DateTimeOffset? CancelledAt, string? Note)` (list row and single answer).
  - `ReceiveHomeTransferRequest(IReadOnlyList<HomeTransferLineDto> Lines)`.
- User-facing (`SyncAdminController`, `api/companies/{companyId}/sync`):
  - `GET sync/homes` (paged) -> `HomeResponse(Guid Id, string Name, DateTimeOffset? LastSeenAt, bool Offline, long? ClockSkewMs, int UnsentEvents, DateTimeOffset? OldestUnsentAt, SefOutboxBands? Fiscal, Guid? CurrentEpochId, long AppliedThrough, DateTimeOffset? RevokedAt, int OfflineAfterHours, int HeldMasterRows)`.
  - `POST sync/homes` `CreateHomeRequest(string Name)` -> `HomeResponse`; `POST sync/homes/{id}/pairing-code` -> `PairingCodeResponse(string Code, DateTimeOffset ExpiresAt)`; `POST sync/homes/{id}/revoke` -> 204; `PUT sync/homes/{id}/settings` `HomeSettingsRequest(int OfflineAfterHours)` -> `HomeResponse`.
  - `PUT sync/warehouse-homes/{warehouseId}` `WarehouseHomeRequest(Guid? HomeId)` -> 204.
  - `GET sync/discrepancies` (paged, `state=open|acknowledged`, `homeId`, `kind`) -> `DiscrepancyResponse(Guid Id, Guid HomeId, string Kind, Guid? WarehouseId, Guid? ItemId, string? LotNumber, decimal? HomeQuantity, decimal? MirrorQuantity, long? AsOfSeq, DateTimeOffset DetectedAt, DateTimeOffset? AcknowledgedAt, string? AcknowledgedBy, string? Note, Guid? TransferId)`; `POST sync/discrepancies/{id}/acknowledge` `AcknowledgeRequest(string? Note)` -> `DiscrepancyResponse`.
  - `GET sync/network-stock` (paged, `warehouseId`, `search`, `negativeOnly`) -> `NetworkStockRow(Guid WarehouseId, Guid ItemId, string ItemCode, string ItemName, decimal Quantity, decimal InTransit, Guid? HomeId, DateTimeOffset? AsOf)`; `GET sync/network-stock/export` (same filters, `[ProducesXlsx]`, errors 400 JSON).
  - `GET sync/transfers` (paged, `state`, `homeId`) -> `HomeTransferResponse`; `POST sync/transfers` `CreateHomeTransferRequest` -> `HomeTransferResponse`; `POST sync/transfers/{id}/approve` (cloud user, cloud-homed source only) -> `HomeTransferResponse`; `POST sync/transfers/{id}/cancel` -> `HomeTransferResponse`.
- Desktop (`DesktopSyncController`, `api/desktop/sync`, hidden when `Desktop:Enabled` is false):
  - `GET api/desktop/sync/status` -> `DesktopSyncStatusResponse(bool Paired, Guid? HomeId, string? CloudUrl, Guid? EpochId, long LastAckedSeq, int Unsent, DateTimeOffset? OldestUnsentAt, DateTimeOffset? LastAckAt, string? LastError, int HeldMasterRows, int MovesInUnhomedWarehouses)`.
  - `POST api/desktop/sync/after-restore` -> 204: `[AllowAnonymous]`, protected by `LaunchSecretMiddleware` like `DesktopAuditController` (Electron calls it with the launch cookie).
  - `POST api/desktop/sync/checkpoint` -> 204 and `POST api/desktop/sync/rebase` -> 204: require an authenticated company admin.
- `SefOutboxBands(int Pending, int Past24h, int Past36h, int Overdue, int Rejected)` (maps 1:1 to Plan 4's `OutboxStatusResponse`).

- [ ] **Step 1:** Write `SyncContractTests`: each stub returns its fixture (`Stub_<Route>_ReturnsFixture`, one per route above, the export answering an xlsx content type), `OpenApi_HasNoDefaultedStructs` covered by the existing `ContractOpenApiSchemaTests`, `DesktopSync_HiddenWhenDesktopDisabled` (all four desktop routes 404 with `Desktop:Enabled=false`). Run: FAIL.
- [ ] **Step 2:** Implement records and stubs returning the fixtures; write fixtures; add `DesktopSyncController` to the hidden list.
- [ ] **Step 3:** Regenerate the client (hazard 6): API on port **5399** with `Desktop__Enabled=true`, `ASPNETCORE_ENVIRONMENT=Development`, scratch DB; nswag input `http://127.0.0.1:5399/openapi/v1.json`; restore baseUrl `http://127.0.0.1:5248/`; stop the API by PID; drop the scratch DB. `pnpm --filter web typecheck`: pass.
- [ ] **Step 4:** Filter `SyncContract|ContractOpenApiSchemaTests`: pass.
- [ ] **Step 5:** Commit `contract(sync): homes, events, master, discrepancies, network stock`.

### Task 2: Schema `AddStockSync`

Owner: db-specialist (opus).

**Files:**
- Create: `backend/Pako.Domain/Sync/` `SyncHome.cs`, `SyncHomeCredential.cs`, `SyncPairingCode.cs`, `WarehouseHome.cs`, `SyncHomeEpoch.cs`, `SyncReceivedEvent.cs`, `MirrorStockMove.cs`, `MirrorStockBalance.cs`, `MirrorFiscalCoupon.cs`, `SyncDiscrepancy.cs`, `HomeTransfer.cs` (+ `HomeTransferLine`), `SyncMasterChange.cs`, `SyncLink.cs`, `SyncOutboxRow.cs`, `SyncIdMap.cs`, `SyncEnums.cs` (the three enums); `backend/Pako.Infrastructure/Configurations/SyncConfigurations.cs`; migration `<yyyyMMddHHmmss>_AddStockSync.*`.
- Modify: `backend/Pako.Infrastructure/PakoDbContext.cs` (DbSets only), model snapshot (generated).
- Test: `backend/Pako.Tests/SyncSchemaTests.cs`.

**Before writing the migration** read Tasks 3-14 and include every column they write; there is only one migration. Minimum columns:

- `sync_link` single row (check `Id = 1`): `Id, HomeId, CloudCompanyId, LocalCompanyId, CloudUrl, CurrentEpochId, EpochAnnounced, NextSeq, NewEpochReason, MasterCursor, HeldMasterItems jsonb (list of MasterItemDto held for a missing account code), LastAckAt, LastError, FailureCount, NextAttemptAt, LastHeartbeatAt, LastCheckpointOn, PairedAt`.
- `sync_outbox`: `Id` (local identity), `EventId` unique, `CompanyId, Kind, Payload jsonb, CreatedAt, EpochId, Seq, SentAt, AckedAt, SupersededAt, Attempts, LastError`; partial index `(Id) WHERE "Seq" IS NULL AND "SupersededAt" IS NULL`, index `(EpochId, Seq)`.
- `sync_homes`: `Id, CompanyId, Name, CreatedAt, LastSeenAt, LastClockUtc, ClockSkewMs, UnsentEvents, OldestUnsentAt, FiscalPending, FiscalPast24h, FiscalPast36h, FiscalOverdue, FiscalRejected, AppVersion, HeldMasterRows, OfflineAfterHours (default 6), RevokedAt, CurrentEpochId`, plus the last notified state of each of the four flags (Task 11).
- `sync_home_credentials` (token hash, created, revoked), `sync_pairing_codes` (code hash, expiry, used at, revoked).
- `sync_home_epochs`: `HomeId, EpochId, PreviousEpochId, Reason, OpenedAt, ClosedAt, AppliedThroughSeq, CloseReason`.
- `sync_received_events` PK `(HomeId, EpochId, Seq)`, unique `EventId`, plus `Kind, PayloadHash, ReceivedAt, AppliedAt`.
- `mirror_stock_moves` PK `(MoveId, WarehouseId, LotKey)` (`MoveId` = the home's `StockMove.Id`; `LotKey` text not null, `''` for none, per `SyncLotKey`), columns `CompanyId, HomeId, EpochId, Seq, ItemId, Date, QuantityDelta numeric(18,4), Kind, SourceType, SourceId, Reference`.
- `mirror_stock_balances` PK `(HomeId, WarehouseId, ItemId, LotKey)` with `LotKey` `''` for none, `Quantity numeric(18,4)`, `AsOfSeq`, `UpdatedAt`.
- `mirror_fiscal_coupons` unique `(CompanyId, RegisterId, CouponId)`, signed fields write-once by trigger `trg_mirror_fiscal_coupons_write_once` (status columns may change).
- `sync_discrepancies`: `Id, CompanyId, HomeId, Kind, WarehouseId, ItemId, LotNumber, HomeQuantity, MirrorQuantity, AsOfSeq, TransferId, Detail, DetectedAt, AcknowledgedAt, AcknowledgedByUserId, Note`.
- `home_transfers`: `Id, CompanyId, SourceWarehouseId, DestinationWarehouseId, SourceHomeId, DestinationHomeId, State, Note, RequestedAt, RequestedByUserId, ApprovedAt, ApprovedBy, ShippedAt, ReceivedAt, CancelledAt, CancelledByUserId`; `home_transfer_lines` (`TransferId, ItemId, LotNumber, Quantity, ShippedQuantity, ReceivedQuantity`).
- `sync_master_changes` identity `Id`, `Xid xid8 DEFAULT pg_current_xact_id()`, index `(CompanyId, Id)`.
- `warehouse_homes` PK `WarehouseId`, FK to `warehouses` restrict; `HomeId` has **no** FK to `sync_homes` (the desktop holds no `sync_homes` rows; the cloud validates the home in `SyncAdminController`).
- `sync_id_map` (`EntityType, LocalId, CloudId`, unique per direction).

Enums as strings: `SyncEventKind { StockPosted, CouponIssued, CouponStatus, Checkpoint, Rebase, TransferEvent }`, `DiscrepancyKind { CheckpointMismatch, RestoreRebase, TransferQuantity, CouponMissingOnHome, UnmappedItem, CouponMismatch, WarehouseNotHomedHere, SequenceConflict }` (`CouponMissingOnHome` is reserved: no Plan 5 task produces it), `HomeTransferState { Requested, Approved, Shipped, Received, Cancelled }`.

- [ ] **Step 1:** Failing tests: `Model_NoPendingChanges` (uses `db.Database.HasPendingModelChanges()`), `ReceivedEvents_DuplicateSeq_UniqueViolation`, `MirrorCoupon_SignedColumnUpdate_Refused`, `MirrorCoupon_StatusUpdate_Allowed`, `MasterChange_XidDefaulted`, `SyncLink_SecondRow_Refused`, `MirrorMoves_SameMoveTwoWarehousesAndLots_AllStored` (three rows with one `MoveId`: two warehouses, then a second `LotKey`, all insert), `WarehouseHomes_HomeIdWithoutSyncHome_Allowed`.
- [ ] **Step 2:** Do **not** rebase on `main`. Generate on top of the current head `20261208161603_AddSefRemoteSupport` (timestamp later than it); announce "one migration today: AddStockSync"; `dotnet ef migrations add AddStockSync --project backend/Pako.Infrastructure --startup-project backend/Pako.Api`; add trigger SQL by hand in `Up`/`Down`.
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
- Registration: chain `.AddScheme<AuthenticationSchemeOptions, HomeTokenAuthenticationHandler>("HomeToken", _ => { })` onto the existing `AddAuthentication(JwtBearerDefaults.AuthenticationScheme)` (`Program.cs:271`); the default stays JWT; `AddAuthorization(o => o.AddPolicy("SyncHome", p => p.AddAuthenticationSchemes("HomeToken").RequireClaim("home_id")))`.
- Claims: `home_id`, `company_id`. `SyncController` carries `[Authorize(AuthenticationSchemes = "HomeToken", Policy = "SyncHome")]`, except `pair` (`[AllowAnonymous]`, `[EnableRateLimiting(AuthRateLimit.Policy)]`). User JWTs never satisfy it and home tokens never satisfy user policies.
- Admin endpoints require `RequireCompanyAccess(module: AccessModule.Inventory, approve: true)`.
- Keys: `SyncPairingCodeInvalid` (EN "This pairing code is wrong or has expired. Create a new one in the cloud." / SQ "Ky kod çiftimi është i gabuar ose ka skaduar. Krijoni një të ri në cloud."), `SyncHomeRevoked` (EN "This PC is no longer paired with the cloud. Pair it again." / SQ "Ky kompjuter nuk është më i çiftuar me cloud-in. Çiftojeni përsëri."). `SyncHomeRevoked` is the key for the spec's "HomeRevoked".

- [ ] **Step 1:** Failing tests: `Pair_ValidCode_ReturnsTokenOnce_SecondUse_400`, `Pair_ExpiredCode_400_SyncPairingCodeInvalid`, `Pair_RevokesPreviousCredential`, `Pair_RateLimited` (the `AuthRateLimit.Policy` answers 429 past its limit), `HomeToken_Valid_ReachesSyncRoutes`, `HomeToken_Revoked_401_SyncHomeRevoked`, `HomeToken_UserApi_401`, `UserJwt_SyncRoutes_401`, `HomeToken_OtherHomesEpoch_403`, `Pairing_TokenNeverLogged` (captures every log category at `Trace`, including EF command logging and the exception handler, through create, code issue, a failed pair and a good pair; asserts neither the token nor the pairing code appears), `Token_StoredOnlyAsHash`.
- [ ] **Step 2:** Run filter `SyncHome`; FAIL. **Step 3:** Implement. **Step 4:** pass, plus `Auth|Desktop`.
- [ ] **Step 5:** Commit `feat(sync): homes, pairing and home token`.

### Task 4: Warehouse homes and the foreign-home guard

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Infrastructure/Sync/HomeGuard.cs`, `backend/Pako.Infrastructure/Sync/ISyncSide.cs` (`Cloud`, `Home(Guid homeId)`, `Off`).
- Modify: `PakoDbContext.cs` (new optional constructor parameter `ISyncSide? syncSide = null`, null = `Off`; call `HomeGuard.Check` in both `SaveChanges` overrides after `AuditCapture.Capture` and **before** the `pending.Count == 0` early return, synchronous queries in `SaveChanges`, async in `SaveChangesAsync`), `SyncAdminController.cs` (`PUT warehouse-homes`), `Program.cs` (registers `ISyncSide`: `Cloud` when `Desktop:Enabled` is false and `Sync:CloudEnabled` is true, else `Off`; Task 6 adds `Home`), resx.
- Test: `backend/Pako.Tests/SyncHomeGuardTests.cs`.

**Interfaces:**
- Guard: for every added `StockMove`, resolve both locations' `WarehouseId` (internal and transit only) and refuse when `warehouse_homes` names a home other than this side's (cloud: any home; desktop: any home but its own; a warehouse with no row is not guarded). Throws `HomeGuardException` -> 409 `WarehouseHomedElsewhere` (EN "This warehouse is managed on another PC. Request a transfer instead." / SQ "Kjo magazinë menaxhohet në një kompjuter tjetër. Kërkoni një transferim në vend të kësaj."), mapped by the existing exception middleware pattern. `Off` = no check (every existing test unaffected).
- `PUT sync/warehouse-homes/{id}`: 409 `SyncNotEnabledHere` (EN "Stock sync is not enabled on this server." / SQ "Sinkronizimi i stokut nuk është aktivizuar në këtë server.") unless `ISyncSide` is `Cloud`; validates `HomeId` against `sync_homes` of the company; assigning a home to a warehouse that already has moves in the cloud database is refused (`WarehouseHasCloudStock`).

- [ ] **Step 1:** Failing tests: `Guard_CloudPostingIntoHomedWarehouse_Refused_NothingSaved` (Theory: invoice, bill, stock document `Opening`, `Transfer`, `Count`, `WriteOff`, `Receipt`, `Delivery`, `SiteIssue`, POS sale), `Guard_CloudHomedWarehouse_PostsAsToday`, `Guard_DesktopPostingIntoOtherHome_Refused`, `Guard_Off_NoChange`, `AssignHome_WarehouseWithCloudMoves_409`, `AssignHome_SideNotCloud_409`, `AssignHome_UnknownHome_400`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** filter `SyncHomeGuard|Stock|Inventory|Pos`: pass (stock module tests unchanged).
- [ ] **Step 5:** Commit `feat(sync): warehouse homes and foreign-home guard`.

### Task 5: Event capture on the home

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Infrastructure/Sync/SyncCapture.cs`, `backend/Pako.Infrastructure/Sync/ISyncCaptureSignal.cs`, `backend/Pako.Domain/Sync/SyncPayloads.cs` (`StockPostedPayload`, `MoveLine`, `CouponIssuedPayload`, `CouponStatusPayload`), `backend/Pako.Domain/Sync/SyncLotKey.cs`.
- Modify: `PakoDbContext.cs` (call `SyncCapture.Capture(this, side)` after `HomeGuard`, after `AuditCapture.Capture` and **before** the `pending.Count == 0` early return, in both overrides; when no audit transaction is open the single `SaveChanges` is atomic; optional constructor parameter `ISyncCaptureSignal? captureSignal = null`, notified after a successful save that wrote outbox rows).
- Test: `backend/Pako.Tests/SyncCaptureTests.cs`, `backend/Pako.Tests/SyncLotKeyTests.cs`.

**Interfaces:**
- `SyncLotKey` (shared by Tasks 5, 7, 9, 12): `Of(string? lotNumber) -> string` (`''` for none); `Split(decimal total, IEnumerable<(string LotNumber, decimal Quantity)> lots) -> IReadOnlyList<(string LotKey, decimal Quantity)>`: one entry per lot number, the remainder `total − Σ lots` under `''`, zero entries omitted.
- Only when `ISyncSide` is `Home`. Lines are built only for warehouses homed at this home (`warehouse_homes.HomeId` = own home, keyed by local warehouse id); lines in any other warehouse are omitted. `Revaluation` moves and zero-quantity lines are omitted. Groups added `StockMove`s by `(SourceType, SourceId)` within one `SaveChanges` call; one `sync_outbox` row `StockPosted` per group that still has lines: `{ v:1, sourceType, sourceId, reference, date, lines:[{ moveId, itemId, warehouseId, lotNumber, quantityDelta, kind }] }` where `kind` is the `StockMoveKind` name, `lotNumber` is the `SyncLotKey` (`''` for none), a move between two stock locations yields two lines (−q at source warehouse, +q at destination) and a move to or from a virtual location yields one; lots from the added `StockMoveLot` rows split by `SyncLotKey.Split`; lines with the same `(moveId, warehouseId, lotNumber)` are summed and omitted if they net to zero; cost fields never included. Added `FiscalDocument` -> `CouponIssued` (register id, branch, POS, coupon id, daily number, type, reference coupon id, verification no, issued at, `PosCouponDetails`, signature, QR, ATK status); modified `FiscalDocument.AtkStatus`/`AtkTransactionNo`/`AtkError`/`SentAt` -> `CouponStatus`.
- `ISyncCaptureSignal { void Notify(); }` lives in `Pako.Infrastructure` (it cannot reference `Pako.Api`); Task 8 implements it.
- Local ids are written as they are; translation to cloud ids happens at upload (Task 8).

- [ ] **Step 1:** Failing tests: `Capture_EveryMoveSourceProducesEvent` (Theory over bill, invoice, every stock-moving `StockDocumentType`, POS sale, return, cancel, van sale via its invoice/stock-document path; asserts **at least one** event whose lines sum to the document's moves, not exactly one), `Capture_TransferWithinHome_TwoLinesNetZero`, `Capture_LineInUnhomedWarehouse_Omitted_NoRowWhenNoneLeft`, `Capture_RevaluationAndZeroQuantity_NoLine`, `Capture_LotMove_OneLinePerLot_RemainderKeyedEmpty`, `Capture_NoAuditedEntityInSave_RowStillWritten` (a POS sale saved with no `[Audited]` entity pending still writes its outbox row), `Capture_RolledBackPosting_NoOutboxRow`, `Capture_BackdatedReplay_NoNewEvent_ForRewrittenMoves`, `Capture_CouponIssuedAndStatusChange`, `Capture_SideOff_NoRows`, `Capture_PayloadHasNoCostFields`, `Capture_Signal_NotifiedAfterSave`; `LotKey_RemainderKeyedEmpty_ZerosOmitted`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. If any source bypasses the change tracker, stop and report it (do not change the stock module).
- [ ] **Step 4:** filter `SyncCapture|SyncLotKey|Stock|Pos|Invoice|Bill`: pass.
- [ ] **Step 5:** Commit `feat(sync): capture stock moves and coupons into the outbox`.

### Task 6: Pairing on the desktop (Electron and link)

Owner: backend-dev (sonnet).

**Files:**
- Create: `apps/desktop/src/syncSecrets.ts` (+test), `apps/desktop/src/syncPair.ts` (+test); `backend/Pako.Api/Services/Sync/SyncLinkService.cs`; `backend/Pako.Api/Sync/SyncOptions.cs`.
- Modify: `apps/desktop/src/api.ts` (+test), `paths.ts` (`syncSecretsFile` beside `sefSecretsFile`), `ipcChannels.ts`, `ipcGuard.ts` (+test), `preload.ts`, `main.ts`; `DesktopSyncController.cs`; `Program.cs` (registers `ISyncSide.Home(homeId)` when `SyncOptions` is paired, extending Task 4's registration); `InventoryController` untouched (Warn is set from `SyncLinkService` via the same service method the controller uses, `StockService.SettingsAsync` then save).
- Test: `backend/Pako.Tests/SyncLinkTests.cs`.

**Interfaces:**
- `syncSecrets.ts` copies Plan 4's `sefSecrets.ts` pattern (injected `fs` deps, `safeStorage` seal, write `<file>.tmp` with flush then `rename`): `loadSyncSecrets(paths, deps) -> { ok: true; homeId; cloudUrl; cloudCompanyId; localCompanyId; token } | { ok: false; reason: 'absent' | 'encryption-unavailable' | 'unreadable' }`, file `sync-secrets.json` `{ version: 1, homeId, cloudUrl, cloudCompanyId, localCompanyId, sealedToken }` in `paths.dataDir` (outside backups); unreadable is renamed `sync-secrets.unreadable-<stamp>.json`, never overwritten.
- IPC (in the `IPC` const, existing `pako:<kebab>` convention, exposed on `window.pakoDesktop`): `pako:sync-pair(cloudUrl, code, localCompanyId)` (admin only, main window only through the existing guard): main calls `POST <cloudUrl>/api/sync/pair`, seals the token, writes the file with `cloudCompanyId` from `PairHomeResponse`, restarts the API. `pako:sync-unpair` deletes the file (the page confirms with `useConfirm` first) and restarts the API. `pako:sync-status` returns paired/unpaired from the file. Restart = `api.setEnv(apiEnv(config.tillNetwork ? config.tillPort : undefined))` then `startApi` inside `backupQueue.exclusive`, like `main.ts:990-995`, keeping the current till setting.
- `buildApiEnv` adds `Sync__CloudUrl`, `Sync__HomeId`, `Sync__HomeToken`, `Sync__LocalCompanyId`, `Sync__CloudCompanyId` when paired; the Sef.Local child never gets them. `SyncOptions.From(config, desktop)`: https only outside Development; token well-formed.
- `SyncLinkService.EnsureAsync()` at startup: creates `sync_link` (epoch null, `CloudCompanyId` from `Sync__CloudCompanyId`) for a new pairing; any new pairing (a different `HomeId`, or the same `HomeId` with a new token and so a new `PairedAt`) sets `NewEpochReason = "re-paired"`, so the next upload opens a new epoch; sets `NegativeStock = Warn` for the local company. Matching local items and warehouses to cloud ones belongs to Task 10.

- [ ] **Step 1:** Failing tests: desktop `syncSecrets: sealed, no plain token`, `syncSecrets: unreadable set aside`, `syncPair: posts code, seals token, writes file with cloudCompanyId, restarts api`, `syncPair: cloud 400 surfaces message, writes nothing`, `syncUnpair: deletes file, restarts api with current till setting`, `apiEnv: paired adds Sync vars`, `ipcGuard: sync channels need the main window`; backend `Link_FirstStart_CreatesLink_SetsNegativeWarn`, `Link_HomeChanged_MarksNewEpochNeeded`, `Link_RePairSameHome_MarksNewEpochNeeded`, `SyncSide_PairedOptions_RegistersHome`, `SyncOptions_HttpOutsideDevelopment_Refused`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** desktop test and typecheck, filter `SyncLink`: pass.
- [ ] **Step 5:** Commit `feat(desktop): pair a home with the cloud`.

### Task 7: Home epochs and the restore witness

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/EpochWitness.cs`, `HomeEpochs.cs`.
- Modify: `Program.cs` (startup check before the uploader starts); `DesktopSyncController.cs` (`after-restore` real); `apps/desktop/src/main.ts` restore flow calls `POST api/desktop/sync/after-restore` with the launch cookie (pattern `fetchAuditVerify`, `main.ts:302-305`) only after a **kept** restore (the `settleVerify` keep path), not after a put-back.
- Test: `backend/Pako.Tests/SyncEpochTests.cs`.

**Interfaces:**
- `EpochWitness(string dataDirectory)` (`Desktop:DataDirectory`): `Read() -> (Guid EpochId, long HighSeq)?`, `Write(epochId, highSeq)` (temp file, flush, atomic replace). Always written **after** the sequencing transaction commits (a crash in between leaves witness ≤ database, which the startup check accepts).
- `HomeEpochs.CheckAtStartupAsync()`: new epoch when link has no epoch; witness epoch differs; DB high seq < witness high seq; witness missing while the DB has assigned sequences; `NewEpochReason` is set; or the after-restore call was made (it sets `NewEpochReason = "restore"`).
- `HomeEpochs.OpenAsync(reason)`: one `REPEATABLE READ` transaction under the home advisory lock. New `EpochId`, `NextSeq = 1`. Every stock-kind outbox row (`StockPosted`, `Checkpoint`, `Rebase`, `TransferEvent`) that is not acked and is visible in the snapshot, **including unsequenced rows (`EpochId`/`Seq` null)**, gets `SupersededAt`; unacked coupon rows get `EpochId = null, Seq = null` (re-sequenced later). Reads balances in the **same snapshot** from `stock_balances`/`lot_balances` of warehouses homed here, keyed by `SyncLotKey.Split`, and inserts the `Rebase` row `{ v:1, previousEpochId, reason, balances:[{ warehouseId, itemId, lotNumber, quantity }] }` as seq 1. Clears `NewEpochReason`, sets `EpochAnnounced = false`. Commits, then writes the witness. The uploader announces the epoch (`POST api/sync/epochs`) before its first batch. Rows committed after the snapshot stay unsequenced and get sequences after the `Rebase`.

- [ ] **Step 1:** Failing tests: `Startup_NoEpoch_OpensFirstEpochWithRebase`, `Startup_WitnessAhead_OpensNewEpoch`, `Startup_WitnessOtherEpoch_OpensNewEpoch`, `Startup_WitnessMissingButSequencesAssigned_OpensNewEpoch`, `Startup_WitnessMatches_NoNewEpoch`, `NewEpoch_SupersedesStock_ResequencesCoupons`, `NewEpoch_UnsequencedStockRowInSnapshot_Superseded_CountedOnceInRebase`, `NewEpoch_RowCommittedAfterSnapshot_SequencedAfterRebase`, `Rebase_EqualsStockBalancesOfHomedWarehouses`, `Rebase_LotItem_RemainderKeyedEmpty`, `Witness_WrittenAfterCommit`, `AfterRestore_MainPort_OpensEpochOnNextCheck` (the FAIL-first test). `AfterRestore_Endpoint_RefusedOnTillPort` is kept as a pin: it already passes through `TillNetworkMiddleware`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(sync): home epochs and restore witness`.

### Task 8: Uploader

Owner: pako-backend (opus). Runs **after Task 9** (see Execution order).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/SyncUploader.cs`, `SyncUploadJob.cs` (`BackgroundService`), `SyncCloudClient.cs` (typed `HttpClient`, `Authorization: HomeToken <token>`), `IdTranslator.cs`, `SyncCaptureSignal.cs` (implements Task 5's `ISyncCaptureSignal` with a channel).
- Modify: `Program.cs` (job registered only when the link and token exist and `BackgroundJobs:Enabled`, like `SefCouponSyncJob`), `DesktopSyncController.cs` (status real), resx.
- Test: `backend/Pako.Tests/SyncUploaderTests.cs` (cloud is a `WebApplicationFactory<Program>` on its own schema running Task 9's real ingest, the home a second schema).

**Interfaces:**
- `SyncUploader.RunOnceAsync(ct) -> UploadResult(int Sent, long AppliedThrough, string? Error)`: under `pg_try_advisory_lock` for the home (skip if held); if `NewEpochReason` is set, `HomeEpochs.OpenAsync(reason)` first; assign sequences to up to 200 committed unsequenced rows ordered by `Id` in one transaction (when a `Checkpoint` row is among them, the Task 12 rule applies instead), commit, then update the witness; announce the epoch if not yet announced; send the oldest unacked batch; on `Applied` mark acked; on `Gap` set the send cursor to `ExpectedSeq` (if that row no longer exists, `HomeEpochs.OpenAsync("gap-unrecoverable")`); on `SequenceConflict` or `EpochClosed` open a new epoch; on `Refused` keep the queue, record `LastError = SyncRefused:<Reason>`, retry on the backoff; on 401 stop and record `SyncHomeRevoked`; network errors back off 5 s, 30 s, 2 min, 10 min, then every 10 min.
- `SyncUploadJob`: wakes on `SyncCaptureSignal` or every 60 s; once a day deletes acked outbox rows older than 90 days.
- `IdTranslator`: local item and warehouse ids to cloud ids via `sync_id_map`; an unmapped item keeps the event unsent with `LastError = UnmappedItem:<code>` and blocks later events (order matters), surfaced in status and in the heartbeat's `UnmappedItemCodes` (Task 11).

- [ ] **Step 1:** Failing tests: `Upload_OldestFirst_SequencesGapless_UnderConcurrentSales` (20 parallel POS sales), `Upload_KillAfterSequenceCommit_ResendsSameSeq` (fault-injecting handler throws after the commit), `Upload_AckLost_RetrySameBatch_AppliedOnce`, `Upload_Gap_RewindsToExpected`, `Upload_GapBeyondRetention_OpensNewEpoch` (rows removed by the 90-day pruning path), `Upload_AckedRowsOlderThan90Days_Pruned`, `Upload_Refused_HoldsQueue_StatusShowsReason`, `Upload_Revoked_StopsAndReports`, `Upload_CloudDown_BacksOff_5_30_120_600`, `Upload_UnmappedItem_HoldsQueue_StatusShowsCode`, `Upload_TwoWorkers_OneSends`, `Upload_NewEpochReason_OpensEpochBeforeSending`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass end to end against Task 9's real ingest, plus filter `SyncIngest` still green.
- [ ] **Step 5:** Commit `feat(sync): uploader`.

### Task 9: Cloud ingest and mirror

Owner: pako-backend (opus). Runs **before Task 8** (see Execution order); its tests post hand-built batches with a home token and need nothing from Task 8.

**Files:**
- Create: `backend/Pako.Api/Services/Sync/SyncIngest.cs`, `MirrorApplier.cs`.
- Modify: `SyncController.cs` (`events`, `epochs`).
- Test: `backend/Pako.Tests/SyncIngestTests.cs`.

**Interfaces:**
- `SyncIngest.ApplyAsync(homeId, SyncEventsRequest) -> SyncEventsResponse`: one transaction, `pg_advisory_xact_lock` on the home; epoch must be open for the home (unknown epoch without an `epochs` announcement: `EpochClosed`); per event in order: `seq <= applied` and same `EventId` -> skip; different `EventId` -> rollback, `SequenceConflict`; `seq > applied + 1` -> rollback of nothing pending, `Gap` with `ExpectedSeq`; else apply and record `sync_received_events` (with `Kind`, `PayloadHash`).
- "Flag" means: write a `sync_discrepancies` row of that kind (`SequenceConflict`, `WarehouseNotHomedHere`, `CouponMismatch`) in its own transaction committed after the batch transaction is rolled back, so the row survives the rollback.
- `MirrorApplier`: `StockPosted` -> per line, insert into `mirror_stock_moves` keyed `(MoveId, WarehouseId, LotKey)` (`LotKey` = the line's `lotNumber`, `SyncLotKey` rule) if absent, and add the line's delta to `mirror_stock_balances` **only when that row was inserted**; every line's warehouse must be homed at this home, else the batch is rolled back, answered `Refused` with `Reason = WarehouseNotHomedHere`, and flagged. `Rebase` -> close the previous epoch (`AppliedThroughSeq`, reason), compute differences against current balances, set balances to the snapshot, write one `RestoreRebase` discrepancy per differing row (none for the very first epoch). `CouponIssued` -> upsert by `(CompanyId, RegisterId, CouponId)` (signed fields identical, or the batch is still applied and a `CouponMismatch` discrepancy is flagged); `CouponStatus` -> forward-only status (`Accepted` is final). `Checkpoint` handled in Task 12; `TransferEvent` in Task 13. Mirror moves keep their `EpochId`: rows from a rolled-back future stay as history, and any view of mirror moves filters to the home's current epoch or shows the epoch.
- `POST api/sync/epochs`: opens the epoch; idempotent for the same id.

- [ ] **Step 1:** Failing tests: `Ingest_InOrder_AppliesMovesAndBalances`, `Ingest_SameBatchTwice_AppliedOnce`, `Ingest_Gap_AnswersExpectedSeq_NothingApplied`, `Ingest_SameSeqDifferentEventId_SequenceConflict` (also asserts the `SequenceConflict` discrepancy row exists after the rollback), `Ingest_UnannouncedEpoch_EpochClosed`, `Ingest_LineInForeignWarehouse_Refused` (outcome `Refused`, `Reason = WarehouseNotHomedHere`, nothing applied, discrepancy row written), `Ingest_TransferMoveTwoLines_BothApplied` (both warehouses' balances change, net zero), `Ingest_MoveWithTwoLots_BothApplied`, `Ingest_LineAlreadyInMirror_BalanceUnchanged`, `Ingest_Rebase_SetsBalances_RecordsDifferences`, `Ingest_FirstEpochRebase_NoDiscrepancies`, `Ingest_CouponTwice_OneRow_StatusForwardOnly`, `Ingest_CouponSignedFieldsDiffer_Flagged` (a `CouponMismatch` row), `Ingest_ConcurrentBatchesSameHome_Serialised`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(sync): cloud ingest and quantity mirror`.

### Task 10: Master data feed, pull and local edit refusal

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Infrastructure/Sync/MasterChangeCapture.cs` (cloud side: added or modified `Item`, `PriceList` and its lines, `TaxDefinition`, `Warehouse`, `WarehouseHome` -> `sync_master_changes`), `backend/Pako.Api/Services/Sync/MasterFeed.cs`, `MasterPuller.cs`, `MasterApplier.cs`, `backend/Pako.Api/Sync/CloudOwnedMasterDataFilter.cs`.
- Modify: `PakoDbContext.cs` (call on cloud side, same placement rule as Task 4), `SyncController.cs` (`master`), `SyncUploadJob.cs` (pull every 5 min), `PosController` shift-open path triggers a pull through the job signal (no logic change), `Program.cs` (filter registered when the side is `Home`), resx.
- Test: `backend/Pako.Tests/SyncMasterTests.cs`.

**Interfaces:**
- `MasterFeed.ReadAsync(companyId, homeId, cursor) -> MasterDataResponse`: rows with `Id > cursor` and `Xid < pg_snapshot_xmin(pg_current_snapshot())`, latest version per entity, up to 500, shaped as Task 1's `Master*Dto` records, plus the home's inbox (`HomeTransferDto`, Task 13).
- `MasterApplier` (desktop): on the first pull matches pre-existing local items and warehouses to cloud ones by code into `sync_id_map`; upserts by cloud id or `sync_id_map`; accounts and tax definitions resolved by code. An item whose account code is missing locally is not applied: it is kept in `sync_link.HeldMasterItems`, retried after every later pull, counted as `HeldMasterRows` and its code sent in the heartbeat's `UnmappedItemCodes` (Task 11 turns it into an `UnmappedItem` discrepancy). Warehouses: created or updated locally; `warehouse_homes` is written keyed by the **local** warehouse id (after `sync_id_map` translation) with the cloud's `HomeId`; warehouses of other homes are thereby refused for posting by Task 4's guard. When the set of warehouses homed at this home changes, sets `NewEpochReason = "homes-changed"` so the next upload opens a new epoch whose `Rebase` gives the mirror a baseline.
- `CloudOwnedMasterDataFilter`: on a paired home, write actions of `ItemsController`, `ItemVariantsController`, `PriceListsController`, `TaxesController` and warehouse create/update answer 409 `MasterDataOwnedByCloud` (EN "Items, prices and taxes are managed in the cloud for this PC. Change them there." / SQ "Artikujt, çmimet dhe tatimet për këtë kompjuter menaxhohen në cloud. Ndryshojini atje."). `PriceChange` documents (stock module) are left alone (known gap, in the runbook). Unpaired desktops and the cloud: unchanged.

- [ ] **Step 1:** Failing tests: `Feed_InFlightTransaction_NotServedUntilCommitted_NoSkip`, `Feed_LatestVersionOnly`, `Pull_NewItem_SameCloudId_AccountsByCode`, `Pull_ExistingLocalItem_MatchedByCode_Mapped`, `Pull_MissingAccountCode_Held`, `Pull_HeldItem_AppliedOnLaterPullOnceAccountExists`, `Pull_Twice_Idempotent`, `Pull_InboxCarriesTransferRequests`, `Pull_WarehouseHomes_WrittenByLocalId`, `Pull_WarehousesHomedHereChange_MarksNewEpochNeeded`, `Paired_ItemCreate_409_MasterDataOwnedByCloud`, `Unpaired_ItemCreate_Allowed`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass, plus filter `Item|PriceList|Tax`.
- [ ] **Step 5:** Commit `feat(sync): master data from the cloud`.

### Task 11: Heartbeat, staleness and alerts

Owner: pako-backend (sonnet).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/HomeStatus.cs`, `backend/Pako.Api/Services/Sync/SyncHomeStatusJob.cs` (own `BackgroundService`, 10-minute `PeriodicTimer`).
- Modify: `SyncController.cs` (`heartbeat`), `SyncAdminController.cs` (`homes` real, `settings`), `SyncUploadJob.cs` (heartbeat each tick, reads Sef.Local's `GET /v1/outbox/status` through the existing `SefClientFactory` in Local mode), `DesktopSyncController.cs`, `Program.cs` (`SyncHomeStatusJob` registered only when `Desktop:Enabled` is false and `BackgroundJobs:Enabled`, like `SefCouponSyncJob`), resx. `Services/Notifications/BackgroundJobs.cs` is **not** touched (its `IScheduledJob` runs once per UTC day).
- Test: `backend/Pako.Tests/SyncStatusTests.cs`.

**Interfaces:**
- Heartbeat: stores clock, skew, unsent, fiscal bands, app version and `HeldMasterRows` on `sync_homes`; for each code in `UnmappedItemCodes` writes one `UnmappedItem` discrepancy (cloud item resolved by code) unless an open one exists for that home and item.
- `HomeStatus.Evaluate(home, now) -> HomeFlags(bool Offline, bool ClockSkew, bool UnsentOld, bool FiscalAttention)`: offline when `now - LastSeenAt > OfflineAfterHours` (default 6); skew when `|ClockUtc - receivedAt| > 5 min`; unsent old when `OldestUnsentAt` older than 1 h; fiscal attention when any of `Past24h`, `Past36h`, `Overdue`, `Rejected` > 0.
- `SyncHomeStatusJob` writes in-app notifications, keys `SyncHomeOffline`, `SyncHomeClockSkew`, `SyncHomeUnsentEvents`, `SyncHomeFiscalPending` (EN and SQ), one per flag transition (last notified state on `sync_homes`).
- Desktop status: `MovesInUnhomedWarehouses` = count of stock moves since `sync_link.PairedAt` whose internal or transit location's warehouse is not homed here (computed at read time).

- [ ] **Step 1:** Failing tests: `Heartbeat_UpdatesLastSeenAndStatus`, `Heartbeat_StoresHeldMasterRows`, `Heartbeat_UnmappedItemCodes_OneOpenDiscrepancyPerItem`, `Flags_OfflineAfterConfiguredHours`, `Flags_SkewOverFiveMinutes`, `Flags_FiscalBandsNonZero`, `Notification_OncePerTransition`, `StatusJob_RegisteredOnlyOnCloud`, `DesktopStatus_ShowsUnsentAndLastAck`, `DesktopStatus_CountsMovesInWarehousesNotHomedHere`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(sync): heartbeat, staleness and alerts`.

### Task 12: Nightly checkpoint and discrepancies

Owner: pako-backend (sonnet).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/CheckpointJob.cs` (home), `backend/Pako.Domain/Sync/CheckpointComparer.cs` (cloud, pure).
- Modify: `SyncUploader.cs` (checkpoint sequencing rule), `MirrorApplier.cs` (`Checkpoint`), `SyncAdminController.cs` (discrepancies list and acknowledge real), `DesktopSyncController.cs` (`checkpoint` and `rebase` real, admin only).
- Test: `backend/Pako.Tests/SyncCheckpointTests.cs`.

**Interfaces:**
- Home: at 02:00 local (and on demand from `POST api/desktop/sync/checkpoint`) inserts a pending `Checkpoint` outbox row with an empty payload. When the uploader sequences it: one `REPEATABLE READ` transaction under the home advisory lock; first sequence **every** visible unsequenced row (the 200 cap does not apply to this assignment; only the sends are chunked), then the `Checkpoint` last, filling its payload `{ v:1, rows:[{ warehouseId, itemId, lotNumber, quantity }] }` from `stock_balances`/`lot_balances` of warehouses homed here read in the same snapshot (`SyncLotKey.Split`). So it means "everything up to this seq".
- Cloud: `CheckpointComparer.Compare(homeRows, mirrorRows) -> IReadOnlyList<Difference>` (exact decimal compare, missing rows as zero); one `CheckpointMismatch` discrepancy per difference; nothing in the mirror changes. Acknowledge records user and note. A "resync" is a home-side `POST api/desktop/sync/rebase` (admin; `HomeEpochs.OpenAsync("manual")`), never a cloud write.

- [ ] **Step 1:** Failing tests: `Comparer_Equal_NoDifferences`, `Comparer_MissingRowCountsAsZero`, `Checkpoint_AfterLostEvent_FlagsItem_DoesNotCorrect`, `Checkpoint_PayloadMatchesBalancesAtItsSeq` (sales posted while assigning land after it), `Checkpoint_SequencedLast_AfterEveryVisibleRow_IgnoresBatchCap` (250 unsequenced rows: all get sequences below the checkpoint's in one assignment), `Checkpoint_LotItem_NoFalseMismatch`, `DesktopRebase_NonAdmin_403`, `DesktopRebase_OpensManualEpoch`, `Acknowledge_RecordsUserAndNote`, `Discrepancies_Paged_FilterByHomeKindState`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(sync): nightly checkpoint and discrepancies`.

### Task 13: Transfers between homes

Owner: pako-backend (opus).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/HomeTransfers.cs`, `IInterHomeStockPoster.cs`, `UnavailableInterHomeStockPoster.cs`.
- Modify: `SyncAdminController.cs` (`transfers` list, create, approve, cancel), `SyncController.cs` (`approve|ship|receive`), `MirrorApplier.cs` (`TransferEvent`), `MasterFeed.cs` (inbox), resx.
- Test: `backend/Pako.Tests/SyncTransferTests.cs`.

**Interfaces:**
- State machine on the cloud: `Requested -> Approved` (sending home through `POST api/sync/transfers/{id}/approve`, or, for a cloud-homed source, a cloud user through `POST sync/transfers/{id}/approve`) `-> Shipped -> Received`, or `Cancelled` from Requested/Approved. **`Shipped` and `Received` change only when a `TransferEvent` is ingested** (ordered with stock): payload `{ v:1, transferId, half: 'out'|'in', lines:[{ itemId, lotNumber, quantity }] }`, carried on the queue after the home's poster commits; an `out` half must come from the source home and an `in` half from the destination home, else the batch is `Refused`.
- Home-facing `POST api/sync/transfers/{id}/ship|receive` (`receive` takes `ReceiveHomeTransferRequest`) check that the caller is the source (ship) or destination (receive) home (else 403), then go through the registered `IInterHomeStockPoster`; they never change the cloud state themselves. In Plan 5 the poster is `UnavailableInterHomeStockPoster`, so they answer 409 `InterHomeTransferUnavailable`. No desktop UI for the inbox in Plan 5.
- `IInterHomeStockPoster { Task<Guid> PostOutAsync(Guid companyId, HomeTransfer t, CancellationToken ct); Task<Guid> PostInAsync(Guid companyId, HomeTransfer t, IReadOnlyList<HomeTransferLine> received, CancellationToken ct); }`. `UnavailableInterHomeStockPoster` throws 409 `InterHomeTransferUnavailable` (EN "Transfers between shops need an update of the stock module that is not installed yet." / SQ "Transferimet ndërmjet dyqaneve kërkojnë një përditësim të modulit të stokut që nuk është instaluar ende."). Within one home, transfers stay the existing stock document.
- Cloud in-transit per transfer = shipped minus received; receiving less or more writes a `TransferQuantity` discrepancy with `TransferId`.
- `[OWNER]` ask to the stock module owner (send as a written brief, do not implement here): document types `TransferOut` (Cr inventory, Dr inter-home clearing account, stock to a per-warehouse transit location) and `TransferIn` (Dr inventory, Cr clearing, from transit), with the clearing account code chosen with the accounting firm.

- [ ] **Step 1:** Failing tests: `Transfer_CloudRequest_ReachesSourceInbox`, `Transfer_ApproveShipReceive_StatesAndInTransit` (approve via REST, then ingested `out` and `in` halves), `Transfer_ShipRoute_DoesNotChangeState`, `Transfer_OutHalfFromNonSourceHome_Refused`, `Transfer_ReceiveShort_TransferQuantityDiscrepancy` (carries `TransferId`), `Transfer_CancelAfterShip_Refused`, `Transfer_ShipByNonSourceHome_403`, `Transfer_DefaultPoster_409_InterHomeTransferUnavailable`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(sync): transfer requests and halves between homes`.

### Task 14: Network stock

Owner: pako-backend (sonnet).

**Files:**
- Create: `backend/Pako.Api/Services/Sync/NetworkStockService.cs`.
- Modify: `SyncAdminController.cs` (`network-stock` and `network-stock/export` real; `[ProducesXlsx]`, `ExportLabels` keys `Export_NetworkStock_*` in both resx).
- Test: `backend/Pako.Tests/SyncNetworkStockTests.cs`.

**Interfaces:**
- Rows = cloud-homed warehouses from `stock_balances` (internal locations, `HomeId` null, `AsOf` now) union `mirror_stock_balances` summed over `LotKey` (`AsOf` = home's last applied event time) plus `InTransit` from Task 13. Paged, searchable, `negativeOnly`. Reads `stock_balances` directly; `InventoryController` and `StockReportDataService` are untouched.

- [ ] **Step 1:** Failing tests: `NetworkStock_UnionsCloudAndMirror`, `NetworkStock_NegativeOnly`, `NetworkStock_AsOfPerHome`, `NetworkStock_Export_LabelsInSq`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(sync): network stock view`.

### Task 15: Web: Homes page

Owner: pako-frontend (sonnet).

**Files:**
- Create: `apps/web/src/pages/sync/Homes.tsx`, `HomeDetail.tsx`, `apps/web/src/pages/sync/Homes.test.tsx`, `apps/web/src/i18n/messages.sync.ts`.
- Modify: router, `config/navLayout.ts` (Inventory category, after stock items; nothing removed), i18n registration in `messages.ts`.

**Interfaces:** consumes `sync/homes`, `pairing-code`, `revoke`, `settings`, `warehouse-homes`. List via `DataGrid` + `usePagedGrid`; status chips with theme tokens (`bg-success`, `text-warning-foreground`, destructive for offline/fiscal); held master rows shown when above zero; pairing code shown once in a dialog with expiry countdown; revoke behind `useConfirm`; warehouse home assignment with `Select`. Keys under `sync.homes.*` EN and SQ.

- [ ] **Step 1:** Failing tests: `homes_listsStatusFromFixture`, `homes_pairingCode_shownOnce`, `homes_revoke_confirmsThenCalls`, `homes_assignWarehouseHome`, `homes_emptyState`.
- [ ] **Step 2:** `pnpm --filter web test -- Homes`; FAIL. **Step 3:** Implement. **Step 4:** `test`, `typecheck`, `lint`: pass.
- [ ] **Step 5:** Commit `feat(web): homes and sync status`.

### Task 16: Web: Discrepancies, Network stock, Transfers

Owner: pako-frontend (sonnet).

**Files:**
- Create: `apps/web/src/pages/sync/Discrepancies.tsx`, `NetworkStock.tsx`, `HomeTransfers.tsx` and tests.
- Modify: `messages.sync.ts`, router, `navLayout.ts`.

**Interfaces:** discrepancies grid (filters home, kind, state; acknowledge with note dialog); network stock grid with "as of" per row, negative filter, Export button (`sync/network-stock/export`), item links via `itemPath`; transfers grid (`HomeTransferResponse`) with new request form (`CreateHomeTransferRequest`: source and destination warehouse, lines), approve for cloud-homed sources, cancel via `useConfirm`, the `InterHomeTransferUnavailable` message shown as an inline notice.

- [ ] **Step 1:** Failing tests: `discrepancies_acknowledgeWithNote`, `discrepancies_filterByKind`, `networkStock_asOfAndNegativeFilter`, `networkStock_itemLink`, `transfers_requestCreated`, `transfers_unavailableNoticeShown`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(web): discrepancies, network stock and transfers`.

### Task 17: Web (desktop): sync status and pairing

Owner: pako-frontend (sonnet).

**Files:**
- Modify: `apps/web/src/pages/settings/` desktop section (pair form, status, unpair, "resync" via `POST api/desktop/sync/rebase` behind `useConfirm`), the till's status area (unsent events count and age next to the fiscal status, warning colour after 1 h), `apps/web/src/lib/desktopBridge.ts` (sync methods), `messages.sync.ts`; tests beside `Settings.desktop.test.tsx`.

**Interfaces:** consumes `api/desktop/sync/status` (including `MovesInUnhomedWarehouses` and `HeldMasterRows`), IPC `pako:sync-pair`/`pako:sync-unpair`/`pako:sync-status` through `window.pakoDesktop` via `desktopBridge.ts` (absent in the browser: section hidden).

- [ ] **Step 1:** Failing tests: `desktopSync_pairForm_callsIpc`, `desktopSync_statusShowsUnsentAndLastAck`, `desktopSync_statusShowsUnhomedMovesCount`, `desktopSync_unpairConfirms`, `till_unsentOverOneHour_warning`, `browser_noBridge_sectionHidden`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** pass.
- [ ] **Step 5:** Commit `feat(web): desktop sync status and pairing`.

### Task 18: Scenario tests that pin Plan 5

Owner: qa-engineer (sonnet).

**Files:** Create `backend/Pako.Tests/SyncScenarioTests.cs` (cloud factory + two home schemas, fault-injecting `HttpMessageHandler`), `[Trait("Category","SyncScenario")]`.

- [ ] **Step 1:** Tests: `TwoHomes_SalesWhileCloudDown_DrainAfter_MirrorEqualsHomes`, `DuplicateDelivery_EveryBatchTwice_MirrorUnchanged`, `RestoreOlderBackup_NewEpoch_MirrorRebased_DifferencesListed` (snapshot schema, post more, restore copy, delete witness: asserts Task 7's witness-missing rule opens a new epoch and the mirror is rebased), `RestoreUndetectedByWitness_CaughtBySequenceConflict` (database and witness copied together: restore the schema snapshot **and** write a witness matching the restored database, so Task 7's startup check passes; post new sales; asserts the cloud answers `SequenceConflict`, a `SequenceConflict` discrepancy exists, the home opens a new epoch and the mirror ends equal to the home), `NightlyCheck_AfterInjectedLoss_FlagsOnlyThatItem`, `CouponsCopied_ViaQueue_StatusFollows`.
- [ ] **Step 2:** Run `--filter Category=SyncScenario`; fix harness issues only, product failures go back to their task. Kill-mid-upload at process level, 48 h offline, and power loss belong to Plan 6.
- [ ] **Step 3:** Commit `test(sync): scenarios`.

### Task 19: Runbook and repo notes

Owner: tech-writer (sonnet).

**Files:** Create `docs/STOCK_SYNC.md` (model, tables, protocols, epochs, pairing, alerts, what the cloud may not do, the `[OWNER]` ask, `[ERION]` steps, and the deferred items: `CouponMissingOnHome` reserved and unproduced, `PriceChange` documents not blocked on paired homes, no desktop transfer-inbox UI, moves in unhomed local warehouses not uploaded); modify `CLAUDE.md` "Things that already exist" (sync guard and capture in `SaveChanges` before the audit early return, foreign-home guard, mirror tables are quantity-only and keyed per move, warehouse and lot, `sync-secrets.json` outside backups).

- [ ] **Step 1:** Write; grep every named type, route, env var, IPC channel (`pako:sync-*`) and key (`SyncHomeRevoked`, the added `DiscrepancyKind` values) against the code.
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

- **Spec coverage:** ownership rule 1: Tasks 2, 4; rule 2 (movements, sequence, epochs, idempotent apply): Tasks 5, 7, 8, 9; rule 3 transfers: Task 13 (posting gated on `[OWNER]`); rule 4 allocation: transfers within the cloud use the existing stock document, between homes Task 13; rule 5 negative allowed and flagged: Tasks 6 (Warn), 14 (`negativeOnly`); rule 6 master data: Task 10; rule 7 frequency and nightly check: Tasks 8, 10, 12; rule 8 coupons on the queue: Tasks 5, 9; heartbeat and alerts: Tasks 11, 17; security: Tasks 3, 6; cloud may not post: Task 4; UI: Tasks 15-17; failure modes: Tasks 8, 9, 18. Deferred: `CouponMissingOnHome` (spec 7.3), mirror move list view (spec 9).
- **Stock module untouched:** capture and guard live in `PakoDbContext` and `Pako.Infrastructure/Sync`; reads only. Task 5 stops rather than modifying a source that bypasses the tracker.
- **Type consistency:** every record is defined once in Task 1; `SyncEventsRequest/Response` used by 8, 9; `Master*Dto` by 10; `HomeTransferDto`/`HomeTransferResponse`/`CreateHomeTransferRequest`/`ReceiveHomeTransferRequest` by 13, 16; `HeartbeatRequest` by 11; `DesktopSyncStatusResponse` by 8, 11, 17; `ISyncSide` (4) registered `Home` in 6, used by 5, 10; `SyncLotKey` (5) used by 7, 9, 12; `ISyncCaptureSignal` (5) implemented in 8; `HomeEpochs.OpenAsync` (7) used by 8, 12; `IInterHomeStockPoster` (13) only; `SefOutboxBands` (1) filled in 11 from Plan 4's `OutboxStatusResponse`; `DiscrepancyKind` (2) values produced by 9, 11, 12, 13.
- **Order:** 1 contract, 2 schema, then cloud identity (3, 4), home capture, pairing and epochs (5-7), cloud apply (9) before the uploader (8), then features (10-14), web (15-17), scenarios and docs (18, 19). Every task leaves the full PAKO suite green.
- **Proportion:** interfaces, test names and decisions; no code bodies.
