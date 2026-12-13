# Desktop-only SEF and stock ownership: design amendment

Status: draft for Erion's check, 2026-12-09. Author: Claude, from Erion's decisions of 2026-12-09. Amends `docs/superpowers/specs/2026-12-07-sef-separation-design.md` (the "base design"). Also reverses one non-goal of the untracked desktop design (`/Users/erionavdiu/dev/pako/docs/superpowers/specs/2026-11-16-desktop-app-design.md:19`, "No sync of any kind between local and hosted PAKO"); that file is Erion's to update.

## 0. What this supersedes and what stays

Superseded in the base design:

| Base design | Replaced by |
|---|---|
| 1 requirement 2 "Cloud and Desktop both ship, each as its own ATK entry"; 2 goal "Two ATK entries"; 8 decision "Two ATK entries" | One ATK entry: Desktop Windows (section 2 here) |
| 2 goal "A cloud SEF acts as escrow copy, reconciliation hub and monitor, and issues for devices that cannot run an agent" | Sef.Cloud is not shipped; it stays as the dormant reference host of the conformance suite. The cloud keeps an escrow-lite copy of coupons through the PAKO sync queue (section 6) |
| 5.1 "One core, two hosts" as a *shipping* statement | Two hosts stay in code (Plan 4); only Sef.Local ships |
| 5.2 Local-first issuing for web customers, the PAKO Station, cloud-issued phone/tablet registers | Dropped. Selling and fiscalizing happen only on desktop PCs (section 8) |
| 5.7 "the cloud-issued till refuses the sale"; the hosted till as a fiscal till | The hosted till does not fiscalize |
| 5.9 Flows 1, 3, 5 (Station and Sef.Cloud legs) | Flow 2 and 4 stand for the desktop; replication goes desktop PAKO to cloud PAKO (section 5) |
| 5.10 table, "Station" rows | Apply only to the desktop main PC (its own data, no snapshot needed) except master data freshness (section 5.5) |
| 6 certification scope "files two entries (Cloud, Desktop Windows)" and 7 phase 10 "File the Cloud entry only once the station exists" | One Desktop Windows entry, the package describes Sef.Local inside the PAKO installer |
| 7 phases 6 (Station) and 7 (escrow replication via Sef.Cloud) | Plan 5 (this amendment's plan): stock ownership sync with coupons on the same queue |
| 8 "conditional" call on Sef.Cloud issuing; browser-to-localhost spike and Electron till fallback | Moot |
| 9 ATK questions on the Cloud entry, server-held keys and two entries per ApplicationId | Moot; the rest of section 9 stays |

Stays unchanged: 3 constraints, 5.3 contract v1, 5.4 guarantees (on Sef.Local), 5.5 reconciliation inside the SEF, 5.6 key custody (Local), 5.8 governance (one entry), 7 phases 0 to 5, 8 (chaos tests, now for the desktop and the sync queue), 9 (pilot migration, needs Erion's go). Plans 1 to 4 stand as written; Plan 2 and 3 artefacts (remote mode, `sef_credentials`, floors, shadow) stay in code, dormant. No PAKO fiscal table, column or key (`fiscal_documents`, `pos_registers.EncryptedPrivateKeyPem`, `PAKO_FISCAL_KEY*`) is dropped without Erion's explicit go.

## 1. Intent

Erion, 2026-12-09: "I want to offer SEF only as a desktop app, not on the cloud/browser; then PAKO ERP is on its own." And: "From time to time I update the cloud stock levels/information so it's visible in the ERP, but everything else is a desktop app working on the machine."

So the product is: a desktop PAKO on each shop's main PC (LAN till PCs open the main PC's till, `apps/desktop/src/tillMode.ts`), which sells, fiscalizes through its own Sef.Local and keeps its own books; and the hosted PAKO ERP as back office: master data owner, a mirror of every shop's stock, a second copy of coupons and the place where several shops are seen together.

## 2. Goals, non-goals, anti-goals

Goals
- One certified SEF: Sef.Local in the Windows installer, one ATK entry (Desktop Windows).
- Every warehouse has exactly one home; only the home changes its stock.
- The cloud sees every home's stock within a minute of the home being online, and knows how stale each view is.
- Nothing is lost when a link, a PC or the cloud is down; nothing is applied twice; a restored backup never rolls the cloud back silently.
- Signed coupons reach the cloud as a second copy.
- Differences between a home and the cloud are found nightly and shown to a person.

Non-goals
- A certified cloud SEF, an offline web till, fiscalization on phones or tablets.
- Consolidating desktop ledgers into the cloud ledger (stock *quantities* are mirrored; journal entries are not).
- Changing the stock module's posting logic (`docs/INVENTORY_PLAN.md`, owned by another developer).
- Live multi-master editing of items or prices on both sides.

Anti-goals (failure even if it technically works)
- A sale refused because a stock view was stale.
- The cloud silently "fixing" a home's quantity.
- A mirror that double-counts after a duplicate delivery or a restored backup.
- The cloud posting into a warehouse it does not home.

## 3. Constraints

- The stock module is additive-only from here (`CLAUDE.md`, "Do not rework it from here"). The sync layer reads stock moves; it never changes how they are posted.
- Facts verified in code (Plan 5 preflight has file:line): stock moves have a stable `Guid` v7 id and a database identity `Sequence`; their quantities and sources are never edited, but their cost fields **are** rewritten by back-dated replay; posted stock documents cannot be discarded, corrections are new documents; a transfer is one document moving stock directly between two warehouses of one database; the `Transit` location usage exists as an enum value but nothing creates transit locations; negative stock defaults to `Block` per company (`Warn` allows it); a desktop company gets a fresh `Guid` at creation, so desktop and cloud company ids differ; the desktop database is the bundled Postgres 16; backups are `pg_dump` and a restore swaps the whole database.
- PAKO conventions: one EF migration per day, announced; localization additive EN and SQ; money math never in the browser; records with no defaulted non-nullable structs.
- Production gate: the new cloud endpoints are a hosted change; deploying them is Erion's call.

## 4. Stock ownership model

Rules:

1. **One home per warehouse.** A home is a desktop main PC (one PAKO install, paired with the cloud company) or the cloud itself. The cloud keeps the table warehouse to home. Only the home posts documents that change that warehouse's stock.
2. **Replicate movements, not quantities.** Each stock move posted at a home becomes an event in the home's outbox, in the same transaction. Events carry a unique id and a per-home sequence number inside a *home epoch*. The receiver applies them in order and ignores repeats.
3. **Transfers between homes are two halves**: out at the sender (stock leaves into transit), in at the receiver (stock arrives from transit). Nobody edits another home's stock. The cloud may *request* a transfer; the home that ships approves it.
4. **Shared stock is allocated, not shared.** Each place that sells has its own warehouse, filled by transfer (central to web, central to store). Two places never sell from one pool at the same time.
5. **Negative stock is allowed at homes and flagged.** Homes run `NegativeStock = Warn`; a sale is never refused because of a stale view. The cloud lists negative positions.
6. **Master data belongs to the cloud** (items, price lists, tax setup, warehouses and their homes). Homes pull it, versioned. A paired home does not edit it locally.
7. **Frequency.** Events are pushed as soon as there is a connection, with a 1-minute tick as fallback; master data is pulled every 5 minutes and at shift open; a nightly checkpoint compares per-item totals. Differences are flagged to a person, never corrected silently.
8. **Coupons ride the same queue.** Every fiscal coupon issued on a home is copied to the cloud with its signature and its ATK status. This is an escrow-lite copy, not a cloud SEF: the cloud never signs or sends to ATK.

Cases:

| Case | How it works |
|---|---|
| One store, several tills | One home (the main PC). Till PCs sell through it on the LAN; there is no per-till sync. Sef.Local runs on the main PC, each till its own register. |
| Several stores | One home per store main PC, each with its own warehouses. The cloud shows all stores side by side from the mirror. |
| Central warehouse feeding stores | The central warehouse is homed in the cloud (or at a warehouse PC, which is just another home). Central to store = transfer out half at central, in half at the store. |
| Web or cloud-side orders | Sold from a cloud-homed web warehouse, filled by allocation transfers. A web order that must leave a store's shelf becomes a transfer request to that store (Plan 5) or a store-side delivery (later). |
| Store offline for hours | Sells on, fiscalizes locally, queues events and coupons; the cloud marks the home stale (last seen, pending age) and drains the queue when the link returns. |
| Fiscal coupons | Issued and sent to ATK by Sef.Local on the main PC; PAKO desktop keeps its `fiscal_documents`; a copy and its status go up the queue into a separate cloud table. |
| Restored backup on a home | The home opens a new epoch with a snapshot; the cloud rebases that home's mirror to it and lists what changed (section 7). |

## 5. Data model and protocols

### 5.1 Tables (one PAKO schema on both sides; each side uses its half)

Cloud: `sync_homes` (company, name, last seen, last heartbeat status, offline threshold), `sync_home_credentials` (token hash, revoked), `sync_pairing_codes` (hash, expiry, single use), `warehouse_homes` (warehouse to home; absent = cloud), `sync_home_epochs` (home, epoch id, opened, closed, applied-through sequence, close reason), `sync_received_events` (home, epoch, sequence, event id, kind, payload hash, received, applied), `mirror_stock_moves`, `mirror_stock_balances` (home, warehouse, item, lot, quantity), `mirror_fiscal_coupons`, `sync_discrepancies`, `home_transfers` and `home_transfer_lines`, `sync_master_changes` (change feed).

Desktop: `sync_link` (single row: home id, cloud company id, local company id, cloud URL, current epoch, next sequence, master cursor), `sync_outbox` (local identity, event id, kind, payload, epoch, sequence, acked, superseded, attempts, last error), `sync_id_map` (kind, local id, cloud id), `sync_epoch_witness` lives **outside** the database (section 7).

### 5.2 Mirror decision

The cloud mirror is **separate tables**, not the cloud company's own stock documents. Reasons: posting a mirrored document through `StockService` would book journal entries and average cost in the cloud ledger for goods the desktop already booked, and back-dated replay would rewrite cost fields there; avoiding that means changing posting logic, which is off limits. Mirror rows carry quantity only (cost fields move on replay, so they are not replicated). The price: cloud stock views and reports that read `stock_moves`/`stock_balances` do not see homed warehouses; Plan 5 adds a "network stock" view and a combined levels endpoint that union cloud-homed balances with the mirror. Valuation of a home's stock stays in that home's reports.

### 5.3 Event capture and sequencing

- Capture runs in `PakoDbContext.SaveChanges` next to the existing audit capture: every added `StockMove` (and its `StockMoveLot` rows) for a warehouse homed here becomes part of one `StockPosted` event per source document; every added `FiscalDocument` becomes `CouponIssued`; every ATK status change on one becomes `CouponStatus`. Outbox rows commit or roll back with the document.
- The sequence is assigned **by the uploader, not at capture**: one worker per home, under a Postgres advisory lock, takes committed unsequenced rows oldest first, assigns `(epoch, next sequence)` and commits that before sending. Concurrent sales commit in any order; sequence numbers are still gapless and stable across retries. Quantity events commute, so a row that committed late simply gets a later number.
- `Checkpoint` events (nightly) carry per warehouse, item and lot totals computed under the same lock, so they describe exactly "everything up to sequence N".

### 5.4 Upload, ack and gaps

`POST api/sync/events` with a batch of up to 200 events for one home and epoch, oldest first. The cloud, per event: sequence = applied + 1 applies (mirror move, balance, coupon upsert) and records it, in one transaction per batch; sequence already applied with the same event id is a repeat and is acked; same sequence with a different event id is `SequenceConflict` (rollback evidence, section 7); a sequence beyond applied + 1 is a `Gap` answer naming the expected sequence, and the desktop rewinds to it. The answer is `appliedThrough`; the desktop marks rows up to it acked. Backoff on failure: 5 s, 30 s, 2 min, 10 min, then every 10 min; the 1-minute tick resumes after any success. Acked rows are kept 90 days.

### 5.5 Master data pull

`GET api/sync/master?cursor=` returns changed items, price lists, taxes and warehouses (with their home) since the cursor, plus this home's inbox (transfer requests, inbound transfer halves). The feed serves only changes older than the oldest open transaction, so a cursor never skips. Accounts and tax definitions are referenced by code, items and warehouses by cloud id; local ids map through `sync_id_map`. Applied idempotently by version. A pulled item whose account code is missing locally is held and listed, not half-applied.

### 5.6 Transfers between homes

`home_transfers` state machine: Requested (cloud or home) then Approved (by the sending home) then Shipped (out half posted, event up) then Received (in half posted at the receiver, event up), or Cancelled before shipping. The cloud shows in-transit quantity per transfer from the two halves. Receiving a different quantity records the difference on the transfer and as a discrepancy. **Blocker:** the stock module has no document type that moves stock out of one database's books into another's (no transit locations, no inter-home clearing account). Plan 5 builds the protocol and states against an interface; the two posting halves need the stock owner's types (Plan 5 names the contract asked for).

### 5.7 Heartbeat and alerts

Every tick the desktop sends a heartbeat: its clock, unsent event count and oldest age, and Sef.Local's outbox status (pending, past 24 h, past 36 h, overdue, rejected; Plan 4 Task 5). The cloud stores last seen and the status, flags a home offline after N hours (default 6, per home), clock skew over 5 minutes, unsent events older than 1 hour and any coupon band above zero. The desktop shows its own sync status (last ack, unsent count and age) beside the till's fiscal status.

## 6. What the cloud ERP shows and may not do

Shows: per home last seen, staleness, unsent counts and fiscal bands; network stock (cloud-homed plus mirror) by warehouse and item with "as of" per home; negative positions; moves of a home's warehouse from the mirror; coupons copied from homes with status; discrepancies with acknowledge; transfers and in-transit.

May not: post any document that moves stock in a warehouse homed elsewhere (a guard in the same `SaveChanges` capture refuses any `StockMove` on a foreign-homed location, on both sides); edit a home's quantities; sign, number or send coupons; correct a discrepancy by itself. It may create transfer *requests*.

## 7. Failure modes

| Failure | Handling |
|---|---|
| Duplicate delivery (ack lost, retry) | Same `(home, epoch, sequence)` and event id: acked, not applied. Mirror moves are also unique by move id. |
| Gap in sequence | Cloud answers `Gap` with the expected sequence; desktop rewinds. If the desktop no longer holds it (pruned), it opens a new epoch. |
| Kill mid-upload | Sequence assigned and committed before sending; the retry carries the same numbers. |
| Clock skew | Ordering never uses clocks. Event times are for display; skew from heartbeats is flagged. Business dates are the documents' own dates. |
| Restored backup | See below. |
| Cloud down | Desktop queues; nothing on the shop floor waits on the cloud. |
| Credential revoked or lost | Uploads answer 401 `HomeRevoked`; the desktop shows "pair again"; the queue waits; re-pairing opens a new epoch. |
| Home PC lost | Events and coupons not yet uploaded are lost with it (window shown as pending age); coupons are also in Sef.Local's ATK sends. A replacement PC is a new pairing of the same home id by an admin, new epoch with snapshot. |

**Home epochs after a restore.** A restore swaps the whole desktop database (`apps/desktop/src/backup.ts:315`), so the outbox, sequence and epoch roll back with it. Three layers:

1. *Witness outside the database.* After each sequence assignment the API rewrites `sync-epoch.json` in the data directory (not part of any backup): epoch id and highest assigned sequence, written with flush. At startup, and after the Electron restore flow, the API compares: different epoch, lower high-water mark, or witness missing while the database has assigned sequences all mean "this database was rolled back or moved", and the home opens a new epoch before uploading anything.
2. *Content check on the cloud.* `(home, epoch, sequence)` already applied with a different event id is `SequenceConflict`: the cloud refuses the batch and flags the home; the desktop opens a new epoch. This catches a restore the witness missed (witness file deleted, database copied to another PC).
3. *New epoch = rebase.* Under the home lock: new epoch id, sequence restarts at 1, event 1 is a `Rebase` snapshot of every homed warehouse, item and lot quantity; unacked stock events from before are marked superseded (their effect is inside the snapshot); unacked coupon events are carried into the new epoch (coupons are idempotent by register and coupon id). The cloud closes the old epoch at its applied sequence, sets that home's mirror balances to the snapshot, and records the per-item differences as `RestoreRebase` discrepancies for a person to acknowledge. A coupon the cloud holds that the home no longer has is listed as `CouponMissingOnHome`: Sef.Local's own store is never rolled back (Plan 4 Decision 5), so this should not happen and is worth a look when it does. (Plan 5 note, 2026-12-08: the `Rebase` payload carries no coupon list, so Plan 5 reserves the `CouponMissingOnHome` kind but produces it nowhere; deferred and listed in the runbook.)

## 8. Security

- Pairing: a cloud admin creates a home and gets a one-time code (10 minutes, single use, hashed). A desktop admin enters the cloud URL and code in desktop settings. The cloud returns a home token `pkh_<32 hex>_<43 base64url>` (same shape rules as the SEF token), stored on the cloud as SHA-256 hash, compared in constant time.
- The desktop keeps the token sealed with Electron `safeStorage` in `sync-secrets.json` beside `sef-secrets.json`, passed to the API in its child environment, never in the database, so never in a backup. A backup carried to another PC cannot upload as that home.
- Scope: a token can push only for its home's epochs and warehouses, pull only its company's master data and its own inbox. It is not a user session and reaches only `api/sync/*`.
- Revocation: admin revokes on the Homes page; the next call answers 401. Re-pair issues a new token and revokes the old one.
- Cloud URL must be https outside Development.

## 9. What happens to the Station and the escrow hub

The PAKO Station (base phase 6) is dropped. Sef.Cloud stays in the repo as the reference host of the conformance suite (Plan 4 Task 4), not deployed, not filed. The escrow hub (base phase 7) is replaced by the coupon leg of this queue into `mirror_fiscal_coupons`; reconciliation of coupons with ATK stays inside Sef.Local (base 5.5). Remote mode, `Sef:AllowRemote`, `sef_credentials` and shadow mode stay dormant; Plan 5 does not touch them.

## 10. Honest limits

- No offline web till and no web till fiscalization at all. A web customer who sells over the counter needs the desktop on a Windows PC.
- Phones and tablets get no fiscalization; at most they can be LAN tills of a main PC if they run the till in a browser on the shop network, which is not in scope here.
- The cloud's stock view is as fresh as the least recently seen home; every view says "as of".
- Cloud ledger does not include homed stock value or desktop sales; accountants work in each desktop's books (or a later consolidation).
- Inter-home transfers wait on two stock document types from the stock module's owner.
- A home that is offline when the PC dies loses its unsent events (coupons were still sent to ATK if the PC had a connection at any time before).

## 11. Decisions made by Claude (Erion to check)

1. Mirror in separate quantity-only tables, not mirrored stock documents in the cloud ledger (5.2).
2. Sequence assigned at upload by a single worker, not at capture; gapless without a hot counter on every sale (5.3).
3. Restore safety by an epoch witness outside the database plus a cloud content check, ending in a snapshot rebase listed for a person (7).
4. Home credential: pairing code then a sealed per-home token outside the database; revocable; re-pair means new epoch (8).
5. Capture and the "foreign home" guard live in `PakoDbContext.SaveChanges` beside the audit capture, the only additive choke point all postings pass through.
6. Homes run `NegativeStock = Warn`, set at pairing through the existing settings endpoint.
7. Master data from the cloud by change feed; accounts and taxes by code; a paired home refuses local edits to items, price lists and taxes (409, additive filter).
8. Defaults: offline flag 6 h, push tick 1 min, master pull 5 min, nightly checkpoint 02:00 local, acked events kept 90 days.

## 12. Open items

- Stock owner: two document types for inter-home halves (out to transit with an inter-home clearing account, in from transit), and whether transit locations become real. Without them transfers between homes stay requests.
- Is the cloud company the same legal entity as each desktop company, and who files VAT for a multi-store company with several desktop ledgers? (Accounting firm.) Ledger consolidation is out of scope until answered.
- Existing desktop installs with their own items: pairing matches items by code; unmatched local items block their events until mapped. Erion to confirm that is acceptable for the pilot.
- Web orders filled from a store shelf: transfer request now; store-side delivery later?
- ATK: confirm the Desktop Windows entry with Sef.Local inside the installer (Plan 4 E5) and that a cloud copy of coupons needs no notification.
- Untracked desktop design doc: "no sync" and "no LAN mode" non-goals are reversed.
