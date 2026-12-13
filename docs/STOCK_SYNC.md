# Stock ownership sync runbook

How stock moves from the desktop PCs ("homes") to the cloud, which side may post where, how a restore
or a broken link is recovered, and how a PC is paired. Design authority:
`docs/superpowers/specs/2026-12-09-desktop-only-and-stock-ownership-design.md`; plan:
`docs/superpowers/plans/2026-12-09-sef-plan-5-stock-ownership-sync.md`.

Status as of 2026-12-09: implemented and tested on branch `feat/stock-sync` (stacked on the unmerged
`feat/sef-separation`). Nothing here has run against production, a staging cloud or two real
machines. The steps that need that are in section 10. Every production step needs Erion's explicit go.

## 1. The model

- Every warehouse has one **home**: a paired PC, or the cloud (no `warehouse_homes` row).
- **Only the home posts stock in its warehouse.** The cloud never posts into a warehouse homed at a PC,
  and a PC never posts into a warehouse homed elsewhere. Both are refused with 409
  `WarehouseHomedElsewhere`, inside `SaveChanges`, with nothing saved.
- **Movements flow up.** Each home writes a durable outbox row in the same transaction as the stock
  move, uploads it in order, and the cloud applies it to a quantity-only mirror
  (`mirror_stock_moves`, `mirror_stock_balances`). The cloud ledger is not touched.
- **Negative stock is allowed and flagged.** A new pairing sets `NegativeStock = Warn` on the local
  company (once; an admin's later choice is kept). The cloud network-stock page can filter negatives.
- **Master data is cloud-owned.** Items, price lists, taxes and warehouses are edited on the cloud and
  pulled by the PCs. On a paired PC, local edits to them are refused (`MasterDataOwnedByCloud`).
- **Signed fiscal coupons ride the same queue** (`CouponIssued`, `CouponStatus`) into
  `mirror_fiscal_coupons`, which is write-once.
- **Desktop-only.** The home side runs only in the desktop build (`Desktop:Enabled=true`); the cloud
  side runs only when `Desktop:Enabled` is false and `Sync:CloudEnabled=true`. With neither, the
  side is `Off` and nothing is guarded or captured.

Which side a host is on is decided once at startup in `Program.cs` (`ISyncSide`: `Home(homeId)`,
`Cloud`, `Off`).

## 2. Tables

All 16 come from migration `20261208221532_AddStockSync`; mappings in
`backend/Pako.Infrastructure/Configurations/SyncConfigurations.cs`, entities in `backend/Pako.Domain/Sync`.
One schema serves both sides; "where" says which database actually uses the table.

| Table | Where | Purpose |
| --- | --- | --- |
| `sync_homes` | cloud | One row per registered PC: name, last seen, clock skew, unsent count, fiscal outbox bands, offline threshold, revoked flag, last alert state |
| `sync_home_credentials` | cloud | One row per issued token: SHA-256 hash only, never the token; revoked on re-pair or revoke |
| `sync_pairing_codes` | cloud | One-time pairing codes: hash only, 10 minute expiry, used/revoked stamps |
| `warehouse_homes` | both | Warehouse to home. Cloud: assignment. Desktop: copy keyed by the local warehouse id. No FK to `sync_homes` on purpose |
| `sync_home_epochs` | cloud | Epoch registry per home: opened/closed, previous epoch, reason, `AppliedThroughSeq` |
| `sync_received_events` | cloud | Idempotency log: one row per `(HomeId, EpochId, Seq)` with event id, kind, payload hash |
| `mirror_stock_moves` | cloud | Quantity-only copy of home moves, key `(MoveId, WarehouseId, LotKey)`, `LotKey` `''` for none |
| `mirror_stock_balances` | cloud | Running quantity per `(HomeId, WarehouseId, ItemId, LotKey)` |
| `mirror_fiscal_coupons` | cloud | Cloud copy of signed coupons; trigger `trg_mirror_fiscal_coupons_write_once` refuses DELETE and signed-field UPDATE |
| `sync_discrepancies` | cloud | Open and acknowledged findings (section 3.8) |
| `home_transfers` | cloud | Inter-home transfer header and state |
| `home_transfer_lines` | cloud | Transfer lines: requested, shipped and received quantity per item and lot |
| `sync_master_changes` | cloud | Change log of master data (written on the cloud side); `Xid` is `xid8` and feeds the master pull |
| `sync_link` | desktop | Single row (`Id = 1`): home id, cloud URL, current epoch, next sequence, master cursor, backoff state, last error, held master rows |
| `sync_outbox` | desktop | Durable event queue: kind, payload, epoch, sequence, sent/acked/superseded stamps |
| `sync_id_map` | desktop | Local id to cloud id for items, warehouses and price lists |

## 3. Protocols

### 3.1 Capture (home PC)

`PakoDbContext.SaveChanges` and `SaveChangesAsync` run, in this order, after audit capture and **before**
the audit early return (stock entities are not `[Audited]`, so a later insertion would never run):

1. `HomeGuard` refuses any added `StockMove` whose from/to location belongs to a warehouse homed
   elsewhere (cloud side: homed at any PC).
2. `SyncCapture` adds `sync_outbox` rows in the same save: `StockPosted` (one per save, lines only for
   warehouses homed at this PC; `Revaluation` and zero-quantity moves omitted), `CouponIssued`,
   `CouponStatus`.
3. `MasterChangeCapture` (cloud side only) adds `sync_master_changes` rows for items, price lists, taxes
   and warehouses.

If the save fails, the captured rows are detached. After a successful save the uploader is woken
in-process (`ISyncCaptureSignal`); the wake is a hint, the job also ticks on its own.

### 3.2 Outbox and uploader

`SyncUploadJob` (paired hosts, `BackgroundJobs:Enabled`) ticks every 60 s or when woken, and runs up to
50 rounds in a row. Per round (`SyncUploader.RunOnceAsync`), under a try-lock so two workers never overlap:

1. Open a new epoch first if the link has none or `NewEpochReason` is set.
2. **Sequence**: in one `REPEATABLE READ` transaction under the home advisory lock, assign gapless
   sequence numbers to unsequenced rows in `Id` order, but only rows whose `xmin` is below the snapshot
   horizon (a row from a still-open transaction is never overtaken). A pending `Checkpoint` is sequenced
   last, after every visible unsequenced row.
3. Announce the epoch to the cloud (`POST api/sync/epochs`) if not yet announced.
4. Send up to 200 sequenced rows (`POST api/sync/events`), `Authorization: Bearer <token>`, 30 s timeout.
   Item and warehouse ids are translated through `sync_id_map`; a row whose item or warehouse has no
   mapping holds the queue (`LastError` `UnmappedItem:<code>` or `UnmappedWarehouse:<id>`), no backoff.
5. Handle the reply, section 3.3.

Failure backoff (stored in `sync_link.NextAttemptAt`): 5 s, 30 s, 2 min, 10 min, then 10 min per
further failure; reset on success. HTTP 401 stops uploading (`LastError` = `SyncHomeRevoked`) until
re-paired. Acknowledged rows are deleted after 90 days (daily prune).

### 3.3 Cloud ingest results

`SyncIngest` applies a batch under a per-home advisory lock in one transaction. It never applies out of
order and ignores a re-sent event whose sequence slot holds the same event id.

| Result | Meaning | Home reaction |
| --- | --- | --- |
| `Applied` | Everything through `AppliedThrough` is stored | Mark rows acked; continue |
| `Gap` | A sequence is missing; `ExpectedSeq` says where to resume | Resend from there; if that sequence is no longer kept, open an epoch (`gap-unrecoverable`) |
| `SequenceConflict` | A sequence is already applied as a different event (typically a restored database replaying numbers). Batch rolled back, discrepancy `SequenceConflict` written | Open a new epoch (`sequence-conflict`) |
| `EpochClosed` | Unknown or closed epoch | Open a new epoch (`epoch-closed`) |
| `Refused` | Batch rolled back for `Reason`, e.g. `WarehouseNotHomedHere`, `CouponRegisterForeign`, `EventIdInUse`, `TransferUnknown`, `TransferHalfForeign`, `TransferStateInvalid` | Back off, `LastError` = `SyncRefused:<reason>` |

Bad batches are 400 with codes `SyncPayloadInvalid`, `SyncUnknownEventKind`, `SyncPayloadVersionUnsupported`,
`SyncBatchTooLarge` (over 500 events); a body over 16 MiB is 413. Payload `v` must be 1.

### 3.4 Epochs and the witness file

An **epoch** is one continuous sequence of events from one database state. A home opens a new epoch
(`HomeEpochs.OpenAsync`) whenever its database may have gone backwards or its stock scope changed. The
first event of every epoch (sequence 1) is a `Rebase`: the full current balances of the homed warehouses.
Opening an epoch supersedes unacked stock rows (including unsequenced ones, they are inside the
snapshot) and re-issues unacked coupon rows under new event ids.

| Reason | Trigger |
| --- | --- |
| `first` | Paired, no epoch yet |
| `re-paired` | Pairing changed (new token or `PairedAt`), even for the same home |
| `restore` | `POST api/desktop/sync/after-restore`, called by the desktop app after a kept restore |
| `witness-ahead`, `witness-other-epoch`, `witness-missing` | Startup check against the witness |
| `sequence-conflict`, `epoch-closed`, `gap-unrecoverable` | Cloud reply, section 3.3 |
| `homes-changed` | A master pull changed which warehouses are homed here |
| `manual` | `POST api/desktop/sync/rebase` (company admin) |

**Witness**: `sync-epoch.json` in `Desktop:DataDirectory` (outside backups) holds the current epoch id
and highest sequence. It is rewritten (temp file, flush, atomic replace) after each sequencing commit
and each epoch open. At startup `CheckAtStartupAsync` opens a new epoch if the witness is ahead of the
database, names another epoch, or is missing while the database has already sequenced events. A restore
of an older database therefore shows up as a witness that is ahead.

**On the cloud**, a new epoch's `Rebase` replaces the home's mirror balances with the home's numbers,
zeroes mirror rows of warehouses no longer reported, closes the home's older epochs and writes one
`RestoreRebase` discrepancy per quantity that changed (not for the home's very first epoch).

**Recovery from `SequenceConflict`** (database and witness restored together, so the witness did not
catch it): nothing to do by hand. The cloud refuses the batch and flags it; the next upload round opens
a new epoch and the `Rebase` corrects the mirror. Then acknowledge the `SequenceConflict` and
`RestoreRebase` rows on the Discrepancies page.

### 3.5 Master feed (cloud to home)

`GET api/sync/master?cursor=` returns changed items, price lists, taxes and warehouses (with their home)
plus the home's transfer inbox, 500 changes per page. The cursor is a Postgres `xid8` transaction id and
only transactions below `pg_snapshot_xmin` are served, so a commit that was still open is never skipped.
`MasterPuller` pulls every 5 minutes, or when woken, and at most 50 pages per run. `MasterApplier`
matches local items and warehouses by code into `sync_id_map`; rows it cannot apply are kept in
`sync_link.HeldMasterItems` with a reason (`MissingAccount:`, `MissingTax:`, `CodeTaken:`, `NameTaken:`,
`SlotTaken:`, `SaveFailed`) and counted as `HeldMasterRows`.

`CloudOwnedMasterDataFilter` (registered only on paired PCs) answers 409 `MasterDataOwnedByCloud` to any
non-GET call on `ItemsController`, `ItemVariantsController`, `TaxesController`, and to the routes
`CreatePriceList`, `UpdatePriceList`, `CreateWarehouse`, `UpdateWarehouse`.

### 3.6 Heartbeat, status flags and alerts

The job sends `POST api/sync/heartbeat` at most every 60 s: PC clock, unsent count and oldest unsent
time, SEF outbox bands (`Pending`, `Past24h`, `Past36h`, `Overdue`, `Rejected`), app version, held master
rows, unmapped item codes. The cloud stores them on `sync_homes` and evaluates four flags
(`HomeStatus.Evaluate`):

| Flag | True when |
| --- | --- |
| `Offline` | No heartbeat for more than `OfflineAfterHours` (default 6, settable 1 to 168 per home) |
| `ClockSkew` | PC clock differs from the cloud by more than 5 minutes |
| `UnsentOld` | Oldest unsent event is older than 1 hour (skew-corrected) |
| `FiscalAttention` | Any coupon past 24 h, past 36 h, overdue or rejected |

`SyncHomeStatusJob` (cloud, own `BackgroundService`, every 10 minutes, needs `Sync:CloudEnabled` and
`BackgroundJobs:Enabled`) emails the company's Inventory approvers through `NotificationOutbox` when a
flag turns on (templates `SyncHomeOffline`, `SyncHomeClockSkew`, `SyncHomeUnsentEvents`,
`SyncHomeFiscalPending`); one email per flag turn-on, no repeat while it stays on. There is no in-app
bell. Revoked homes raise nothing.

### 3.7 Nightly checkpoint

`CheckpointJob` (paired hosts) requests a `Checkpoint` once per local day, at 02:00 on or after, using the
PC's local time zone. The row is sequenced last in a round and carries the home's full balances at that
sequence. The cloud compares them with the mirror for warehouses homed at that PC and writes
`CheckpointMismatch` rows. `POST api/desktop/sync/checkpoint` (company admin) requests one on demand.

### 3.8 Discrepancy kinds

All values of `DiscrepancyKind`. Acknowledge on the cloud Discrepancies page (needs Inventory approve
permission); acknowledging writes who, when and an optional note (max 1000 characters) and does not change
any stock.

| Kind | Produced when | Who acknowledges |
| --- | --- | --- |
| `CheckpointMismatch` | Nightly checkpoint quantity differs from the mirror | Inventory approver, after finding the missing or double move |
| `RestoreRebase` | A new epoch's `Rebase` changed a mirror quantity (restore, re-pair, manual rebase) | Inventory approver; the mirror already equals the PC |
| `TransferQuantity` | Received differs from shipped, a transfer half shipped after cloud cancellation, or a transfer half with an unknown transfer or wrong state | Inventory approver; booking the difference is the accounting firm's call |
| `UnmappedItem` | The PC reports an item with no mapping, so its events are held. Closed automatically when the PC stops reporting it | Normally self-resolves; approver otherwise |
| `CouponMismatch` | Signed fields of a coupon differ from the first copy received, or the coupon's register belongs to another company | Inventory approver; escalate, signed coupons are write-once |
| `WarehouseNotHomedHere` | A PC sent stock for a warehouse not homed at it, or the cloud holds stock moves in a warehouse now homed at a PC (`CloudMovesInHomedWarehouse`) | Inventory approver after reconciling; the race flag is permanent once acknowledged (section 8) |
| `SequenceConflict` | A sequence number arrived with different content than what was applied | Inventory approver, after the new epoch has rebased |
| `CouponMissingOnHome` | Reserved. Nothing produces it (section 8) | n/a |

### 3.9 Inter-home transfers

State machine (`HomeTransferState`), all on the cloud:

`Requested` -> `Approved` -> `Shipped` -> `Received`; `Requested` or `Approved` -> `Cancelled`.

- Create: `POST sync/transfers` (Inventory write). Source and destination homes are taken from
  `warehouse_homes`; they must differ (a cloud-homed side counts as "no home"). Lines must be unique per
  item and lot.
- Approve: by a cloud user (`POST sync/transfers/{id}/approve`) or by the source home
  (`POST api/sync/transfers/{id}/approve`).
- Cancel: only from `Requested` or `Approved`.
- `Shipped` and `Received` are set **only** when the home's `TransferEvent` (`half` `out` or `in`) is
  ingested, in order with the stock events. The home-facing `ship` and `receive` routes exist but call
  `IInterHomeStockPoster`; the registered poster is `UnavailableInterHomeStockPoster`, which answers 409
  `InterHomeTransferUnavailable`. Real posting needs the stock owner's `TransferOut` and `TransferIn`
  document types (section 9).
- A transfer pulled to a PC appears in the master feed `Inbox`; there is no desktop UI for it yet.

## 4. Pairing procedure (operators)

Needs: a cloud user with Inventory approve permission on the company, and a company admin
(`FirmAdmin` or `ClientAdmin`) on the PC.

Cloud:

1. Cloud web app, Sync > Homes (`/sync/homes`): create a home (name it after the PC or shop).
2. Assign warehouses to the home (Home detail page, or `PUT api/companies/{id}/sync/warehouse-homes/{warehouseId}`).
   **Do this before the PC's first sale.** A warehouse that already has cloud stock moves is refused with
   409 `WarehouseHasCloudStock`.
3. Issue a pairing code on the home. It is 8 characters shown as `XXXX-XXXX`, single use, valid 10 minutes.

Desktop (company admin):

4. Settings > cloud sync panel: enter the cloud address (https; plain http only to this PC itself), the
   pairing code, and choose the local company. Pair.
5. The app calls `POST api/sync/pair`, receives a home id, cloud company id and token, seals the token with
   the OS keystore (Electron `safeStorage`) in `sync-secrets.json` in the data directory, and restarts the
   API with the `Sync__*` variables.
6. Verify: the panel shows paired; the cloud Homes page shows the home with a recent "last seen" within
   about a minute; make a test sale and check the cloud network-stock page (`/sync/network-stock`).

**Unpair** (desktop, company admin, confirmation required): deletes `sync-secrets.json` and restarts the
API unpaired. `sync_link` is left as is; pairing again later opens a new epoch. Unpairing does not tell the
cloud: also revoke the home there.

**Revoke** (cloud, home detail): marks every token of the home revoked. The PC's next call gets 401
`SyncHomeRevoked` and stops uploading. Revoking does **not** remove the home's `warehouse_homes` rows; the
warehouses stay homed there, so reassign them if the PC is gone.

**Re-pair / replace a PC**: issue a new code on the same home. Pairing revokes the home's previous tokens
and the PC opens an epoch `re-paired`.

Secrets handling: the token has the shape `pkh_<32 hex>_<43 url-safe base64>`; the cloud stores only its
SHA-256 hash; the PC stores it sealed. It is never logged (a test captures all log categories at Trace).
`sync-secrets.json` and `sync-epoch.json` live in the data directory and are **outside backups** (a backup
holds only the database dump, the Sef store and a manifest). An unreadable `sync-secrets.json` is renamed
`sync-secrets.unreadable-<stamp>.json`, never overwritten. A paired PC with no `Desktop:DataDirectory`
refuses to start.

## 5. Routes, configuration, codes

### 5.1 Routes

| Prefix | Auth | Controller |
| --- | --- | --- |
| `api/companies/{companyId}/sync/*` (cloud admin) | User JWT plus `RequireCompanyAccess` on the Inventory module | `SyncAdminController` |
| `api/sync/*` (home-facing) | `HomeToken` scheme (`Authorization: Bearer pkh_...`), policy `SyncHome`; `pair` is anonymous and rate-limited | `SyncController` |
| `api/desktop/sync/*` (desktop only, hidden on the cloud) | User JWT; `after-restore` anonymous behind the launch-secret cookie | `DesktopSyncController` |

Cloud admin (`api/companies/{companyId}/sync/`):

| Route | Permission |
| --- | --- |
| `GET homes`, `POST homes`, `POST homes/{id}/pairing-code`, `POST homes/{id}/revoke`, `PUT homes/{id}/settings` | Inventory, approve |
| `GET warehouse-homes`, `PUT warehouse-homes/{warehouseId}` | Inventory, approve; PUT answers 409 `SyncNotEnabledHere` unless the host is the cloud side |
| `GET discrepancies`, `POST discrepancies/{id}/acknowledge` | Inventory, approve |
| `GET network-stock`, `GET network-stock/export` (xlsx) | Inventory, view |
| `GET transfers` | Inventory, view |
| `POST transfers`, `POST transfers/{id}/cancel` | Inventory, edit |
| `POST transfers/{id}/approve` | Inventory, approve |

Home-facing (`api/sync/`): `POST pair`, `POST events`, `POST epochs`, `POST heartbeat`, `GET master`,
`POST transfers/{id}/approve`, `POST transfers/{id}/ship`, `POST transfers/{id}/receive`.

Desktop (`api/desktop/sync/`): `GET status`, `POST after-restore`, `POST checkpoint` (company admin),
`POST rebase` (company admin).

Pilot migration (`api/companies/{companyId}/sync/pilot/`, `SyncPilotController`): `POST plan`, `POST apply`,
`POST rollback`; company admin only, 404 unless the host is the cloud side (section 11).

### 5.2 Environment variables

Read once at startup by `SyncOptions`; the desktop shell sets them for the API child only (never for the
Sef.Local child).

| Variable | Side | Meaning |
| --- | --- | --- |
| `Sync__CloudUrl` | PC | Cloud base address; https, or http to loopback only |
| `Sync__HomeId` | PC | Home id from pairing |
| `Sync__HomeToken` | PC | Home token (secret) |
| `Sync__LocalCompanyId` | PC | Company on this PC being synced |
| `Sync__CloudCompanyId` | PC | The same company's id on the cloud |
| `Sync__PairedAt` | PC | Pairing time; a change means a new pairing (new epoch) |
| `Sync__CloudEnabled` | cloud | `true` turns the cloud side on (needs `Desktop:Enabled` false) |

If any `Sync__*` pairing variable is set, all six must be valid or the API refuses to start; the error never echoes the token.
Also needed on a PC: `Desktop__Enabled=true`, `Desktop__DataDirectory`.

Desktop IPC channels (renderer to main, via `window.pakoDesktop`): `pako:sync-pair`, `pako:sync-unpair`,
`pako:sync-status`.

### 5.3 Error codes (ProblemDetails `code`)

| Code | Status | Where |
| --- | --- | --- |
| `WarehouseHomedElsewhere` | 409 | Any save that would post into a warehouse homed elsewhere |
| `MasterDataOwnedByCloud` | 409 | Master-data write on a paired PC |
| `SyncPairingCodeInvalid` | 400 | `pair`: unknown, used, revoked or expired code |
| `SyncHomeRevoked` | 401 | Home-facing routes, revoked token or home |
| `SyncPayloadInvalid`, `SyncUnknownEventKind`, `SyncPayloadVersionUnsupported`, `SyncBatchTooLarge` | 400 | `events`, `epochs` |
| `SyncEpochClosed` | 409 | `epochs` |
| `SyncNotPaired` | 409 | Desktop `checkpoint`, `rebase` on an unpaired PC |
| `SyncNotEnabledHere` | 409 | `PUT warehouse-homes` on a host that is not the cloud side |
| `SyncHomeUnknown` | 400 | Assigning a warehouse to an unknown or revoked home |
| `WarehouseHasCloudStock` | 409 | Assigning a warehouse that already has cloud stock moves |
| `SyncOfflineAfterHoursInvalid` | 400 | Home settings outside 1 to 168 |
| `SyncNetworkStockWarehouseUnknown` | 400 | Network stock filter on an unknown warehouse |
| `HomeTransferWarehouseInvalid`, `HomeTransferSameHome`, `HomeTransferItemUnknown`, `HomeTransferLinesInvalid` | 400 | Create transfer, receive |
| `HomeTransferStateInvalid` | 409 | Transition not allowed from the current state |
| `HomeTransferNotYourHome` | 403 | Home-facing transfer route called by the wrong home |
| `InterHomeTransferUnavailable` | 409 | Home-facing `ship` or `receive` (section 3.9) |
| `PilotWarehouseHomedElsewhere`, `PilotWarehouseHasCloudStock`, `PilotDraftStockDocuments`, `PilotOpenTransfers` | 409 | Pilot `apply` (section 11.2) |
| `PilotHomeNotDrained` | 409 | Pilot `rollback` while the home has unsent events (section 11) |
| `PilotHomeHeartbeatStale` | 409 | Pilot `rollback` when the home's last heartbeat is older than 10 minutes (section 11) |
| `PilotWarehouseUnknown` | 400 | Pilot routes: empty list or a warehouse of another company |

The uploader stores its own failures as strings in `sync_link.LastError`, shown on the desktop status:
`SyncRefused:<code or reason>`, `SyncCloudError:<status or outcome>`, `SyncCloudUnreachable`,
`SyncHomeRevoked`, `SyncNotPaired`, `UnmappedItem:<code>`, `UnmappedWarehouse:<id>`.

### 5.4 Regenerating the API client

`pnpm generate:api-client` still follows CLAUDE.md hazard 6. Additionally, start the API with
`Desktop__Enabled=true` plus `Desktop__DataDirectory`, `Desktop__LaunchSecret` and `Jwt__Key`
(and `ASPNETCORE_ENVIRONMENT=Development`). Without them the desktop controllers drop out of
`/openapi/v1.json` and the generated client loses about 500 lines, including the `api/desktop/sync/*` operations.

## 6. Web pages

| Route | Page | Notes |
| --- | --- | --- |
| `/sync/homes` | Homes | List, status chips, create, pairing code, revoke; module `inventory` |
| `/sync/homes/:homeId` | Home detail | Offline-after hours setting, warehouse assignment |
| `/sync/discrepancies` | Discrepancies | Filter by state, home, kind; acknowledge |
| `/sync/network-stock` | Network stock | Cloud stock balances plus mirrored home balances per warehouse and item, in transit, `negativeOnly` filter, xlsx export |
| `/sync/transfers` | Transfers | Create, approve, cancel, state filter |
| Settings (desktop only) | Desktop sync panel | Status, pair, unpair (confirmation), and "resync" (`POST api/desktop/sync/rebase`); admin-only actions shown to company admins only |
| Till (POS) | Till sync status | Small "N unsent" strip while paired, warns when the oldest unsent event is overdue |

## 7. What the cloud may not do

- Post stock into a warehouse homed at a PC (409 `WarehouseHomedElsewhere`). `PUT warehouse-homes` is
  refused unless the host is the cloud side, so the guard is always on when homes exist.
- Assign a warehouse that already has cloud stock moves to a home (409 `WarehouseHasCloudStock`).
- Change a signed coupon: `mirror_fiscal_coupons` is write-once by trigger.
- Move a PC's stock "up" through the ledger: the mirror is quantity-only; nothing posts to the cloud
  ledger from sync.
- Accept events out of order, or apply a sequence twice.
- Mark a transfer `Shipped` or `Received` from a REST call; only the home's `TransferEvent` does.

## 8. Known limits and operator notes

- **Startup fails closed.** If opening an epoch fails 5 times (serialization failures) or the witness
  file cannot be written, the API does not start. A missing or unreadable witness on read is treated as
  missing and opens an `witness-missing` epoch if the database already sequenced events.
- **Assign homes before first use.** Cloud sales into a warehouse before it is homed make the cloud hold
  moves there; assigning is then refused (`WarehouseHasCloudStock`) or, if raced, flagged
  `WarehouseNotHomedHere` (`CloudMovesInHomedWarehouse`).
- **Race flag is permanent once acknowledged.** The check runs on a heartbeat when the home's set of
  homed warehouses changed, otherwise at most every 15 minutes per home (in-memory throttle per API
  instance), and is not re-raised for the same warehouse after it exists, acknowledged or not.
- **Checkpoint superseded by a new epoch** is dropped and not requested again the same day (`LastCheckpointOn`
  is already set). Next one is the following 02:00, or request it with `POST api/desktop/sync/checkpoint`.
- **Clearing a warehouse's home** (`PUT warehouse-homes` with no home) is allowed with no check that the
  PC's queue is drained and no conversion of the mirror balance. Events the PC captured before it
  learned of the change are refused by the cloud (`WarehouseNotHomedHere`). Once the PC pulls the change
  it opens a `homes-changed` epoch whose `Rebase` leaves the warehouse out, so the cloud zeroes its mirror
  rows (with `RestoreRebase` rows). Let the PC finish uploading before clearing.
- **Stock stranded in a re-homed warehouse**: if the cloud re-homes a warehouse, the old PC's guard
  refuses further local posting there; its stock stays on the old PC's books.
- **`PriceChange` documents are not blocked** on paired PCs: `CloudOwnedMasterDataFilter` does not cover
  the stock module, so local price edits through price-change documents remain possible.
- **Synthetic `Cloud` price change**: when the pull creates prices it records a posted `PriceChange` with
  `Notes = Cloud`; it shows in the price-change list.
- **Cloud deletes are not propagated** to PCs.
- **`MasterPuller` MaxPages = 50** per run (500 changes each): a large first sync takes several 5-minute runs.
- **`CouponMissingOnHome` is reserved and unproduced**: the `Rebase` payload carries no coupon list.
- **No desktop transfer-inbox UI.** A PC gets the inbox in the master feed but nothing shows or acts on it.
- **Moves in unhomed local warehouses are not uploaded.** They are counted in the desktop status field
  `MovesInUnhomedWarehouses` (moves since pairing). Home the warehouse on the cloud to include it.
- **Local warehouses the cloud does not know**: `VehiclesController` (`CreateStockWarehouse`) and
  `StockService.DefaultWarehouseAsync` can create a local warehouse; once homed here, its events are held
  (`UnmappedWarehouse:`) until the cloud knows it.
- **Proxy**: pairing calls the cloud with Node `fetch` from the desktop shell, which does not use a
  proxy configured for Windows; a PC that reaches the internet only through a mandatory proxy may fail to
  pair. Not verified for the uploader (.NET `HttpClient`).
- **Offline till-signed coupons** cannot be refused server-side: the cloud only mirrors them.
- **`SefCouponUncommitted`** (log line in `PosController`): the SEF issued a coupon but the sale did not
  commit. With the home guard a refused sale never reaches fiscalization (the save runs first); this path
  is the existing SEF one. A coupon with no sale can only come from an external till signature.
- **Pair and unpair need a company admin** on the PC (enforced in the web panel; checkpoint and rebase
  routes check it on the server). IPC itself does not check the role: unverified beyond the web gate.
- **Alerts are emails** to Inventory approvers; there is no bell or inbox.
- **One company per PC is synced.** Capture, the home guard and the master-data block apply only to
  `Sync:LocalCompanyId`; other companies on the same PC post and edit freely and are never uploaded.
- **Re-pairing to another company** (cloud or local company id changes) clears `sync_id_map`,
  `warehouse_homes`, the master cursor and held items, and supersedes every unsent outbox row of the old
  pairing, coupons included (logged as a warning with the count). Those events never reach the old cloud
  company. Drain the queue before re-pairing. Re-pairing the same companies keeps the maps.
- **Request size ceiling: 16 MiB.** A single `Rebase` or `Checkpoint` larger than that is refused with 413
  on every retry and the queue stops behind it; split the home's warehouses across homes if that happens.
  The upload timeout is 30 s plus 1 s per 100 KB of body, capped at 10 minutes.
- **Migration merge order.** Two migrations are dated 2026-12-08: `AddSefRemoteSupport`
  (`feat/sef-separation`) and `AddStockSync` (this branch). Merge `feat/sef-separation` first. If `main`
  gains a migration before this branch merges, regenerate `AddStockSync` on top of it; never edit a merged
  migration.
- **Mirror coupons block company deletion.** `mirror_fiscal_coupons` has a write-once trigger like
  `fiscal_documents`, so the cascade from deleting a company fails once it holds mirrored coupons.
- **Manual rebase while uploading** answers 409 `SyncUploadBusy`; retry when the round ends.
- **Rebase lists unsent postings as differences.** Postings not yet uploaded when an epoch opens are
  folded into the `Rebase`, so they show as `RestoreRebase` rows.
- **Cloud ahead of the PC.** When the cloud reports a sequence beyond the PC's last one (an undetected
  restore), the PC opens a `cloud-ahead` epoch.

- **Plan 6 chaos and soak coverage.** The gate run of 2026-12-10 (commit ad022b0) passed these. `SyncChaosTests`: a kill after the
  cloud applied but before the ack resends the same seq and applies once; a lost response applies once; an ingest
  connection killed mid batch applies nothing and the retry succeeds; a kill inside the sequencing transaction consumes no
  seq; a crash between the outbox commit and the signal is picked up by the tick; a lot-tracked sale killed mid upload keeps
  its lot keys; 48 hours offline drains 5000 events in seq order, loads one batch at a time and never exceeds the backoff
  cap; an unsent old row raises after 1 hour and clears after the drain; the clock jumping back 2 hours does not stall
  upload and jumping forward 6 hours is flagged without reordering. `SyncSoakTests`: 50k stock events upload and ingest
  within budget with the mirror equal to the home, the network stock page over 50k mirror rows stays within budget in at most 5 queries that read the balance
  tables and no movement table (it loads every balance row of the company and pages in memory, so
  `mirror_stock_balances` is read by a sequential scan; no index claim is made), the
  nightly checkpoint of 20k items stays within budget with no discrepancy, and the race check query uses its index. Soak
  tests carry `[Trait("Category","SyncSoak")]`, skip unless `PAKO_SOAK=1` and scale with `PAKO_SOAK_BUDGET_FACTOR`;
  the Docker power-loss test needs `PAKO_CHAOS_DOCKER=1`. The gate sets `PAKO_SOAK=1`; see `docs/SEF_CUTOVER.md` section 12.
  Sef.Local's `PowerLossTests` copy a consistent WAL snapshot taken under a write lock, not a true power-loss image
  (`docs/SEF_CUTOVER.md` 11.6); real power loss is S7 below.
- **Pilot migration** (moving an existing cloud company onto a desktop home): section 11 (dry run, accounting step
  for stock left behind, apply, seed, rebase, verify, rollback). Limits: opening documents carry cloud ids; items
  created before sync was on are not in the master feed until saved once on the cloud (`NotInMasterFeed`); a migrated
  warehouse with cloud history raises one `CloudMovesInHomedWarehouse` flag to acknowledge.

## 9. The `[OWNER]` ask

Posting a transfer between homes needs two stock document types on the home PC (`TransferOut`,
`TransferIn`) and an inter-home clearing account. That is the stock module owner's work; the request is
in `docs/STOCK_OWNER_INTERHOME_TRANSFER_REQUEST.md`. Status: not done, waiting on the owner. Until then
inter-home transfers stop at 409 `InterHomeTransferUnavailable`.

## 10. Steps only Erion can do

All six: not done, needs Erion.

- **S1 Two real machines.** Windows PC A (home) and the hosted staging cloud. Build with Plan 4 E5 test config. On staging create a home, assign the shop warehouse, pair PC A with the code. Sell 20 items on a LAN till PC; within 2 min staging network stock shows them. Pull the network cable for 1 h, sell 50 more, plug back: all arrive, Homes page showed "offline" after the configured hours (set to 1 for the test), no duplicates. Needs Erion: staging deploy of `api/sync/*` (hosted change). Status: not done, needs Erion.
- **S2 Restore on a real PC.** On PC A take a backup, sell 10, restore the backup in the app: the Homes page shows a new epoch and `RestoreRebase` discrepancies for exactly those items; acknowledge them. Status: not done, needs Erion.
- **S3 Production.** Deploying `api/sync/*` and the migration `AddStockSync` to production, and pairing any real shop: Erion's explicit go. Status: not done, needs Erion.
- **S4 Decisions.** Confirm the design's section 11 decisions, especially the quantity-only mirror (no ledger consolidation), Warn on homes, and cloud-owned master data blocking local item edits for paired PCs. Status: not done, needs Erion.
- **S5 Accounting.** With the partner accounting firm: is each desktop company the same legal entity as the cloud company, and the clearing account for inter-home transfers (feeds the `[OWNER]` ask). Status: not done, needs Erion.
- **S6 ATK.** Whether the cloud copy of signed coupons needs any notification under Art. 7(4) (it changes no generation, storage or transmission to ATK). Status: not done, needs Erion.

Plan 6 adds (all not done, need Erion):

- **S7 Windows power loss.** On a Windows PC with the installer: pull the power during a sale burst; on boot the app starts, Sef.Local reopens, the coupon sequence has no gap, the uploader resends and the cloud shows no duplicates. Status: not done, needs Erion.
- **S8 Real process kill on Windows.** Task Manager end-process on `Pako.Api` mid-upload; restart; one apply. Status: not done, needs Erion.
- **S9 Pilot company.** Review the dry-run report for the pilot company; decide with the partner accounting firm how stock left behind leaves the cloud books; then run apply on staging. Running it on production is a production change: explicit go needed. Procedure: section 11. Status: not done, needs Erion.
- **S10 Fiscal data.** Whether pilot `fiscal_documents` and PAKO fiscal keys are kept or archived after the pilot moves to Sef.Local. Nothing is dropped by Plan 6; dropping needs Erion's explicit go. Status: not done, needs Erion.
- **S11 ATK.** Credentials and ApplicationId for the Desktop entry; run `FiscalAtkLiveTests` with `ATK_LIVE_TEST=true` and the VerifyTests portal checks; set the checklist items in `docs/certification/atk-checklist.json` to done; submit the dossier with the section 14 documents that only Soloop can sign; the Art. 7(4) notification question (S6); repeated-send idempotence (blocker ix). Status: not done, needs Erion.
- **S12 Release.** Run `pnpm sef:release-gate` on the release commit, then decide merge order (`feat/sef-separation`, then `feat/stock-sync`, squash the merge commit `3d7d8f7` and the scratch commit `c9c1521`), and approve any staging or production deploy. Status: not done, needs Erion. Since Plan 7 there is nothing to mirror: SEF changes are released from `soloop-solutions/sef` and PAKO bumps its pin (`docs/SEF_RELEASING_FOR_PAKO.md`).

Related runbook: `docs/SEF_CUTOVER.md` (SEF mode switch and coupon leg).

## 11. Pilot migration

Moving an existing cloud company (warehouses with history, stock on the cloud books, maybe PAKO fiscal
coupons) onto a desktop home. Code: `backend/Pako.Api/Services/Sync/PilotMigration.cs`, routes in
`SyncPilotController`, tests in `backend/Pako.Tests/PilotMigrationTests.cs` and the scenario
`Pilot_EndToEnd_PlanApplySeedRebase_MirrorEqualsHome` in `SyncScenarioTests`. Nothing here has run on
staging or production (section 10, S9).

Routes (`api/companies/{companyId}/sync/pilot/`), all `POST`, company admin only
(`RequireCompanyAccess(adminOnly: true)`, 403 otherwise), and 404 unless the host is the cloud side
(`Sync:CloudEnabled=true`, not desktop):

| Route | Body | Writes |
| --- | --- | --- |
| `plan` | `PilotPlanRequest(HomeId, WarehouseIds)` | Nothing |
| `apply` | `PilotPlanRequest` | `warehouse_homes` rows (through EF, so `sync_master_changes` records them for the PC), one audit event |
| `rollback` | `PilotRollbackRequest(HomeId, WarehouseIds)` | Removes those `warehouse_homes` rows, one audit event |

An unknown or revoked home answers 400 `SyncHomeUnknown` (rollback accepts a revoked home); an empty list
or a warehouse of another company answers 400 `PilotWarehouseUnknown`.

**Fiscal safety.** The migration never writes `fiscal_documents`, `pos_registers` or any key: it only
counts coupons per register (`fiscal_documents` grouped by register; `pos_registers` read as id, code,
name and store only, never `EncryptedPrivateKeyPem`). Pinned by `Plan_NeverReadsKeyColumns` (every SQL
statement of plan, apply and rollback captured) and `Pilot_FiscalTablesUntouched` (row hash of both tables
equal before and after apply and rollback). It never posts stock on the cloud: stock left behind is only
reported, and the opening documents are only returned for the PC to post. Whether the pilot's
`fiscal_documents` and PAKO keys are kept or archived afterwards is S10.

### 11.1 Dry run (`plan`)

The response, per requested warehouse:

- `Warehouses`: code, current home, `Status` (`Ready`, `AlreadyHomed` at this home, `Blocked`), cloud
  quantity and value, draft stock documents, open inter-home transfers.
- `StockLeftBehind`: every non-zero cloud balance (internal and transit locations) per item and lot, with
  value at the item's average cost. Negative balances are listed too.
- `OpeningDocuments`: one ready `SaveStockDocumentRequest` per warehouse (type `Opening`, today's date,
  positive balances only, unit cost = average cost, lot number and expiry kept, `Notes = "Pilot migration"`).
  **Ids are cloud ids.** A PC that pulled the items and the warehouse from the cloud normally holds the same
  ids; where its `sync_id_map` maps a cloud id to another local id, translate before posting.
- `UnmappedItems`: items with stock left behind that the PC cannot receive yet: `NotInMasterFeed` (the item
  has no `sync_master_changes` row: items created before sync was on are not in the feed until edited and
  saved once on the cloud) or `ReportedUnmappedByHome` (an open `UnmappedItem` discrepancy for that home).
- `Coupons`: per register of a store whose warehouse is in the list: coupons, unsent (`Pending`),
  rejected, last coupon id.
- `Blockers`: `<code>:<warehouse code>` for each reason apply would refuse.

**Keep the first dry-run report.** Its `OpeningDocuments` are the quantities the PC starts with; once the
stock has left the cloud books, a later dry run shows none.

### 11.2 Blockers (apply refuses with 409 and the first code; ProblemDetails `blockers` lists them all)

| Code | Cause | Fix |
| --- | --- | --- |
| `PilotWarehouseHomedElsewhere` | The warehouse is homed at another PC | Roll it back there (drained) first |
| `PilotWarehouseHasCloudStock` | Non-zero cloud balance in the warehouse | The accounting step (11.3) |
| `PilotDraftStockDocuments` | A draft stock document has the warehouse as source or destination | Post or delete it on the cloud |
| `PilotOpenTransfers` | An inter-home transfer `Requested`, `Approved` or `Shipped` touches the warehouse | Finish or cancel it |

Unlike `PUT warehouse-homes` (refused with `WarehouseHasCloudStock` once the warehouse has any cloud stock
move), the pilot accepts a warehouse with history as long as every balance is zero.

### 11.3 Procedure

1. **Dry run** `plan` for the home and its warehouses. Save the report (it is the record of what moves).
2. **Accounting step** for `StockLeftBehind` (Decision: the migration never posts it). With the partner
   accounting firm, choose how the stock leaves the cloud books (write-off, transfer to a cloud holding
   warehouse, or a journal) and post it through the normal stock documents. Clear drafts and open transfers.
3. **Items**: for each `NotInMasterFeed` item, edit and save it once on the cloud so it enters the master feed.
4. **Dry run again**: `Blockers` empty, every warehouse `Ready` or `AlreadyHomed`.
5. **Apply**. Idempotent: a warehouse already homed at this home is reported in `AlreadyHomed` and nothing is
   written for it; a rerun after a failure completes the rest (one transaction, advisory lock per company,
   one `PilotMigrationApplied` audit event per run that changed something, none on a no-op).
6. **Seed the PC**: let it pull master data (warehouse and items arrive, the warehouse is homed there), then
   post each saved opening document on the PC (Inventory > stock documents, type Opening).
7. **Rebase**: on the PC, Settings > cloud sync > resync (`POST api/desktop/sync/rebase`, company admin), then
   let the queue drain.
8. **Verify**: cloud network stock for the warehouses equals the PC's stock and the opening documents; no
   `RestoreRebase` differences beyond what you expect. Expect one `WarehouseNotHomedHere`
   (`CloudMovesInHomedWarehouse`) per migrated warehouse on the first heartbeat, because the cloud holds its
   history: acknowledge it (section 8, the flag is then permanent).

**Rollback** (`rollback`): refused with 409 `PilotHomeNotDrained` while the home has unsent events (last
heartbeat `UnsentEvents > 0`, or an upload applied after the last heartbeat) unless the home is revoked, and
with 409 `PilotHomeHeartbeatStale` when the last heartbeat is older than 10 minutes
(`PilotMigration.HeartbeatFreshness`; the PC beats every minute), since an offline PC may hold sales its last
heartbeat did not count, and the `homes-changed` epoch would supersede them; a revoked home is exempt;
then removes the homes of the listed warehouses held by this home (others are returned in `NotHomedHere`)
and stages one `PilotMigrationRolledBack` audit event. The PC pulls the change and opens a `homes-changed`
epoch whose `Rebase` leaves the warehouse out, which zeroes its mirror rows (section 8, clearing a home).
Stock the PC holds stays on the PC's books; bring it back to the cloud with normal stock documents.
Rollback then apply restores the same homes.

Known limit: apply does not stop a cloud posting racing it in the same instant (as with
`PUT warehouse-homes`); the race flag above catches it.
