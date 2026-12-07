# SEF separation: design

Status: draft for approval, 2026-12-07. Author: Claude with Erion Avdiu. Supersedes the recommendation in `docs/ATK_SEF_ARCHITECTURE_OPTIONS.md` section 4 where they differ (that paper's options A to E and its requirement table R1 to R6 and questions Q1 to Q6 are still the reference for ATK requirements).

All person-week (pw) figures are Claude's estimates for one developer who knows the repo. They have not been validated.

## 1. Intent

PAKO's fiscal code (signing coupons, numbering them, sending them to ATK) is today part of the PAKO API (`PosService.cs`, `Services/Fiscal`, `AtkCouponRetryJob`). ATK told Erion that the SEF should be "its own thing": the SEF is the only part ATK certifies, and everything else in PAKO is outside that certification.

Two further requirements shape the design:

1. **No sale is ever lost.** Whatever fails (ATK's API, the till's internet, PAKO, the SEF host, the till machine), the till keeps issuing valid fiscal coupons, and every coupon reaches ATK within 48 hours (AI MF 01/2026 Neni 32.3, 44). This holds in every form PAKO is offered in.
2. **Cloud and Desktop both ship**, each as its own ATK certification entry.

## 2. Goals, non-goals, anti-goals

Goals
- The SEF is a separate product: own repo, own versioning, own database and DB role, own deployables, own ApplicationId (if ATK allows; see open items), own certification package.
- PAKO is a client of the SEF over a versioned HTTP contract.
- Every till has an issuing SEF on its own machine (the Local form) so that issuing never depends on the till reaching our servers or ATK.
- A cloud SEF (the Cloud form) acts as escrow copy, reconciliation hub and monitor, and issues for devices that cannot run an agent (online only, stated explicitly).
- Reconciliation inside the SEF: every issued coupon is matched with an ATK acceptance or sits in an explicit exception state; sequences are gapless; PAKO orders and SEF coupons agree one to one.
- Two ATK entries: Cloud and Desktop Windows (the register issues one entry per platform type; see section 5).

Non-goals
- The SEF does not price orders, own items, tax setup or the ledger. PAKO sends a fully priced order; the SEF validates structure, totals and tax letters.
- No browser-side signing (option B in the decision paper) and no second pricing engine in JS or WASM.
- Mobile (`apps/mobile`) is out of scope.
- No KMS or HSM in this design. The key store is an interface so one can be added later; buying one is a spend decision for Erion.
- The legacy PEF hardware printer code in `fiscal-bridge/` is out of scope.

Anti-goals (failure even if it technically works)
- A coupon printed on a receipt that is not durably stored.
- A coupon sent twice, or a sale fiscalized twice.
- A cloud-only SEF certified as meeting the offline rules while tills depend on reaching it.
- A change to how fiscal data is generated, stored or transmitted that ships without Art. 7(4) notification being considered.

## 3. Constraints

- ATK rules: Neni 32.3, 34.2, 39.3, 44; Conditions Art. 7(4); spec 26.12, 28.6; signature ECDSA P-256 over base64(protobuf), SHA-256; per-POS certificate through `/ca/verify` and `/ca/signcsr`. See the decision paper section 2 for the full list and their status.
- "Key must never leave the machine it was generated on" (ATK sample readmes): the Local form's key never leaves the machine; the Cloud form's key stays in the SEF's own store.
- PAKO conventions (`CLAUDE.md`): money math lives in the domain and never in a controller or the browser; localization is additive (EN and SQ); one EF migration per day, announced; posted ledger entries and `fiscal_documents` signed fields are immutable.
- Existing fiscal protections must survive the move: `FiscalKeyProtector` (AES-256-GCM, register id as AAD), the `trg_fiscal_documents_write_once` trigger, the hash-chained audit trail, strict production configuration (`PAKO_FISCAL_KEY`, `ATK_APPLICATION_ID`, https non-test `ATK_BASE_URL`).
- The app DB role must not own the tables (`docs/ATK_CERTIFICATION_AUDIT.md` section 18).
- Tests run on real Postgres. There is no `.sln` in PAKO's `backend/` as far as `CLAUDE.md` says, although `backend/Pako.slnx` exists (the SEF repo is free to choose).

## 4. Approaches considered

For how to separate the SEF:

1. **Split inside the PAKO repo, then lift out.** Extract the core, add a `Pako.Sef.Api` project, cut PAKO over, then `git mv` into its own repo. Lowest-risk ordering, tests stay in one solution during the move.
2. **New repo and service from day one.** Cleaner immediately, but copies the library and tests, splits the generated client across two repos and cuts over the most sensitive code in one step.
3. **Library plus hardened module in the main API.** Cheapest, but the main API still holds the keys and ships on every ERP release: not "its own thing". Rejected.

Erion chose "own repo". The plan here is approach 1's *ordering* (extract and cut over inside the PAKO repo first, with the existing tests as the safety net) with approach 2's *end state* (the SEF in its own repo before certification filing). The repo is created from `Pako.Fiscal.Xk` plus the extracted core with history preserved.

For how offline works:

- **X1. Desktop edition only.** Rejected as the sole answer: web customers on a hosted till would lose sales when their internet drops, which breaks the "any form" requirement.
- **X2. Local station for web customers** (this design, chosen by Erion 2026-12-07).
- **X3. Signing in the browser.** Rejected: second pricing engine with byte parity, key in the browser, breaks the money-math rule.

## 5. Architecture

### 5.1 One core, two hosts

```
sef repo (own versioning, own CI, own certification)
 Sef.Core:  coupon builder · signer · numbering · coupon ledger
            outbox/sender · reconciler · IKeyStore · clock check
 Sef.Cloud: ASP.NET host, Postgres, multi-tenant, key store = AES-GCM master key
 Sef.Local: agent, SQLite, one business, key sealed by DPAPI / Electron safeStorage
 Same HTTP contract /v1 on both hosts.
```

`Pako.Fiscal.Xk` (coupon builder, signer, PKI, ATK client; only dependency Google.Protobuf) becomes the base of `Sef.Core`. The order-to-coupon mapping, numbering and send/retry orchestration currently in `PosService.cs` (about 1,700 lines) is extracted into it.

### 5.2 Local-first issuing

Every till has a Sef.Local on its own machine. The desktop edition embeds it. Web customers install the PAKO Station: Sef.Local plus PAKO's pricing as a .NET library (same binary as the server, so no second pricing engine), plus a catalogue and price cache.

```
online:   web till ─▶ PAKO cloud API ─▶ (prices) ─▶ station Sef.Local ─▶ coupon
offline:  web till ─▶ station (localhost/LAN) ─▶ prices + Sef.Local ─▶ coupon + QR
afterwards: Sef.Local ─▶ ATK (direct)   and   ─▶ Sef.Cloud (escrow copy) ─▶ PAKO sync
```

Sef.Cloud issues directly only for registers that cannot run an agent (phone, tablet). These are online-only, and the product and the certification documents say so.

Each station and each cloud register is a separate register: its own POS number, ATK certificate and key. Coupon ids already encode branch, POS and sequence (`PosService.CouponIdFor`), so registers never collide.

### 5.3 Contract (v1)

- `POST /v1/coupons`: idempotency key (order id + kind), register id, fully priced payload (lines, tax letters, ATK category codes, discounts, payments, operator). Returns signed coupon, QR, coupon id, daily number, status.
- Cancel and Return reference the original coupon id.
- `GET /v1/coupons/{id}`, `GET /v1/registers`, `GET /v1/reconciliation?register=&day=`.
- Register onboarding endpoints (NUI verify, CSR, certificate) move into the SEF.
- Semver; consumer contract tests in both repos; the generated PAKO client is regenerated in the commit that changes the contract.

### 5.4 Guarantees

1. **Durable before printed.** The coupon row is committed (WAL, fsync) before the receipt prints or the sale call returns.
2. **At-least-once sending** by an outbox with exponential backoff, oldest first, one lock per register. Sending never depends on PAKO being up.
3. **No duplicate issue.** Idempotency key on `POST /v1/coupons`. **Whether ATK accepts a repeated send of the same coupon is not known**; to be tested against ATK's test environment before relying on it (open item).
4. **Second copy.** Stations replicate coupons to Sef.Cloud whenever online. A lost disk loses only coupons since the last replication. The till shows pending count and age; an alert fires when a station has been offline or unreplicated beyond a threshold.
5. **Deadline watchdog.** Alerts at 24 h and 36 h, an Overdue state at 48 h, and a documented workflow for Neni 44.5 (notify ATK) and 44.6 (submit by the 10th of the next month).
6. **Rejected coupons** (ATK 4xx) go to a human queue with an alert. Never retried forever, never dropped.
7. **Cloud concurrency.** The Sef.Cloud outbox is a Postgres table claimed with `FOR UPDATE SKIP LOCKED`, so several instances cannot double-send. Numbering is allocated under a lock, which replaces today's max+1 with no lock (`NextCouponIdAsync`, `DailyNumberAsync`).
8. **Clock.** Drift check against ATK's time (`AtkClockDrift` today), server clock for cloud-signed coupons, and the existing bound that a till-signed coupon may not be more than 5 minutes ahead.

### 5.5 Reconciliation

State machine per coupon: Issued, Pending, Sent, then Accepted or Rejected, plus Overdue. Four checks run on a schedule and on demand:

- **Transmission:** every issued coupon has an ATK transaction number or an explained state.
- **Sequence:** ids per register are gapless; gaps are flagged.
- **SEF to PAKO:** a per-register per-day summary (count, totals, hash) is compared with PAKO's orders. Orders without coupons and coupons without orders (for example a save that failed after sending) are listed.
- **Deadline:** see 5.4 item 5.

Whether ATK offers an API to query what it holds is **not known**; the transmission check works from ATK's responses only until that is confirmed.

### 5.6 Key custody

`IKeyStore` interface. Cloud: AES-256-GCM with the master key held outside the database (the current `FiscalKeyProtector` scheme, moved into the SEF, with an escrow procedure written down). Local: DPAPI or Electron `safeStorage`. Keys are never exported or returned. A restored backup does not carry the local key; restore means re-onboard that register, and unsent coupons are protected by the cloud escrow copy (5.4 item 4).

### 5.7 PAKO side

The order and an outbox row commit together. The call to the SEF carries the idempotency key. If the cloud SEF is unreachable the cloud-issued till refuses the sale with a clear message; a till with a station never hits this because the station is local. Orders created offline reach PAKO later; stock, shifts and cash sessions must accept late arrivals (`CreatedOffline` exists today but the SEF path blocks it; `Till.tsx:2253` disables Pay when `sefOffline`).

### 5.9 Flows

Flow 1: sale while online (web till with a Station; the Desktop form is the same minus the cloud legs).

```
Till (web)      PAKO cloud       Station Sef.Local        ATK        Sef.Cloud
   | order          |                    |                  |            |
   |--------------->| price              |                  |            |
   |                |------ priced order, idempotency key -->|            |
   |                |                    | allocate id (lock)            |
   |                |                    | sign with local key           |
   |                |                    | COMMIT coupon (fsync)         |
   |                |<----- coupon + QR -|                  |            |
   |<-- print ------|                    |                  |            |
   |                |                    |== outbox ===========> send    |
   |                |                    |<=========== accepted/txn no   |
   |                |                    |== replicate copy ============>|
```

Flow 2: sale while the till has no internet (the case ATK's offline rules are about).

```
Till (web or desktop)        Station / Desktop Sef.Local               ATK
   | order (localhost/LAN)            |                                  X  unreachable
   |--------------------------------->| price with local pricing + cache
   |                                  | allocate id (lock), sign (machine key)
   |                                  | COMMIT coupon (fsync)  state=Pending, SendBy=+48h
   |<-- coupon + QR + "OFFLINE" mark -|
   | print immediately                |
   |                                  | outbox retries with backoff (silent)
```

Flow 3: reconnect, delivery and reconciliation.

```
Sef.Local                    ATK                Sef.Cloud                PAKO cloud
   | drain oldest first        |                     |                        |
   |-------- coupon 1 -------->|                     |                        |
   |<------ accepted, txn no --| state=Accepted      |                        |
   |-------- coupon 2 -------->|                     |                        |
   |<------ 4xx rejected ------| state=Rejected -> human queue + alert        |
   |------- replicate all coupons (escrow copy) --->|                        |
   |                           |                     |<-- daily summary ------|
   |                           |                     |   count/totals/hash    |
   |                           |                     |-- compare, list gaps,  |
   |                           |                     |   orphans, overdue ----|
   | watchdog: 24h / 36h alerts, 48h = Overdue -> operator workflow (44.5, 44.6)
```

Flow 4: ATK down, till and station fine. Same as Flow 2 from "COMMIT" onwards: the sale is complete and printed; the outbox keeps retrying. Nothing waits on ATK.

Flow 5: machine lost with unsent coupons. Coupons already replicated to Sef.Cloud are recovered from the escrow copy and sent by the cloud on that register's behalf only if ATK's rules allow sending a coupon signed with a register the cloud does not hold the key for (it does not need the key: the coupon is already signed). Coupons issued after the last replication are lost with the disk; this window is why the till shows pending age and why replication runs whenever online.

### 5.10 Offline edge cases (Claude's proposals)

Realism note: outages are usually minutes to a few hours, and prices are changed in the back office while the till is online. Only the cases below get explicit handling; anything not listed behaves sensibly by default and is corrected on sync. Do not build extra features for rare cases.

Principle: while offline, the Station sells from its last snapshot of PAKO data. The coupon records exactly what the customer was charged, and that is final. PAKO never reprices or rejects a fiscalized order; differences between the snapshot and PAKO's current data are reported, not corrected.

| Case | Proposal |
|---|---|
| Price or product changes in PAKO while a Station is offline | The Station keeps selling at snapshot prices. Each offline order stores the snapshot version it used. On sync PAKO imports the order as sold (no repricing) and lists "sold at old price" variances in an exception report. |
| Snapshot content and freshness | Versioned snapshot of everything the pricing needs (items, tax setup, price lists, programs, customer prices, staff PINs). Refreshed whenever online, and a change pushes a new version. The till shows the snapshot age while offline. After 24 hours offline the till shows a warning. It does not block selling, because ATK expects issuing to continue; the real limit is the 48-hour send deadline. |
| Tax rate or letter changes | The snapshot carries effective dates. Tax letters are hard-coded today (8% and 18%, `TaxLetters`); a rate change is a SEF release, so the Station checks its SEF version against the snapshot's required version and refuses to sell if it is older. |
| New item created online, not yet on the Station | It cannot be sold offline until the snapshot arrives. No free-text or open-price items offline. |
| Stock | Offline sales may drive stock negative; PAKO reconciles on sync and flags it. |
| Capped promotions, loyalty redemption, gift cards, vouchers, on-account tenders | They need server balances. Disabled offline (decided by Erion 2026-12-07). |
| Return or cancel of a sale made on another machine | A return needs the original coupon id. Offline it is allowed only for coupons the Station holds or whose id is read from the receipt QR; otherwise it waits for the cloud. |
| Wrong clock while offline | The clock-drift check needs ATK. Offline, the Station refuses to sign if the clock moved backwards relative to the last coupon or jumped beyond a set bound, and shows why. |
| Station and PAKO version skew | The snapshot has a schema version; a mismatch blocks selling until the Station updates. |
| Operator login and permissions | PIN hashes and role flags are part of the snapshot. |

### 5.8 Governance of a certified product

- Fiscal-surface paths in the SEF repo are CODEOWNERS-protected; a CI check flags any change to generation, storage or transmission code as a prompt to consider Art. 7(4) notification.
- Release tags per certified version per entry (Cloud, Desktop Windows).
- Metrics and alerts: oldest pending coupon age, rejected count, clock drift, certificate expiry.

## 6. Certification scope

ATK's public register (`https://apps.atk-ks.org/sefaplikimi/PublicSEF`, read 2026-12-06) lists 45 certified entries, 1 Jul to 2 Dec 2026. Findings that bear on this design (names only; the Details pages carry no architecture data, so product nature is inferred from names):

- Both models are certified: full ERP or accounting suites (ProData Finance +, KUBIT, LOGMICRO ERP, FINABIT, KIT FIN, Expert, TREFIN, Probooks) and apparently thin components (Rikont FiscalListener, SEF Connect, SEF InfoKON, BeProg Sef, NovaSEF, Kuleta SEF). No document found requires a SEF to be separate from its host.
- Only one entry is type Cloud: "Bills Cloud / Hibrid" (BNT Technologies, 19.10.2026, entry 35). One is "Web on-premise" (KIT FIN). The other 43 are Desktop Windows, macOS or mobile. Direct competitors KUBIT, FINABIT and ProData Finance + are all Desktop Windows.
- Vendors with several forms hold one entry per platform, each with its own SEF number (easyPos, Ledgeron FiskPro, Zen365, Kuleta). This design assumes PAKO files two entries (Cloud, Desktop Windows) from one code base.
- ATK itself told Erion the SEF should be "its own thing"; the exact meaning is not known (open item).

The application package in `docs/atk-application/` (documents 01 to 05, the form data in 04, the internal open-items file) describes PAKO as one hosted product. It is regenerated for the SEF as the certified product, once per entry, as the last phase. ATK's form allows at most 5 files, PDF, DOCX or XLSX, under 5 MB each. The business registration certificate, legal name, address, contact details, SEF version and the signature are Erion's to supply.

## 7. Phases

Estimates in pw, Claude's, unvalidated. Total about 19 to 30 pw.

0. **Questions and spikes (about 1 week, no production).**
   - Draft the questions to ATK (Erion sends them, commitment gate) and to BNT. Pull BNT's contact from the register.
   - Read ATK's "Conditions and procedures for application, certification and maintenance of EFS" (29 May 2026), which Claude has not read.
   - Spike: browser to localhost and LAN from an https page in Chrome, Edge and Safari (local-network access prompts, mixed content). The whole web-offline path depends on it.
   - Test against ATK's test environment whether a repeated send of the same coupon is accepted.
1. **Harden in place (1 to 2 pw).** Retry-job lock, coupon-id and daily-number races, Overdue status and alert, certificate expiry check on the server path, citizen-coupon retry, receipt gaps (Neni 7.2.8, 12, 14, 18), written escrow procedure for `PAKO_FISCAL_KEY`. Pin current coupon bytes with parity tests first.
2. **Extract the core (2 to 3 pw).** From `PosService` into a host-free library beside `Pako.Fiscal.Xk`.
3. **Create the SEF repo (2 to 3 pw).** History kept. Own DB role and schema, contract v1, idempotency, write-once store, audit chain, clock check, CI, CODEOWNERS.
4. **Cut PAKO over (1 to 2 pw).** Typed client; fiscal tables and `PAKO_FISCAL_KEY` leave the main API; run the full existing suite against the service. Run the SEF in shadow mode in Training first and compare coupon bytes with the in-process path before switching.
5. **Sef.Local and desktop wiring (3 to 5 pw).** Per-machine key sealed by `safeStorage`, `ATK_*` config (today `apps/desktop/src/api.ts` passes none and onboarding returns 503), supervisor starts the agent, automatic sending (reverses the desktop design doc's "submit manually"), backup and restore interplay, clean Windows VM test.
6. **PAKO Station (8 to 12 pw).** Agent bundling Sef.Local and the server pricing library, catalogue and price cache, web till fallback to localhost or LAN, offline order reconciliation into PAKO (stock, shifts, cash sessions), signed Windows installer.
7. **Escrow replication and reconciliation hub (2 to 3 pw).** Station to Sef.Cloud replication, the four reconciliation checks, alerts, till pending-age display.
8. **Chaos and soak tests (1 to 2 pw).** One invariant: every issued coupon ends Accepted or in an explicit exception state. Scenarios: kill mid-issue, power loss, ATK 500 and timeouts, 48-hour simulated ATK outage, restore from backup, two cloud instances.
9. **Migration (under 1 pw).** No live customers (pilot only). Re-onboard the pilot registers under the SEF; keep or archive pilot `fiscal_documents`. Touches production data: explicit go from Erion first.
10. **Certification package (1 to 2 pw).** Documents 01 to 05 for the SEF as the certified product, once per entry. File the Cloud entry only once the station exists, so no certified form lacks the offline behaviour.

Build order for risk: phases 1 to 4, then 5 and 6 (the hard, risky part), then 7 and 8, with 9 and 10 last. Do not file with ATK before phase 4 is done.

## 8. Decisions made by Claude (Erion to check)

- SQLite for the Local store, so the SEF does not depend on PAKO's Postgres.
- A synchronous call at sale time with outbox-backed retries behind it.
- Reconciliation lives in the SEF; PAKO is the comparing client.
- The SEF validates but does not price.
- The station bundles PAKO pricing as a library built from `Pako.Domain`; the SEF repo does not depend on PAKO.
- Two ATK entries, Cloud and Desktop Windows.

Calls added after the builder check (Claude's, Erion to check):

- **Firm versus conditional.** Phases 0 to 5, the Station (6), escrow replication (7) and the chaos tests (8) are firm. Whether Sef.Cloud issues coupons itself (phone and tablet tills, online only) is conditional on ATK's answer on server-held keys and on offline testing of a Cloud entry. If ATK says no, Sef.Cloud shrinks to escrow, reconciliation and monitoring, and web customers issue only through the Station. Nothing in phases 0 to 5 depends on the answer.
- **Fallback if the browser-to-localhost spike fails:** a thin Electron till shell that loads the hosted web till and talks to the embedded Station. The desktop edition already has a till mode (`apps/desktop/src/tillMode.ts`), so this reuses existing machinery and avoids browser restrictions. A native client is not planned.
- **Live ATK tests are a gate before phase 2.** Run `FiscalAtkLiveTests` (DER versus P1363, the three VerifyTests) against ATK's test environment before pinning bytes with parity tests, so parity does not freeze a bug.
- **Authentication on `/v1`.** PAKO authenticates with a service credential scoped per tenant. A Station authenticates with a credential bound to its register, issued at onboarding. Tenant id is on every SEF row. Other ERPs as customers is a non-goal.
- **Registers per machine.** ATK requires each installation to be registered separately (Conditions Art. 7(4), decision paper R5), so one register per Station is not optional. Onboarding is a wizard in PAKO's register management and needs the cloud and ATK online once. A dead machine is replaced by onboarding a new register; the old register stays for history and its unsent coupons are recovered from the cloud escrow copy.
- **Station price cache** holds everything the server pricing needs (items, tax setup, price lists, programs and discounts, customer prices, stock rules), refreshed whenever online. How stale is allowed is a policy the builder sets with Erion. A coupon the SEF has issued is final: PAKO never rejects or alters a fiscalized order; corrections go through Cancel or Return.
- **Overdue workflow (Neni 44.5, 44.6)** is an operator screen listing overdue and rejected coupons with an export of the unsent list, plus alerts. The export format ATK expects for the 10th-of-month submission is not known and is an open question for ATK.

## 9. Open items

Answered by Erion 2026-12-07: no live customers yet, pilot only. So phase 9 is a small step (re-onboard pilot registers under the SEF, keep or archive pilot `fiscal_documents` for reference), with no cutover window and no requirement that coupon ids stay gapless across the switch. Pilot registers must not be treated as production history by ATK's rules; confirm with the pilot customers that their coupons were not sent to ATK's production host.

For ATK (Erion sends; also in decision paper section 5):
- Is the Cloud entry tested for offline issuance, and how?
- Is a server-held key acceptable for a Cloud SEF under Neni 34.2, or is an HSM or KMS needed?
- May one developer hold one ApplicationId across two entries? Does an ERP release that does not change fiscal generation, storage or transmission require Art. 7(4) notification?
- What exactly does "its own thing" require: separate repo, separate ApplicationId, separate deployment, or only separate certification?
- Does ATK expose any API to query received coupons, and is a repeated send of the same coupon idempotent?

For the builder, to decide during planning: the exact HTTP contract schema; the Station's update mechanism; how orders issued on a station are attributed to the cloud register in reports; how long a station may be offline before tills refuse new sales (a policy choice, not an ATK rule as far as known).

Not claimed, still open from the application's internal file: audit-log encryption (spec 25.5.3), certificate chain validation without `ATK_CA_ROOT_PEM`, the DER vs P1363 live tests (`FiscalAtkLiveTests`, gated by `ATK_LIVE_TEST=true`) whether they were run, hosting facts (instance count, TLS, backups, time sync, DB roles).
