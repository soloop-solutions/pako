# ATK SEF: architecture options

> **Note (2026-12-07, branch `feat/sef-separation`):** this is a dated decision paper, written 2026-12-03 on another branch. Parts are stale on this branch: coupon numbering is now locked, and citizen-coupon retry is intentionally not done (T01). For the current state see `CLAUDE.md` and `docs/superpowers/specs/2026-12-07-sef-separation-design.md`.

Status: decision paper, 2026-12-03, branch `feat/atk-security-hardening`. Written from code plus the facts Erion gathered; nothing here is an ATK position unless marked "ATK-stated". Estimates are rough person-weeks (pw) for one developer who knows the repo.

## 1. The decision

PAKO signs every coupon on the hosted server, with each register's key encrypted in our Postgres. That is fine online. It cannot meet the offline rules (the browser till issues no coupon and no QR until it syncs), and "server holds all keys" sits uneasily next to Neni 34.2 and ATK's "key never leaves the machine" readmes. We must choose where signing lives before we file, because Art. 7(4) obliges us to notify ATK of later changes to how fiscal data is generated, stored or transmitted: a change after certification costs a notification, and possibly a re-test, that a change before filing does not.

What the code already gives us: `Pako.Fiscal.Xk` (coupon builder, signer, PKI, ATK client; only dependency Google.Protobuf) is a host-free library, so the protocol layer is already shared. What is not shared is the order-to-coupon mapping, pricing, numbering and orchestration, which live in `PosService.cs` (1,710 lines). `POS_PLAN.md` D2 already decided "sign on the point of sale" (Station, with a WebCrypto fallback); no code exists for it.

## 2. Requirements and open questions

| # | Item | Source | Status |
|---|------|--------|--------|
| R1 | One private key per installed SEF, stored "at a high security level" | AI MF 01/2026 Neni 34.2 | ATK-stated. No HSM/KMS mandated. |
| R2 | Key "must never leave the machine it was generated on" | ATK sample readmes | ATK-stated (non-binding samples). |
| R3 | QR on the receipt even when not fiscalized; "OFFLINE" mark, numbering order kept, visible offline notice | Neni 39.3; spec 26.12, 28.6 | ATK-stated. |
| R4 | Keep issuing offline, store securely, send automatically within 48 h | Neni 32.3, 44 | ATK-stated. |
| R5 | Advance notice of changes to generation/storage/transmission; one ApplicationId per developer; each installation registered separately | Conditions Art. 7(4) | ATK-stated. |
| R6 | ECDSA P-256 over base64(protobuf), SHA-256; per-POS certificate via `/ca/verify` + `/ca/signcsr` | ATK API | ATK-stated. |
| Q1 | Is a server-held key "per installed SEF" and "high security" for a hosted product? | Neni 34.2 | Our interpretation: arguable, not confirmed. |
| Q2 | Does the certification test exercise offline issuance on the configuration we sell? | spec 26.12 | Unknown. |
| Q3 | Must a SEF be separate from its host software? | none found | Our reading: no document requires it. Certified list mixes ERPs and middleware. |
| Q4 | Does a hosted/cloud SEF need anything extra? | one "Cloud" entry exists | Unknown; we have not seen its terms. |
| Q5 | What does "it should be its own thing" mean (code separation, own ApplicationId, or isolation for change control)? | certified developers | Unknown, no reasons given. |
| Q6 | How many ApplicationIds may we hold, and does a release of the host ERP trigger Art. 7(4)? | Art. 7(4) | Unknown. |

## 3. Options

### A) Status quo plus minimal fixes (server signing)

- **Shape:** unchanged. Fix the cheap defects listed in the internal gap file: overdue status and badge, lock on `AtkCouponRetryJob`, coupon-id race (`NextCouponIdAsync` is max+1, unlocked), certificate expiry check on the server path, citizen-coupon retry, receipt gaps, written custody procedure for `PAKO_FISCAL_KEY` with escrow.
- **Offline QR:** still missing in the browser till. `Till.tsx` queues to `localStorage` and `SubmitOrderAsync` signs at sync with `ServerNow`; orders older than 48 h 5 min are refused and stay stuck while the cash was taken.
- **Key custody:** server-held, AES-256-GCM, env master key, no KMS. Story rests entirely on Q1.
- **Certification impact:** we describe hosted server signing and state the offline limit (already in docs 01/03). Risk of refusal if Q2 is yes.
- **Cost:** 2-3 pw (backend, `AtkCouponRetryJob`, `PosService`, `CouponReceipt.tsx`, docs).
- **Risks:** fails R3 on the web till; custody challenged.
- **Tell ATK:** "hosted, server signs, keys encrypted at rest; offline orders are queued on the till and fiscalized on reconnect."

### B) Per-device signer in the browser

- **Shape:** each till device generates a non-extractable WebCrypto P-256 key (IndexedDB), gets its own POS number and ATK certificate, builds and signs the coupon locally, prints QR at once. The server already has the receiving half (`fiscal != null` path in `FiscalizeAsync`).
- **Why it is the hardest option:** that server path rebuilds the coupon from the order and rejects any difference (`PosFiscalMismatch`). So the browser must reproduce `CouponBuilder` and the server's pricing byte for byte: protobuf in JS, tax-letter split, discounts, offers, rounding. Today `offlineQuote.ts` is display-only and rounds differently (float, `taxRate` from cache). Two pricing engines means drift, and a mismatch after the receipt is printed leaves a sale the server refuses. This breaks the CLAUDE.md rule "money math never in the browser" for the one place it is legally binding. Alternative: compile the domain pricing to WASM; heavier, unproven here.
- **Other problems:** untrusted device clock (server only bounds 5 minutes into the future); coupon sequence lives in browser storage, so clearing it risks reused ids; key loss means re-onboarding that device (consistent with R2, painful in practice: no backup by design); one POS registration per device.
- **Offline QR:** yes. **Key custody:** strongest story for R2 (non-extractable, per device).
- **Certification impact:** we add a second signing mode and a browser-side coupon generator to describe and test.
- **Cost:** 8-12 pw (web pricing/protobuf port or WASM, IndexedDB queue and sequence, per-device onboarding, parity test suite, server hardening of the till-signed path: it trusts `ApplicationId`/`OperatorId` from the till's own coupon).
- **Risks:** parity drift, clock, storage eviction, support burden. **Tell ATK:** per-device key, offline coupons signed on device, server verifies and forwards.

### C) Local companion signer (desktop edition / station)

- **Shape:** the Electron app already runs the full .NET API and Postgres locally; the server-signing path runs there unchanged, so pricing and coupon code are the same binary as hosted. Till PCs connect over the LAN to the main PC (`tillMode.ts`, `TillNetworkMiddleware`). The key is generated on that PC and never leaves it, which is exactly R2.
- **Offline QR:** yes, whenever the till can reach the main PC (internet not needed). The existing retry job sends to ATK when internet returns (R4).
- **Needs:** key custody decision (today `apps/desktop/src/api.ts` passes no `PAKO_FISCAL_KEY`, so onboarding returns 503; `config.ts` already seals secrets with Electron `safeStorage`, so a per-machine master key sealed by DPAPI is the natural fit; a restored backup will not carry it, so restore means re-onboard); pass `ATK_*` env; reverse the design-doc line "no automatic sending, submit manually" (conflicts with Neni 32.3); strict-mode production config.
- **Scope limit:** covers customers who install it. The hosted web till is untouched, so hosted customers still lack offline QR unless they also run a local station.
- **Certification impact:** ATK already lists Desktop Windows ERPs, so the shape is familiar. We describe a second deployment form and installation registration per PC.
- **Cost:** 3-5 pw (desktop `api.ts`/`config.ts`, key generation, backup/restore interplay, retry job, installer, test on a clean VM).
- **Risks:** unmanaged machines (clock, backup, disk loss with unsent coupons); the signed Windows installer; support. **Tell ATK:** local install, per-PC key, automatic transmission.

### D) Separate `pako-sef` service

- **Shape:** own repo and deployment, own DB role and schema, key in KMS/HSM, POS calls it over an authenticated API (sign, queue, send, status). Coupon store and retry live there.
- **Offline QR:** does not help. It is still a network hop from the till; offline behaviour is identical to A.
- **Key custody:** best server-side story (non-exportable HSM key, tiny audited surface), still not "the machine it was generated on" unless ATK accepts a KMS as the machine.
- **Certification impact:** a smaller, separately versioned certified surface; may be what "its own thing" means (Q5). The host ERP could change without touching the SEF (Q6, unconfirmed).
- **Cost:** 6-9 pw, plus a cloud HSM bill (production spend, needs Erion's go-ahead). Touches `PosService` extraction, `Services/Fiscal`, deployment, migrations, retry.
- **Risks:** a second system to operate; solves custody, not offline. **Tell ATK:** separate SEF component, HSM-held keys.

### E) Hybrid: shared fiscal core, two hosts

- **Shape:** extract the order-to-coupon mapping, numbering and send/retry orchestration out of `PosService` into a host-free library beside `Pako.Fiscal.Xk`; host it in the cloud API (online, hosted customers) and in the desktop/station API (offline). One certified code base, two deployment forms, same bytes.
- **Offline QR:** yes for the local host. **Custody:** server-held in cloud (A, optionally D's HSM later), machine-held locally.
- **Certification impact:** one SEF, one ApplicationId, two registered deployment types.
- **Cost:** 5-8 pw including C (extraction is the new part; C is 3-5 of it).
- **Risks:** extraction refactor in the most sensitive 1,700 lines; mitigate with the existing PosService and fiscal tests as the safety net.

| | Offline QR | Key story (R1/R2) | Cost (pw) | Hosted till covered | Risk |
|---|---|---|---|---|---|
| A | No | Weak, Q1 | 2-3 | n/a | Refusal if Q2 |
| B | Yes | Strong | 8-12 | Yes | Parity drift |
| C | Yes (local only) | Strong | 3-5 | No | Unmanaged PCs |
| D | No | Strong server-side | 6-9 | n/a | Ops, cost |
| E | Yes (local) | Mixed | 5-8 | No | Refactor |

## 4. Recommendation

**Build A now, get C to certifiable, structure toward E, defer B and D until ATK answers say otherwise.**

1. **Before applying (4-6 pw):** all of A's fixes; the desktop signing path (C) so the product has at least one configuration that meets R2, R3 and R4; send the questions in section 5; run the live ATK tests (DER vs P1363) and confirm the result. Do not sign the unconditional declaration while the browser-offline gap exists; keep the scoped one. Decide Q-answers before choosing the certified scope: hosted-only, desktop-only, or both.
2. **After certification:** extract the shared core (E), KMS-backed master key for hosted (a smaller step toward D without a new service), NTP check, audit-log encryption.
3. **Ship regardless:** overdue status and alerts, retry lock, coupon-id and daily-number race fixes, certificate expiry check, receipt gaps (7.2.8/12/14/18), key escrow procedure, corrected stale audit sections (8, 12, 13, 4).
4. **Why not B first:** it is the only option that fixes the hosted web till offline, but it needs a second pricing engine in the browser. Revisit only if ATK says a browser/hosted till must itself issue offline coupons.
5. **Why not D first:** it improves custody but not offline, and costs the most operationally. It becomes attractive if Q5/Q6 show separation lowers re-notification burden.

## 5. Questions to ask

**ATK (info@atk-ks.org):**
1. Does certification testing require offline coupon issuance (QR, "OFFLINE", later transmission) in the form we sell? Is a hosted product tested differently? (decides A vs C/E)
2. For a hosted SEF, is one key per register held by the developer's server acceptable under Neni 34.2, or must the key be on the taxpayer's own device? Is an HSM/KMS acceptable? (decides A/D vs B/C)
3. Does an ERP release that does not change fiscal generation, storage or transmission require notification under Art. 7(4)? May one developer hold more than one ApplicationId or SEF code? (decides D)
4. May a certified solution have several deployment forms (hosted and Windows-local) under one ApplicationId?
5. Please confirm the SEF identification number format (`[unit]-[NUI]-[POS]`) and whether `NUI` means business number or fiscal number.

**Certified developers:**
1. Why "its own thing": ATK test, change notifications, ApplicationId, or operations?
2. Did the test include going offline? What exactly was checked?
3. Where do you keep keys; was the answer ever questioned?
4. Did ATK ever ask you to re-certify after an update? What triggered it?
5. How long did certification take, and how many rounds?

## 6. Risks of waiting

- Filing the current hosted-only form and being told to add offline signing forces a post-certification change, with Art. 7(4) notification and possibly re-testing.
- Customers (and Soloop) cannot legally issue receipts under SEF after the regime starts without a certified solution; delay is a commercial, not only a technical, cost.
- Every register onboarded server-side now is a key we may later have to migrate or re-onboard.
- Questions are cheap and the answers cut two options; waiting for them costs a week, building the wrong option costs 8+ pw.
- Known open items (overdue handling, custody, clock) get harder to defend the longer the declaration stays unsigned with them unexplained.
