# SEF cutover runbook

How PAKO moves a register from signing coupons itself (in-process) to the SEF service (Sef.Cloud),
and how to undo it. This document describes a procedure; nothing in it has been run against
production. Every production step needs Erion's explicit go.

Read the BLOCKERS section first. As of 2026-12-08 the Plan 3 code has closed most blockers, but
blockers (iv) and (ix) are open and nobody has run section 10. `Sef:AllowRemote` must not be set in
Production until every item of section 10 is checked and Erion has given his written go.

## 1. Modes

PAKO chooses how it issues coupons with `Sef:Mode` (read once at startup by `SefModeOptions`):

| Mode | Who signs | Who sends to ATK | SEF reached? |
| --- | --- | --- | --- |
| `InProcess` (default) | PAKO, with the key in `pos_registers.EncryptedPrivateKeyPem` | PAKO | never |
| `Shadow` | PAKO (authoritative) | PAKO | yes, in the background, as Training coupons |
| `Remote` | the SEF | the SEF only (PAKO stores the coupon as `SefManaged` and never sends it) | on every non-training sale |
| `Local` | the Sef.Local sidecar of the PAKO desktop | Sef.Local only (PAKO stores `SefManaged`, same as Remote) | on every non-training sale, over loopback; see section 11 |

- `Shadow` and `Remote` need `Sef:BaseUrl` (https; plain http only to localhost in Development);
  PAKO refuses to start without it. Each company has its own SEF tenant (tenant id = PAKO company id)
  and credential: mint it with `mint-credential --tenant <PAKO company id>` (outside Development add `--allow-production`, otherwise exit code 3) and store it as a platform
  administrator with `PUT api/companies/{companyId}/pos/sef-credential`; PAKO checks it against the
  SEF's `GET /v1/tenant` and keeps only the ciphertext (`sef_credentials`, AAD
  `pako-sef-credential:<companyId>`). A company without one gets `PosSefCredentialMissing`.
  `Sef:ApiKey` is retired: PAKO refuses to start while it is set. Mint with `--expires-days <n>` (1 to 3650) for a
  credential that expires; re-mint and `PUT` again before it does.
- `Remote` outside Development also needs `Sef:AllowRemote=true`, or PAKO refuses to start. The
  Testing environment is no longer exempt: a test that wants Remote sets the flag explicitly.
- `Local` is desktop-only and is not governed by `Sef:AllowRemote`; its rules are in section 11. The rest of this
  document (sections 2 to 10) is about `Remote` against Sef.Cloud.
- Training registers never reach the SEF in any mode.
- The SEF host refuses to start without `SEF_KEY` (or `SEF_KEY_<ID>` + `SEF_KEY_ACTIVE`) in every
  environment except Development. `Sef:AllowDevKey=true` is accepted only in Development and
  Testing; Staging and Production refuse it.

### What each mode does to onboarding

- `InProcess` and `Shadow`: the register endpoints (`atk-verify`, `atk-onboard`, `certificate`)
  run the local path: PAKO generates the key, calls ATK and stores the encrypted key.
- `Remote`: the same endpoints delegate to the SEF and never read or write
  `EncryptedPrivateKeyPem`:
  - the first call creates the SEF register (`POST /v1/registers`) from the PAKO register and its
    store (branch = `pos_stores.FiscalBranchNumber`, POS = `pos_registers.FiscalPosNumber`,
    NUI = the company's fiscal number, fiscalization number, store location) and stores the SEF id in
    `pos_registers.SefRegisterId`. PAKO links only a register it created in that call. If the SEF
    already has a register with that branch and POS in the tenant, PAKO refuses with 409
    `PosSefRegisterConflict` and links nothing (the existing register may belong to another PAKO
    company, see blocker (vii));
  - `atk-onboard` first runs the same pending-coupon check as in-process onboarding, in every mode (400
    `PosReonboardPendingCoupons` while the register has coupons `Pending` at ATK or `SefManaged`);
  - `atk-verify` calls `POST /v1/registers/{id}/verify`, `atk-onboard` calls
    `POST /v1/registers/{id}/onboard`, `certificate` calls `PUT /v1/registers/{id}/certificate`
    (it needs a linked register, otherwise 400 `PosSefRegisterNotLinked`);
  - PAKO keeps only the public certificate (PEM, thumbprint, expiry) that the SEF returns.
- A sale in Remote mode on a register without `SefRegisterId` is refused with
  `PosSefRegisterNotLinked` before the SEF is called. In Shadow mode such a sale is not shadowed
  (Debug log only).
- The SEF register cannot be edited from PAKO. If a store's branch number, the register's POS
  number, the NUI or the fiscalization number changes after linking, the SEF register keeps the old
  values. These fields are frozen once `SefRegisterId` is set: PAKO answers 409 `PosSefRegisterFieldsFrozen` to an
  edit of the store's branch number, the register's store, POS number or fiscalization number, and of the company's
  business or fiscal number. `pos_registers.SefRegisterId` has a unique index (filtered on not null).
- An unlinked register in Remote is unsupported: a till-signed coupon is refused on every register while the process
  is Remote (400 `PosSefTillSignedRefused`), and the `SefManaged` flag on the register response needs a link.
- `Pako:AllowDevFiscalKey` lets PAKO use a built-in dev fiscal key. It is accepted only in Development and Testing
  (PAKO refuses to start with it elsewhere) and must never be set in Staging or Production; the test hosts set it.
- Dev databases that applied the earlier PAKO `AddSefRemoteSupport` migration or the earlier SEF
  `InitialSefSchema` ids must be recreated (both migrations were regenerated in place, unmerged).

## 2. Shadow soak

Goal: prove that the SEF builds the same coupon as PAKO for real baskets before any register is
switched.

Set-up:

1. Create a SEF register used only for shadowing, on a branch/POS pair that will never issue real
   coupons (for example a branch number not used by any store), or under a separate test tenant.
   Shadow sends every sale as `Training`, but Training coupons still consume SEF numbers in that
   branch/POS range; a shadow register on a real branch/POS would push that range ahead of PAKO.
2. Onboarding a register in Shadow mode stays local, so the shadow link is set by hand:
   `UPDATE pos_registers SET "SefRegisterId" = '<shadow SEF register id>' WHERE "Id" = '<PAKO register id>';`
   `[ERION TO CONFIRM: is a manual SQL link acceptable for the soak, or should an admin endpoint exist?]`
3. Set `Sef:Mode=Shadow` with `Sef:BaseUrl`, store the company's SEF credential (section 1), restart PAKO.

Measure the soak with `GET api/companies/{companyId}/pos/sef/shadow-summary?days=<1..90>` (platform admin only). It
returns one row per day from `sef_shadow_results` (PAKO writes one row per shadowed sale on a separate connection):
`date`, `matched`, `mismatch`, `failed`. Outcomes are `Matched`, `Mismatch` (SEF coupon differs from PAKO's) and
`Failed` (SEF unreachable or refused). Counts can include sales PAKO later rolled back, because the shadow row is
written on its own connection; a mismatch or failure is still real, treat the matched total as an upper bound.

Pass criteria, per company taking part:

- at least N = 200 shadow sales with outcome `Matched` (non-training PAKO sales shadowed as SEF Training coupons),
- spread over at least 3 calendar days,
- zero `mismatch` and zero `failed` in that window.

Any mismatch or failure resets the count. Not compared in shadow: coupon type, branch, POS and
the reference number (shadow always sends Training, with no reference, to another branch/POS).

Before cutover, clear the shadow link (`UPDATE pos_registers SET "SefRegisterId" = NULL ...`) on
every register that will be onboarded for real; otherwise Remote onboarding would reuse the shadow
SEF register.

## 3. Numbering floor

ATK requires `CouponId` unique per business, and PAKO has already reported coupons for each branch/POS. The SEF
derives the next `CouponId` from the highest of the register's range maximum (Training included, `SefNumbering`)
and its stored floor, so a floor lifts the first SEF number above PAKO's. PAKO seeds it; nobody seeds by hand.

- On link (`atk-verify` or `atk-onboard` creating the SEF register) PAKO sends the highest `CouponId` of its
  `fiscal_documents` in that branch/POS range as `CouponIdFloor`, plus the highest `DailyNumber` of the register's
  Kosovo day and that date, in `POST /v1/registers`.
- On every later `atk-verify`/`atk-onboard` of an already linked register PAKO re-seeds: if its maximum is above the
  floor the SEF holds, it calls `PUT /v1/registers/{id}/numbering-floor` (tenant-wide credential). The SEF floor is
  raise-only (lowering it, or moving the daily floor to an earlier day, is refused with 409; a value equal to the
  current floor is a no-op) and may be raised at any time. The SEF refuses a floor below the highest coupon number
  already issued in the range with 409 `NumberingFloorBelowRange`: the SEF is already ahead of PAKO, so PAKO logs it at
  Information and goes on (`atk-verify`/`atk-onboard` succeed). Any other refusal answers 502 `PosSefRefused` and is
  logged. When the SEF is ahead, the daily number floor is not raised either.
- Each raise writes a `NumberingFloorSet` audit row in the SEF and a `SefNumberingFloorRaised` audit event in PAKO.

To read the floor the SEF holds, call `GET /v1/registers` with the company credential: each register carries
`couponIdFloor`, `dailyNumberFloor` and `dailyNumberFloorDate`. PAKO's maximum per branch/POS:

```sql
SELECT s."FiscalBranchNumber" AS branch, r."FiscalPosNumber" AS pos, max(d."CouponId") AS max_coupon_id
FROM fiscal_documents d
JOIN pos_registers r ON r."Id" = d."RegisterId"
JOIN pos_stores s ON s."Id" = r."StoreId"
WHERE d."CompanyId" = :company_id
GROUP BY s."FiscalBranchNumber", r."FiscalPosNumber";
```

The floor must be at or above that maximum (the next SEF number is above both the floor and anything the SEF issued).
SEF-side range maximum, if the SEF database is reachable (a shadow register or another register on the same
branch/POS counts, because `SefNumbering` takes the maximum over the whole tenant range):

```sql
SELECT r."Id" AS sef_register_id, max(c."CouponId") AS max_coupon_id
FROM sef.registers target
JOIN sef.registers r ON r."TenantId" = target."TenantId" AND r."Branch" = target."Branch" AND r."Pos" = target."Pos"
LEFT JOIN sef.coupons c ON c."TenantId" = r."TenantId" AND c."RegisterId" = r."Id"
WHERE target."Id" = :sef_register_id AND target."TenantId" = :sef_tenant_id
GROUP BY r."Id";
```

`:sef_tenant_id` is the PAKO company id (one SEF tenant per company); `:sef_register_id` is
`pos_registers."SefRegisterId"`.

Overlap check before switching (must return no rows): no SEF coupon may reuse a number PAKO has reported to ATK.
Export the SEF coupon ids of the register to CSV (`\copy (SELECT "CouponId" FROM sef.coupons
WHERE "TenantId" = :sef_tenant_id AND "RegisterId" = :sef_register_id AND "Kind" <> 'Training') TO
'sef_ids.csv' CSV`), load them into a temporary table `sef_ids(coupon_id bigint)` in the PAKO
database, then:

```sql
SELECT d."CouponId", d."AtkStatus", d."IssuedAt"
FROM fiscal_documents d
JOIN pos_registers r ON r."Id" = d."RegisterId"
JOIN sef_ids s ON s.coupon_id = d."CouponId"
WHERE d."CompanyId" = :company_id AND r."SefRegisterId" = :sef_register_id;
```

DailyNumber: the SEF takes the highest `DailyNumber` it issued on the register that Kosovo day and the
daily floor (when the floor's date is that day), and adds 1; on a day with neither it starts at 1. A
register linked or re-seeded mid-day after PAKO issued 17 coupons continues at 18, 19, ... The daily
floor only covers the day it was seeded for: if PAKO issued coupons today after a link on an earlier
day, re-run `atk-verify` before switching, or switch before the register's first sale of the day.
`[ERION TO CONFIRM: does ATK reject or flag a DailyNumber that restarts mid-day? If not, the time-of-day constraint can be relaxed.]`

## 4. Drain PAKO before switching a register

A register is switched only when PAKO owes ATK nothing for it:

```sql
SELECT d."AtkStatus", count(*)
FROM fiscal_documents d
WHERE d."RegisterId" = :pako_register_id AND d."AtkStatus" IN ('Pending', 'Rejected')
GROUP BY d."AtkStatus";
```

- `Pending` must be 0: let the retry job finish, or use the manual retry
  (`POST pos/orders/{orderId}/atk-retry`).
- `Rejected` must be 0 or each one explicitly resolved with the accountant; a rejected coupon left
  behind stays PAKO's responsibility after the switch.
- The register's session must be closed.
- A `Pending` coupon with `Attempts` >= 10 is never sent again, by the job or by manual retry, so the drain cannot reach
  zero for it without a data repair (decide with Erion).
- `NotSent` rows are Training coupons and are never owed to ATK. `SefManaged` rows belong to the SEF, not to PAKO.

## 5. Pilot re-onboarding, per register

Pilot on one register of one company, agreed with Erion, before any wider rollout.

1. Close the register's session; check section 4 returns no rows.
2. Record the PAKO maximum `CouponId` for the register's branch/POS (section 3).
3. Clear any shadow link: `SefRegisterId` must be NULL or already point to the real SEF register.
4. Mint a tenant-wide credential for the pilot company (`mint-credential --tenant <PAKO company id> --allow-production`, optionally
   `--expires-days <n>`), store it with `PUT api/companies/{companyId}/pos/sef-credential`, and make sure the SEF's
   `SEF_ATK_APPLICATION_ID` is the same application id PAKO uses (`ATK_APPLICATION_ID`); the SEF
   signs with its own configured value.
5. Switch PAKO to `Sef:Mode=Remote` with `Sef:AllowRemote=true` (only after every BLOCKER is closed).
   The mode is process-wide, so every non-training register of every company on that PAKO instance
   goes Remote at once; a company without a stored credential gets `PosSefCredentialMissing` on every sale.
   `[ERION TO CONFIRM: a pilot needs either a dedicated PAKO instance or a per-register switch; the per-register switch does not exist.]`
6. Run `atk-verify` for the register (creates and links the SEF register, returns ATK's
   verification code), then `atk-onboard` with that code and the business name. The SEF generates
   the new key and gets the certificate from ATK; PAKO stores only the public certificate.
7. Verify the SEF numbering floor (section 3, `GET /v1/registers`) before the first sale.
8. Make one real low-value sale and check: PAKO `fiscal_documents` row with the SEF coupon id, SEF
   coupon state `Accepted` after the outbox run, the PAKO `AtkStatus` moving `SefManaged` -> `Accepted` after the
   next sync, and only one submission to ATK for that coupon.
9. Run the order check and the orphan report (section 6) at the end of the first day and daily during the pilot.

## 6. Post-cutover order check

Every PAKO order after the cutover has a coupon, and every SEF coupon has a PAKO order.
`:cutover` is the UTC instant the register was switched.

Orphan report (SEF coupons PAKO has no fiscal document for): `GET api/companies/{companyId}/pos/sef/orphans?from=<date>&to=<date>`
(company admin with the POS module; default last 30 days, at most 400 days). It lists the company's non-Training SEF
coupons that no PAKO fiscal document matches on both `CouponId` and idempotency key (register, order `ClientUuid`,
kind), so a SEF coupon whose number collides with a PAKO-issued one is still listed (`idempotencyKey`, `couponId`,
`issuedAt`, `state`, `kind`); it must return `[]`. PAKO signs after every PAKO refusal now, so an orphan means a crash
between the SEF call and PAKO's save, a sale the cashier cancelled after the fiscal service did not answer, or a bug.

### Orphan triage (daily during the pilot)

An orphan is a coupon the SEF numbered, signed and will send to ATK, for which PAKO recorded no order: the customer
may have left with goods PAKO never booked, or with nothing while ATK counts a sale.

1. Each morning call `GET api/companies/{companyId}/pos/sef/orphans?from=<yesterday>&to=<today>` per pilot company.
2. For every row note `idempotencyKey` (`<registerId>:<clientUuid>:<kind>`), `couponId`, `issuedAt` and `state`. The
   register id and `ClientUuid` identify the till attempt; match them with the cashier and the till's paper trail.
3. Until a void path exists in the SEF: report every row to Erion the same day. Do not resubmit the sale with a
   different basket (the SEF answers 409 `PosSefCouponMismatch` for the same `ClientUuid`, and a new `ClientUuid` makes a
   second coupon). Do not delete or edit anything in either database.

The web till keeps a sale whose answer did not arrive (502, 503 or no response) on a Remote register: it stores the
exact request in the browser's session storage (per register, survives a reload of that tab), locks the basket behind
a "Sale not confirmed" dialog and offers "Retry sale" (same request, same `ClientUuid`, so the SEF returns the coupon
it already issued) or "Cancel sale" (after confirmation; a coupon the SEF did issue then shows up as an orphan). A
cleared browser or another tab loses the stored attempt: that is also an orphan to triage.

ATK status of SEF coupons: PAKO stores them as `AtkStatus = 'SefManaged'` and never sends them. `SefCouponSync` reads the
state back from the SEF (`GET /v1/coupons/by-key/...`) and moves a row to `Accepted` once the SEF reports it accepted.
The sync runs as a hosted job every 5 minutes in Remote (only with `BackgroundJobs:Enabled`), takes rows at least
2 minutes old, in batches of 100, and logs `SEF coupon sync: ...` only when it checked something. Admins can run it for
one company with `POST api/companies/{companyId}/pos/sef/sync`. A `SefManaged` row may carry a non-null `NextRetryAt`:
that is the sync's 5-minute lease, never an ATK retry time, and it is also why a second manual sync within 5 minutes
skips the rows the first one claimed. A coupon the SEF reports missing (404) stays `SefManaged` and is logged as
`SefCouponMissing` each pass. A `Rejected` SEF coupon stays `SefManaged` in PAKO and is handled in the SEF's rejected
queue (`GET /v1/coupons/rejected`).

The SQL checks below complement the orphan report; the SEF-side ones need the SEF export.

PAKO side, orders without a coupon (must return no rows):

```sql
SELECT o."Id", o."Number", o."Kind", o."OrderedAt"
FROM pos_orders o
LEFT JOIN fiscal_documents d ON d."OrderId" = o."Id"
WHERE o."CompanyId" = :company_id
  AND o."RegisterId" = :pako_register_id
  AND o."OrderedAt" >= :cutover
  AND d."Id" IS NULL;
```

SEF side, export the tenant's real coupons since the cutover (run on the SEF database):

```sql
\copy (
  SELECT c."IdempotencyKey", c."CouponId", c."Kind", c."IssuedAt"
  FROM sef.coupons c
  WHERE c."TenantId" = :sef_tenant_id
    AND c."RegisterId" = :sef_register_id
    AND c."IssuedAt" >= :cutover
    AND c."Kind" <> 'Training'
    AND c."IdempotencyKey" NOT LIKE 'shadow:%'
) TO 'sef_coupons.csv' CSV HEADER
```

Load it into the PAKO database as `sef_coupons(idempotency_key text, coupon_id bigint, kind text,
issued_at timestamptz)`. The idempotency key is
`{PAKO register id, 32 hex}:{order ClientUuid, 32 hex}:{Kind}`.

SEF coupons with no PAKO order (must return no rows; each row is an orphan SEF coupon, see blocker
(i)):

```sql
SELECT k.*
FROM sef_coupons k
LEFT JOIN pos_orders o
  ON o."CompanyId" = :company_id
 AND replace(o."RegisterId"::text, '-', '') = split_part(k.idempotency_key, ':', 1)
 AND replace(o."ClientUuid"::text, '-', '') = split_part(k.idempotency_key, ':', 2)
 AND o."Kind" = split_part(k.idempotency_key, ':', 3)
WHERE o."Id" IS NULL;
```

PAKO coupons that disagree with the SEF (must return no rows):

```sql
SELECT o."Number", d."CouponId" AS pako_coupon_id, k.coupon_id AS sef_coupon_id
FROM sef_coupons k
JOIN pos_orders o
  ON o."CompanyId" = :company_id
 AND replace(o."RegisterId"::text, '-', '') = split_part(k.idempotency_key, ':', 1)
 AND replace(o."ClientUuid"::text, '-', '') = split_part(k.idempotency_key, ':', 2)
 AND o."Kind" = split_part(k.idempotency_key, ':', 3)
JOIN fiscal_documents d ON d."OrderId" = o."Id"
WHERE d."CouponId" <> k.coupon_id;
```

## 7. Rollback

Rollback is by flag: set `Sef:Mode=InProcess` (or remove it) and restart PAKO. Sales sign locally
again with the key PAKO still holds.

Before switching to InProcess, drain the SEF-managed coupons: in InProcess `SefCouponSync` is not registered and
`POST api/companies/{companyId}/pos/sef/sync` answers 503, and the local re-onboarding check refuses (400
`PosReonboardPendingCoupons`) while the register still has `SefManaged` rows. So, while still in Remote, run the sync
until the register has no `SefManaged` row. A coupon the SEF rejected stays `SefManaged`: resolve it in the SEF's
rejected queue first.

What rollback cannot undo:

- Coupons the SEF already numbered and signed stay in the SEF, are sent to ATK by the SEF outbox,
  and keep their numbers. PAKO's in-process numbering takes the next number after PAKO's own
  `fiscal_documents` maximum, which does include the SEF coupons PAKO stored for its orders, but
  not orphan SEF coupons (section 6). Before rolling back, run section 6 and make sure the PAKO
  maximum is at or above the SEF maximum for each branch/POS, or PAKO will reuse a number.
- After a Remote onboarding, the ATK certificate belongs to a key only the SEF holds. PAKO's
  `pos_registers.CertificatePem` then holds that certificate, while `EncryptedPrivateKeyPem` still
  holds the old local key (or nothing). PAKO does not check at sale time that the two match, so it
  would sign with the old key under the SEF's certificate, and ATK cannot verify those coupons.
  After a rollback, onboard the register again locally (a new key and a new certificate from ATK)
  before its first sale.
  `[ERION TO CONFIRM: is re-onboarding with ATK acceptable as the rollback path for a pilot register?]`
- The SEF register and its key stay in the SEF; `SefRegisterId` can stay set (it is only read in
  Shadow and Remote).
- Rollback rule: PAKO issues numbers again while in InProcess, and the SEF floor is raise-only and does not follow.
  In InProcess `atk-verify` does not reach the SEF. After switching back to `Sef:Mode=Remote`, with every register
  session closed and BEFORE any sale, run `atk-verify` on every linked register to re-seed the floor from PAKO's new
  maximum, then confirm `couponIdFloor` from `GET /v1/registers` is at or above PAKO's maximum `CouponId` (section 3
  query) before reopening sessions.
- The code enforces the rule: PAKO keeps the floor it last seeded or confirmed (`pos_registers.SefCouponIdFloor`, set
  by every `atk-verify`/`atk-onboard` link or re-seed, including when the SEF is already ahead of PAKO). In Remote,
  before calling the SEF, a sale is refused with 409 `PosSefFloorStale` when PAKO holds a coupon of that branch/POS
  above that floor that PAKO issued itself (Pending, Rejected, or Accepted after PAKO sent it; Training and
  SEF-issued coupons do not count), and also when the register was linked before this column existed (null floor).
  The fix is the manual step above: `atk-verify` re-seeds and the sales go through. If the SEF still hands out a
  number PAKO holds, the sale is refused with 409 `PosSefCouponIdCollision` and logged `SefCouponIdCollision` (an
  orphan, section 6): stop selling on that register and escalate.

## 8. BLOCKERS: required before `Sef:AllowRemote` may be set in Production

Status after Plan 3 (2026-12-08). Closed items are closed in code only: nothing was run against production or ATK.
Open: (iv), (ix). Closed in code but pending Erion's confirmation: (iii). Narrowed: (vi). Section 10 is the acceptance checklist.

- **(i) No orphan SEF coupons. CLOSED** by `c682bf3` (`FiscalizeAsync` now runs after every PAKO refusal, immediately
  before the final save; orphan report `GET pos/sef/orphans`) and `2557c0d` (the order graph is validated before the SEF
  signs). Residual: a crash between the SEF call and PAKO's save still leaves an orphan; the report finds it.
- **(ii) PAKO stops sending SEF-issued coupons to ATK. CLOSED** by `4999523` (`AtkStatus.SefManaged`: the retry job,
  post-commit send and manual retry (409 `PosSefManagedCoupon`) skip it; the re-onboarding check and the fiscal report count
  `SefManaged` as pending; the session X/Z report counts it separately as `sefManagedCoupons`, a neutral line, not "waiting for ATK") and `74aed40`
  (`SefCouponSync` reads the ATK state back from the SEF).
- **(iii) OrderedAt vs coupon IssuedAt. CLOSED in code for online sales; pending Erion's confirmation** (`b534082`): for an online Remote sale `pos_orders.OrderedAt` is set to
  the SEF coupon's `IssuedAt` (offline-created orders keep the till time). Limitation: the lock-date check and the journal
  date still use the earlier PAKO time, so an order within the call latency of a lock-date boundary posts to the earlier
  period. `[ERION TO CONFIRM: that the SEF time is the legal order time.]`
- **(iv) Removing PAKO's own fiscal data is a separate, production-data change. OPEN.** Dropping
  `pos_registers.EncryptedPrivateKeyPem`, `fiscal_documents` or `PAKO_FISCAL_KEY` from PAKO is not
  part of this plan and needs Erion's explicit go, after the pilot.
- **(v) SEF numbering floor. CLOSED** by `3abe06c` (floor and daily floor on `sef.registers`), `ff66c2f` (PAKO seeds it at
  link), `323fbeb` (raise-only) and `8e01037` (PAKO re-seeds linked registers on re-link). See section 3 and the rollback
  rule in section 7.
- **(vi) Per-register or per-company switch. NARROWED.** The credential is per company (`c3681c5`), but `Sef:Mode` is
  still process-wide, so a pilot of one register or one company needs a dedicated PAKO instance until a narrower switch
  exists.
- **(vii) Tenant isolation between PAKO companies. CLOSED** by `508631a` (`GET /v1/tenant`, purpose-bound key store) and
  `c3681c5` (option A: one SEF tenant per PAKO company, tenant id = company id, per-company encrypted credential
  `sef_credentials`, checked against `GET /v1/tenant`; `Sef:ApiKey` retired).
- **(viii) Till-signed (offline) coupons on a Remote register. CLOSED** by `b534082`: every register refuses a
  till-signed order in Remote (400 `PosSefTillSignedRefused`), so the offline path is not available in Remote.
- **(ix) Resend after a crash. OPEN.** The SEF resends a coupon when it crashed between ATK accepting it and
  saving the result. This assumes ATK treats a repeated `CouponId` idempotently.
  `[ERION TO CONFIRM with ATK: unverified.]`
- **(x) Rejected-coupon queue. CLOSED** by `9240816`: `GET /v1/coupons/rejected` (SEF, any valid credential; each read
  writes a `RejectedQueueViewed` audit row, so do not poll it). Someone must still triage the rows.
- **(xi) Register link integrity. CLOSED** by `211b231`: unique index on `pos_registers.SefRegisterId` and the frozen
  fields rule (section 1).
- **(xii) SEF hardening. CLOSED** by `9240816` (audit events hash-chained per tenant, `verify-audit`; credential expiry
  and `LastUsedAt`) and `466a088` (failed-auth limiter, hardened `LastUsedAt` write). The limiter is per process and
  in memory (10 failures a minute per client IP, IPv6 per /64, capped table), valid credentials are never limited, and
  `X-Forwarded-For` is ignored: behind a proxy configure `ForwardedHeaders` with the proxy as a known proxy. Deleting
  the newest audit rows is not detectable.

Known limitation (Remote order path): PAKO's audit advisory lock on `audit:company` is taken by an intermediate
`SaveChanges` with audited entities pending (ordinary sales included, not only late orders on a posted session) and is
held across the SEF HTTP call until the order commits. During a SEF outage every other writer of audited entities of
that company (back office included) can wait about 10 s per sale attempt (the SEF client timeout), up to about 20 s
when the by-key adoption lookup after a duplicate key also waits.

## 9. The SEF repository

Decided (Plan 7, 2026-12-13): SEF lives only in the private repository `soloop-solutions/sef`, and PAKO consumes it as
versioned releases: six NuGet packages from GitHub Packages and a released `Sef.Local` win-x64 zip (section 13,
`docs/SEF_RELEASING_FOR_PAKO.md`). It is not a submodule. `pako` no longer carries `sef/`; a SEF change is made and
tested in the `sef` repo, released with a new `vX.Y.Z` tag (that repo's `docs/RELEASING.md`), and PAKO bumps its pin.
The first release is `v0.1.0` (tag commit `f17dc1e`).

History. The `sef` repository was seeded from `git subtree split -P sef`, so it keeps the history of the former
in-repo `sef/` directory. Before Plan 7 a local lifted copy at `~/dev/sef` (no remote, last at `e03b5d3` on
2026-12-09) was kept in sync by hand with the in-repo `sef/`, which was then the source of truth. It differed in the
neutral wording of PAKO mentions in `Sef.Fiscal.Xk` comments and two key-store tests, and in the test connection
variable `SEF_TEST_POSTGRES_CONNECTION` (the in-repo tests read `PAKO_TEST_POSTGRES_CONNECTION`). `~/dev/sef` is now
only a stale local copy; work from a clone of `soloop-solutions/sef`.

## 10. Acceptance before `Sef:AllowRemote`

Every box needs its evidence recorded (command, output, date) for the pilot company. `:company_id` is the PAKO company
id; the SEF tenant id is the same value. All of this is read-only except the last item.

- [ ] Credential set and bound to the company: as platform admin `PUT api/companies/{companyId}/pos/sef-credential`
  succeeded, and `GET /v1/tenant` on the SEF with that token returns `tenantId` equal to `:company_id`.
- [ ] Shadow soak passed: `GET api/companies/{companyId}/pos/sef/shadow-summary?days=14` shows at least 200 `matched`
  in total over at least 3 dates with `matched` > 0 (zero days are returned too), with every `mismatch` and `failed` equal to 0 in the window (section 2).
- [ ] Drain is zero for every register of the company (no Pending or Rejected PAKO-signed coupons, including
  till-signed ones waiting; `NotSent` is Training and never owed). The query must return no rows:
  ```sql
  SELECT d."RegisterId", d."AtkStatus", count(*)
  FROM fiscal_documents d
  WHERE d."CompanyId" = :company_id AND d."AtkStatus" IN ('Pending', 'Rejected')
  GROUP BY d."RegisterId", d."AtkStatus";
  ```
- [ ] Floor at or above PAKO's maximum for every linked register: `couponIdFloor` from `GET /v1/registers` (company
  credential) compared with `max_coupon_id` of the PAKO query in section 3, per branch/POS.
- [ ] Orphan report empty after 24 h of pilot: `GET api/companies/{companyId}/pos/sef/orphans` returns `[]`.
- [ ] Sync job running and nothing stale: the log line `SEF coupon sync: N checked` appears on its own within about
  5 minutes of a pilot sale (a manual `POST .../pos/sef/sync` does not prove the job), and
  ```sql
  SELECT count(*), min(d."IssuedAt")
  FROM fiscal_documents d
  WHERE d."CompanyId" = :company_id AND d."AtkStatus" = 'SefManaged' AND d."IssuedAt" < now() - interval '36 hours';
  ```
  returns 0. A SEF-rejected coupon stays `SefManaged`, so this stays non-zero until it is resolved in the SEF queue. The job is only registered when `Sef:Mode=Remote` and `BackgroundJobs:Enabled` is not false.
- [ ] Rejected queue empty: `GET /v1/coupons/rejected` (company credential) returns `total` 0 (check `total`, not the
  row count: the list is capped at 200). Any rejected coupon must be resolved with the accountant, which also clears
  the `SefManaged` check above.
- [ ] Audit chain intact: in a clone of `soloop-solutions/sef` checked out at the deployed tag,
  `dotnet run --project src/Sef.Cloud -- verify-audit --tenant <PAKO company id>` prints
  `OK` (exit code 1 and `Broken at sequence N.` otherwise).
- [ ] ATK duplicate-send answer (blocker (ix)) confirmed in writing. `[ERION TO CONFIRM: not verified.]`
- [ ] SEF `IssuedAt` confirmed as the legal order time (blocker (iii)). `[ERION TO CONFIRM]`
- [ ] Erion's written go for the pilot company, naming the register(s) and the PAKO instance. `[ERION TO CONFIRM]`

## 11. Sef.Local on the desktop

Plan 4. Applies only to the PAKO desktop edition (Electron, `apps/desktop`). Verified on macOS only; the Windows
procedures are at the end. Nothing here was run against ATK production.

### 11.1 Process model

- Start order: Postgres, then Sef.Local, then the PAKO API with `Sef__Mode=Local`. Stop order is the reverse. Sef.Local
  is `resources/sef/Sef.Local.exe` (self-contained win-x64, from the released `Sef.Local-win-x64-<version>.zip` that `scripts/build-desktop.mjs`
  downloads and checks against `sef.version.json` through `scripts/sef/fetch-sef-local.mjs`), single tenant,
  one `Kestrel` listener on `http://127.0.0.1:<free port>` only.
- Data directory `<appData>/sef` (`SEF_LOCAL_DATA`): `sef.db` (SQLite, WAL, `synchronous=FULL`, `recursive_triggers=ON`),
  `sef.lock` (instance lock, held for the process lifetime). Log: `<appData>/logs/Sef.Local.log` (not `sef.log`).
- Exit codes of Sef.Local: `64` config refused, `75` another instance holds `sef.lock`, `78` `sef.db` has a newer
  schema than this build. The supervisor emits `sef-down` at once for these three and never restarts. Any other exit or
  crash restarts after 2, 4, 8, 16, 32 s; the sixth failure emits `sef-down` (`crashed`). The counter resets after a
  run that stayed healthy for 10 min. A restart whose health check fails counts as a failure. Before each restart the
  desktop checks Sef.Local's port; if another program took it, Sef.Local moves to a fresh free port and the PAKO API is
  restarted with the new `Sef__BaseUrl` (a few seconds without the API).
- `sef-down` and the status alerts are Electron notifications (EN/SQ by `app.getLocale()`); Sef.Local trouble never
  shuts PAKO down.
- Status: the desktop polls `GET /v1/outbox/status` every 5 min (`SEF_POLL_INTERVAL_MS`) and notifies on the bands
  `Past24h`, `Past36h`, `Overdue` (mutually exclusive bands of Pending, by age since `IssuedAt`) and `Rejected`.
- The child env is an allowlist (`inheritEnv: false`). It holds `SEF_LOCAL_DATA`, `SEF_LOCAL_TOKEN`, `SEF_KEY`,
  `SEF_ATK_APPLICATION_ID`, `SEF_ATK_BASE_URL`, optional `SEF_ATK_CA_ROOT_PEM`, `ASPNETCORE_URLS`,
  `ASPNETCORE_ENVIRONMENT` (`Staging` for the ATK test host, else `Production`), plus these system variables copied from
  the desktop process when set (`apps/desktop/src/spawn.ts`): `SystemRoot`, `windir`, `PATH`, `TEMP`, `TMP`,
  `USERPROFILE`, `LOCALAPPDATA`, `APPDATA`, `ProgramData`, `COMPUTERNAME`, `ComSpec`, `PATHEXT`,
  `NUMBER_OF_PROCESSORS`, `PROCESSOR_ARCHITECTURE`, `DOTNET_ROOT`, `DOTNET_CLI_HOME`, `SystemDrive`, `ProgramFiles`,
  `ProgramFiles(x86)`, `ProgramW6432`, `USERNAME`, `HOMEDRIVE`, `HOMEPATH`, `OS`. The PAKO API gets only the token,
  never `SEF_KEY`.

### 11.2 Secrets and ATK config

- `<appData>/sef-secrets.json`: `{version, sealedMasterKey, sealedToken}`, both sealed with Electron `safeStorage`
  (DPAPI on Windows), written atomically (temp file, fsync, rename). The master key becomes `SEF_KEY` and protects every
  register signing key in `sef.db`; the token is the Bearer token PAKO uses.
- A file that cannot be unsealed or parsed is renamed `sef-secrets.unreadable-<stamp>.json` and never deleted; new
  secrets are created and the user sees the "keys cannot be read" dialog. Consequence: the register keys already in
  `sef.db` are unreadable. Every register must be onboarded again: `atk-onboard` returns 409 `PosSefKeyUnreadable`, and
  the web register page then asks to confirm "replace unreadable key" and resends with `replaceUnreadableKey=true`
  (audited as `OnboardKeyReplaced`). Coupons issued before the key was lost are still sent: the dispatcher sends the
  stored details and signature without touching the key store (`CouponDispatcher.AttemptAsync`; test
  `KeyLossTests.IssuedCoupon_StillSent_AfterSigningKeyBecomesUnreadable`). Check `GET /v1/outbox/status` afterwards.
- `atk.json` (`resources/sef/atk.json`, written at build time from `PAKO_DESKTOP_SEF_ATK_APPLICATION_ID`,
  `PAKO_DESKTOP_SEF_ATK_BASE_URL`, optional `PAKO_DESKTOP_SEF_ATK_CA_ROOT_PEM`) holds no secret. The build refuses the
  ATK test host `fiskalizimi-test.atk-ks.org` (compared case-insensitively, trailing dots stripped, any userinfo or port)
  unless `PAKO_DESKTOP_SEF_ALLOW_TEST_ATK=1`; with neither id nor URL set it
  builds with a warning and no `atk.json`. Dev overrides: `PAKO_DESKTOP_SEF_EXE`, `PAKO_DESKTOP_ATK_CONFIG`.
- Fiscal intent: a machine with an `atk.json` file, or with an existing `<appData>/sef/sef.db` or
  `<appData>/sef-secrets.json`, always runs `Sef:Mode=Local`. If `atk.json` is invalid or missing on such a machine,
  or `safeStorage` encryption is unavailable, or the secrets, data directory or port cannot be prepared, Sef.Local is
  not started; the API still gets `Local` with an unreachable URL (`http://127.0.0.1:1`) and a session-only token (never
  the stored Bearer token), so sales fail clearly (503 `PosSefUnavailable`) and a notification says why. PAKO never
  falls back to `InProcess` signing on such a machine. Only a machine with none of the three files means `InProcess`.

### 11.3 `Sef:Mode=Local` rules

- PAKO refuses to start unless `Desktop:Enabled` is true (also in Development), `Sef:BaseUrl` is exactly
  `http://127.0.0.1[:port]` (no `localhost`, no `::1`, no https, no LAN) and `Sef:LocalToken` is a well-formed SEF
  token. `Sef:ApiKey` still refuses first. `Sef:AllowRemote` is never read in Local and must never be set; the desktop
  does not set it.
- PAKO never stores a SEF credential in Local: `PUT` and `DELETE api/companies/{id}/pos/sef-credential` answer 409
  `PosSefCredentialLocal`; `GET` reports configured.
- Sending is automatic: Sef.Local sends each coupon to ATK on its own (first attempt after a 2 min grace, then a
  60 s job tick). This reverses the desktop design doc's manual "Submit to ATK" step; the desktop doc is untracked and
  must be updated (E7). PAKO only reads the state back with `SefCouponSync`.
- Sef.Local is single tenant: PAKO binds it with `PUT /v1/local/tenant` (tenant id = company id) on the first verify or
  onboard of a register; a second company is refused (409 `TenantTaken`, `PosSefLocalTenantTaken`). An unbound
  `GET /v1/tenant` answers 200 with the sentinel `tenantId = 00000000-0000-0000-0000-000000000000`; a sale on an
  unbound store gets 502 `PosSefRefused`.
- Adoption: if Sef.Local already has a register with the same branch and POS, PAKO links to it (audited
  `SefRegisterAdopted`) and raises the numbering floor if PAKO holds higher coupons. It does not compare NUI or the
  fiscalization number (parked).

### 11.4 Backup and restore

- `sef.db` is never rolled back by a restore. A backup zip holds `db.dump`, `manifest.json` and, when the snapshot
  worked, `sef.db` (a `VACUUM INTO` copy, WAL mode, made by the CLI below while Sef.Local runs). It never holds
  `sef-secrets.json`, `atk.json`, the WAL or the lock. A failed snapshot gives a backup without `sef.db` and a
  notification.
- Restore order: PAKO database swap, API start and verify; then the fiscal store. The restore extracts the backup's
  `sef.db` to a staging directory and freezes it there (`mark-restored`); asks `is-pristine --exclusive` with Sef.Local
  stopped; if the live store has any coupon, register, certificate or transmission row it is `kept` (the backup's store
  is not placed); if it is pristine (or absent) it is renamed `sef.db.pristine-<stamp>` (WAL, SHM and journal beside
  it, never deleted) and the frozen copy is placed. Audit rows and the tenant binding alone do not count as data. A
  failure here never undoes the PAKO restore; it shows a notification.
- Frozen means `local_settings.RestoredAt = max(clock now, newest register `CreatedAt`, the tenant's clock floor,
  existing `RestoredAt`)`. A register created at or before it refuses sales with 409 `RegisterRestored`
  (`PosSefRegisterRestored`), and onboarding it again is refused with the same code before any ATK call: create a new
  till (a new register row, new POS number) and onboard that. Sending of already issued coupons continues. A register onboarded while the clock was behind stays frozen. The coupon term is the
  clock floor (Training excluded, `reset-clock-floor` honoured), so after a reset far-ahead coupons do not push
  `RestoredAt` out.
- Residual: the CLI releases `sef.lock` a few ms before the set-aside and place; only PAKO's own supervisor (paused)
  starts Sef.Local, so this is closed in practice, not by a lock.
- A crash leaves `.pako-tmp-<hex>/` staging directories in the work directory; remove by hand (contains a copy of
  `sef.db`, no secrets).

CLI (runs before the host is built, needs no token, key or ATK settings; paths must be fully qualified):

```
Sef.Local snapshot --data <dir> --to <file>      # VACUUM INTO; refuses an existing target
Sef.Local mark-restored --data <dir>             # needs sef.lock free
Sef.Local is-pristine --data <dir> [--exclusive] # prints pristine | not-pristine: coupons=N registers=N ...
Sef.Local reset-clock-floor --data <dir> --to <2026-12-08T09:30:00Z> --reason <text>  # support only, see 11.5
```

Exit codes: `0` ok / pristine; `1` refused or failed (missing `sef.db`, existing target, unbound store, SQLite or I/O
error) or not-pristine; `64` usage (for `reset-clock-floor` also: `--to` not UTC, later than the floor, or more than
2 min before the newest ATK-accepted coupon); `75` lock held (`mark-restored`, `reset-clock-floor`, or
`is-pristine --exclusive`); `78` newer schema or not a database. `mark-restored` and `reset-clock-floor` first apply
pending Sef.Local migrations while holding the lock, so a backup's older `sef.db` is upgraded, not refused. `is-pristine` without `--exclusive` is read-only and works while the host runs.

### 11.5 Clock guard

Sef.Local refuses to sign (409 `ClockRejected`, PAKO `PosSefClockRejected`) when:

- the clock is more than 1 s behind the tenant's highest coupon `IssuedAt` (`IssuedAt` is a single floor per tenant,
  Training excluded);
- wall time and monotonic time (`Environment.TickCount64`) diverge by more than 2 min since the anchor;
- ATK's `Date` header differs from the clock by more than 5 min (projected forward with the monotonic clock).

Each transition into refusal is audited once (`ClockRefused`). The jump refusal heals by itself:

- for a backward jump, or a forward jump of at most 2 h (`ForwardHealLimit`), when a sale attempt at least 60 s after
  the recorded refusal finds wall time and monotonic time advanced together within 2 s since then. Only two samples
  are compared (the recorded one and the current attempt); a sample that disagrees becomes the new recorded one. The
  heal is audited `ClockReanchored` (old and new anchor, jump). A forward jump larger than 2 h never heals this way:
  it needs an ATK observation, acknowledge, or a restart (a restart re-anchors). `PosSefClockRejected` says: small
  forward and backward corrections heal after about a minute; a large forward jump needs a restart of PAKO;
- when an ATK `Date` observation falls within 2 min of the clock (any send);
- when the operator calls `POST /v1/local/clock/acknowledge` (Bearer token; needs a bound tenant; 204; audited
  `ClockAcknowledged`; re-anchors and drops the stale ATK observation). PAKO has no UI or client method for it.

None of these lowers the highest-`IssuedAt` floor: the behind-last-coupon refusal heals only when the clock passes the
floor, or by support with `reset-clock-floor` (below). The ATK drift refusal heals only by a new ATK observation or
acknowledge. Whether `TickCount64` counts sleep and hibernate on Windows is unverified (E3).

`reset-clock-floor` (support only, audited) is for a clock that was wrong forward when coupons were signed (for
example a month ahead at start): after the clock is corrected every sale is refused as behind the last coupon until
real time catches up. Procedure: stop PAKO (the verb needs `sef.lock`; exit 75 while Sef.Local runs), then run
`Sef.Local.exe reset-clock-floor --data "%APPDATA%\PAKO\sef" --to <now in UTC, e.g. 2026-12-08T09:30:00Z> --reason
"<ticket and cause>"`, start PAKO and sell. The verb runs in one `BEGIN IMMEDIATE` transaction, only lowers the floor
(a later `--to` exits 64), refuses a `--to` more than 2 min before the newest coupon ATK accepted (exit 64), and
writes a `ClockFloorReset` audit row (old floor, new floor, reason) in the hash chain. It stores the new floor and the
highest coupon number per register in `local_settings` (`ClockFloor`, `ClockFloorMarks`, migration
`LocalClockFloorOverride`); coupons issued after the reset raise the floor again, also across restarts. The far-ahead
coupons stay in the store and are sent as they are. The migration means an older Sef.Local build exits 78 on a store
this build has opened.

### 11.6 Verified only on macOS

Unit and integration tests (Sef.Local.Tests 176, Sef.Tests 360, PAKO Sef filters, desktop 295 with the published
exe) and the Process tests (4 tills, 100 sales; SIGKILL during a send). Not verified on Windows: the installer, the
exe running, DPAPI, hard kill (`child.kill` is `TerminateProcess`, no graceful stop), WAL and lock release timing after
a kill, NTFS and antivirus effects on the snapshot, `TickCount64` across sleep, power loss, signing, SmartScreen.

Chaos and power-loss tests (Plan 6): verified by the release gate run of 2026-12-10 on commit ad022b0 (PASS):
kill mid-upload, crash before the signal, 48 hours offline and clock jumps both ways (`SyncChaosTests`). Sef.Local
`PowerLossTests` copy `sef.db` and its WAL while a test connection holds `BEGIN IMMEDIATE`, during a 4-till issue
loop: that is a consistent WAL snapshot (no write in flight, no torn frame), not a power-loss image. It proves that a
copy taken between commits reopens with integrity ok, no numbering gap and the next number following on, and that a
lost WAL falls back to the last checkpoint; it does not prove behaviour when power is cut mid-write. The test used to
retry HTTP 500s; the 500 was not SQLite (the store waits up to 30 s on a held lock,
`Issue_WhileAnotherConnectionHoldsTheWriteLock_WaitsAndSucceeds`) but an ASP.NET Core race building the validation
metadata of record contracts on concurrent first requests ("No property found that maps to constructor parameter
'ReferenceCouponId'"), so the first sales of several tills after a Sef.Local start could fail. Fixed by
`ModelMetadataWarmup` (`Sef.Hosting`), which validates every bound record type once at startup. The two Docker
Postgres power-loss tests are skipped (allowlisted, they need `PAKO_CHAOS_DOCKER=1`) and are not claimed as verified.
Re-run the gate on the release commit before relying on this. Power loss on Windows stays E4 below.

### 11.7 Steps that need Erion (Windows and ATK)

Pass criteria are in each step. Report failures with the log `%APPDATA%\PAKO\logs\Sef.Local*.log`.

- **E1 Clean Windows VM.** Windows 11 x64, no .NET, Postgres or Node. Build on a machine with the E5 env:
  `pnpm build:desktop`. Install `PAKO-Setup-<v>.exe`, first launch as main PC, create a company, a store with branch
  number, a register with POS and fiscalization number; on the register page run ATK verify and onboard (ATK test
  environment); sell on the till. Pass: within 5 min the order shows Accepted; `%APPDATA%\PAKO\sef\sef.db` exists;
  `sef-secrets.json` holds no readable value; the Sef.Local log contains no token or key.
- **E2 safeStorage / DPAPI.** Restart Windows, relaunch: pass if secrets unseal and a sale works. Copy `%APPDATA%\PAKO`
  to a second Windows user and launch there: pass if the "keys cannot be read" dialog shows, `sef-secrets.unreadable-*.json`
  is kept, onboarding answers `PosSefKeyUnreadable`, and re-onboarding with replace works. Then, as the original user,
  quit PAKO and delete Chromium's `Local State` file (`%APPDATA%\PAKO\Local State`, which holds the `safeStorage`
  master key) and relaunch: pass if the same dialog shows and every register must be onboarded again with replace
  (the stored master key is unreadable, so no register key is).
- **E3 Clock.** With an onboarded register: sleep 10 min and hibernate 10 min, then sell (must succeed); set the clock
  back 1 h and sell (refused with the clock message); set it right (sells again); set it 3 h ahead without restarting,
  wait 1 min and sell (still refused: large forward jump); set it right (sells); last, set it 30 min ahead, wait 1 min
  and sell (sells, audited `ClockReanchored`; sales at the right time are then refused for 30 min, behind that coupon,
  by design). Pass: no refusal after sleep. If sleep refuses, `TickCountClock`
  is wrong on Windows: stop and report. Forward-wrong clock at start: quit PAKO, disconnect the network (so ATK does
  not accept the next coupon), set the clock 1 day ahead, launch and sell one coupon; quit, set the clock right, launch
  and sell (refused, behind the last coupon); quit and run the `reset-clock-floor` procedure of 11.5 with `--to` a
  minute before now; reconnect, launch and sell. Pass: the last sale succeeds, the audit shows `ClockFloorReset`, and
  the 1-day-ahead coupon is still in the store and gets an ATK answer. If ATK had already accepted the far-ahead coupon,
  the verb refuses (exit 64) by design: report it, the floor cannot go below an accepted coupon.
- **E4 Power loss.** Sell, and within 1 s power the VM off hard; boot and launch. Pass: the coupon is in the till
  history and reaches Accepted; `sef.db` opens (no 78, no corruption).
- **E5 ATK config and certification.** Set `PAKO_DESKTOP_SEF_ATK_APPLICATION_ID` and `_BASE_URL` (production ATK URL,
  Desktop Windows ApplicationId) for a release build; until then builds use the test host with
  `PAKO_DESKTOP_SEF_ALLOW_TEST_ATK=1`. Get ATK's answer on blocker (ix) and written confirmation that Sef.Local inside the
  installer counts as the certified SEF for this entry. Pass: both in writing.
- **E6 Signed installer.** Supply the code-signing certificate (`WIN_CSC_LINK`), build, install on the VM. Pass: the
  signature verifies, SmartScreen and Defender do not block, and no firewall prompt appears (loopback only).
- **E7 Decisions.** Confirm the reversal of manual "Submit to ATK" (automatic sending), update the untracked desktop
  design doc, and confirm Plan 4 decisions 2, 3, 4 and 5.

### 11.8 Open blockers and parked items

- (ix) repeated send: a crash during a send makes Sef.Local resend, so ATK can see the same coupon twice (the kill test
  observed 2 sends). ATK's answer is unverified. (iii) legal order time and (iv) production data apply as in section 8.
- Parked: Albanian text proofread (restore and snapshot messages, SEF status alerts, `restore-sef-*`,
  `restored-frozen`); a stable error code for `PosSefKeyUnreadable` (the web matches the localized text); adoption does
  not compare NUI or fiscalization number; hard-kill stop on Windows (Sef.Local has no graceful stop endpoint); scratch report in commit `c9c1521` needs a squash or rewrite before merge; the restore's lock window above.
- Plan 6 status of these items: the 2026-12-10 gate run found and fixed two chaos defects (a backward clock jump
  stalled upload, heartbeat and pull; the heartbeat race check scanned all of `stock_moves`); no parked item above was
  closed by it. Pilot migration of an existing cloud company: implemented (dry run, apply,
  rollback; reads fiscal tables only), runbook `docs/STOCK_SYNC.md` section 11; not run on staging or production
  (`docs/STOCK_SYNC.md` section 10, S9).

## 12. Release gate and dossier

Two commands, both Node scripts under `scripts/sef/`, both reading the same suite list (`scripts/sef/suites.json`).

- **`pnpm sef:release-gate`** runs every suite in order: backend scenario, chaos and soak categories, the fiscal and
  sync filter, the full backend suite, the backend unit suite, the `sef-release` check, web test/typecheck/lint, desktop
  test/typecheck and the script tests. `sef-release` builds and tests nothing: SEF's own suites run in the `sef` repo's
  CI and release workflow. Through `gh` it checks that release `v<version>` (from `sef.version.json`) exists in
  `soloop-solutions/sef` and is not a draft; that it has `Sef.Local-win-x64-<version>.zip`, its `.sha256` and
  `test-report-<version>.trx.zip`; that the zip hashes to `localZipSha256` and to the published `.sha256`; and that the
  report holds complete TRX files for `Sef.Tests.dll` and `Sef.Local.Tests.dll` with no failed test. `gh` must be
  logged in with read access to the private repo. It sets `PAKO_SOAK=1` and, unless already set, `PAKO_TEST_POSTGRES_CONNECTION` to the throwaway Postgres on
  :5434 (create it as in `CLAUDE.md` hazard 5). It exits 1 on any failing test, any skipped test that is not named in
  `scripts/sef/skip-allowlist.json` (each entry carries its reason), a filter that matches zero tests, a non-zero exit
  with no results file, and an incomplete .NET run: every TRX must hold a `ResultSummary` with outcome `Completed` or
  `Failed`, `Counters` total and executed equal to the results recorded, and no aborted, disconnected or pending
  counter. A non-zero exit passes only when the run is complete and every failing test is under `knownFailures` in the
  allowlist (matched by exact name or `.Class.Method` suffix); the list is empty now. HEAD moving during the run also
  fails it. Check suites (typecheck, lint) are judged by exit code only.
  `--dry-run` prints the commands without running them; `--out <dir>` changes the output directory. Output:
  `artifacts/sef/release-gate/summary.md`, `summary.json` (deterministic: sorted, no durations) and `results/<suite>.json`.
  `summary.json` and every `results/<suite>.json` carry the commit, the dirty flag and the verdict.
  Do not run it while another test run uses the same Postgres.
- **`pnpm sef:dossier`** writes `artifacts/sef/dossier/<shortSha>/`: `build.json` (commit, commit date, dirty flag,
  tool versions, and `sef: { version, localZipSha256, commit }` with the SEF tag commit), `contract.json` (SHA-256 of the generated API client, line endings normalized to LF, and the git tree SHA of
  `src/Sef.Contracts` at the SEF tag), `evidence/<suite>.json`, `controls.md`, `atk-checklist.md`, copies of the runbooks plus section 18
  of the ATK audit, and `MANIFEST.sha256`. Same commit and same results give an identical manifest. It refuses a dirty
  tree unless `--allow-dirty`, and `--results artifacts/sef/release-gate` reuses a gate run instead of running the
  fiscal suites again. It refuses results whose verdict is not pass, that carry no commit, that ran on a dirty tree
  (unless `--allow-dirty`), or whose commit is not HEAD. Any commit after the gate run, docs-only included, means
  re-running the gate, or passing `--allow-stale-commit`, which `build.json` records as `resultsCommit` and
  `staleResults: true`. Without `--results` it runs the suites marked `fiscal`; the fiscal filter includes
  `PosTests`, since the numbering, offline-window and retry-job control tests live in `PosTests` partial classes.
- **`docs/certification/controls.json`** maps each control to code paths and to tests as
  `path/to/File.cs::MethodName`; paths in the SEF code are written `sef:<path>@v<version>` (for example
  `sef:src/Sef.Local/LocalClockFloor.cs@v0.1.0`) and are checked at that tag of `soloop-solutions/sef` through
  `gh api`, their tests against the release's test report. The dossier fails (exit 1) when a control has no test or no code path, when a mapped
  file or method is not in the source, or when a mapped test is missing from the results, skipped or failing. A skip
  allowlisted for the gate does not excuse a control test. Controls whose code is not built yet carry
  `"status": "pending"` and are listed as such; none is pending now (the pilot migration control maps to
  `PilotMigration.cs` and `PilotMigrationTests`).
- **`docs/certification/atk-checklist.json`** holds the ATK application items (`done`, `pending-erion`, `pending-atk`)
  with the document that covers each; every non-done item is listed in the dossier.

Verified: the scripts are tested with fake runners and fixtures (`node --test scripts/sef/*.test.mjs`), and every path
and test name in `controls.json` was checked against the source. First real run: 2026-12-10, gate PASS on
commit ad022b0 with one known pre-existing failure (`PosTests.Order_NetTotal_…`, fails on the base branch) and the Docker
power-loss and real-executable desktop tests skipped by allowlist; dossier built from those results. That run predates
the completeness, commit and verdict checks and the `PosTests` fiscal filter; its results carry no commit, so the
dossier now refuses them. The known failure was a test defect (it submitted orders at `DateTime.UtcNow` instead of the
fixed till clock) and is fixed. Re-run the gate before building a dossier.

## 13. SEF packages: pinned version, token, dev loop

PAKO consumes SEF as packages from the private feed `https://nuget.pkg.github.com/soloop-solutions/index.json`,
released from `soloop-solutions/sef` (release steps in that repo's `docs/RELEASING.md`). The pinned version is
`sef.version.json` (`version`, plus `localZipSha256` of `Sef.Local-win-x64-<version>.zip`) and `<SefVersion>` in
`backend/Directory.Build.props`; every `Sef.*` `PackageReference` uses `$(SefVersion)`.
`SefVersionPinTests.AllReferencesUseThePinnedVersion` fails when the two disagree, when a `Sef.*` reference carries
another version, or when a `ProjectReference` points into `sef/`. To move to a new release follow `docs/SEF_RELEASING_FOR_PAKO.md` (pin files,
`controls.json` references, gate).

**Token.** The repo `nuget.config` holds only the feed URL under the source name `github-soloop` and maps `Sef.*` to it
(everything else to nuget.org). It never holds credentials. Each developer adds them once to the user-level config, with
a classic token that has `read:packages`:

```bash
dotnet nuget add source https://nuget.pkg.github.com/soloop-solutions/index.json \
  --name github-soloop --username <github-user> --password <token> --store-password-in-clear-text
```

The name must be `github-soloop`: credentials are matched by source name. Without them restore stops at once with
`NU1301 ... 401 (Unauthorized)` for each `Sef.*` package. CI (`ci.yml` backend job, `desktop-windows.yml`) sets
`permissions: packages: read` and passes the workflow `GITHUB_TOKEN` as the environment variable
`NuGetPackageSourceCredentials_github-soloop`, so nothing is written to disk. Each of the six packages must grant the
`pako` repository Read access in its package settings, or CI restore fails with 401/403.

**Dev loop (SEF and PAKO together, no release).** In the `sef` clone, pack all six packages with one fresh prerelease
version (NuGet caches by id and version, so never reuse one):

```bash
version=0.0.0-dev.$(date +%s)
for p in Sef.Contracts Sef.Client Sef.Fiscal.Xk Sef.Core Sef.Hosting Sef.Local; do
  dotnet pack src/$p -c Release -p:Version=$version -o ~/sef-local-feed
done
```

Once, add the feed to the user-level `~/.nuget/NuGet/NuGet.Config` with a source mapping. `dotnet nuget add source`
alone is not enough: the repo `nuget.config` maps `Sef.*` only to `github-soloop`, so an unmapped `sef-local` is ignored
and restore silently falls back to the pinned release with warning NU1603. Add both entries by hand:

```xml
<packageSources>
  <add key="sef-local" value="/Users/<you>/sef-local-feed" />
</packageSources>
<packageSourceMapping>
  <packageSource key="sef-local">
    <package pattern="Sef.*" />
  </packageSource>
</packageSourceMapping>
```

Then build and test PAKO against that version without editing any file, and turn NU1603 into an error so a missing dev
package cannot fall back to the release:

```bash
dotnet build backend/Pako.Tests/Pako.Tests.csproj -p:SefVersion=$version -p:WarningsAsErrors=NU1603
dotnet test  backend/Pako.Tests/Pako.Tests.csproj --no-build --filter "FullyQualifiedName~SefLocalModeTests"
```

Check `backend/Pako.Tests/obj/project.assets.json` lists `Sef.*/<version>`. Run a plain `dotnet build` afterwards to go
back to the pinned release. To clean up, delete `~/.nuget/packages/sef.*/0.0.0-dev.*` and remove the two `sef-local`
entries. A dev version is never committed: to ship a SEF change, release it and bump the pin.

Verified 2026-12-13 on macOS: dev packages packed from the `sef` clone at `f17dc1e` resolved through the mapping above,
the test project built with `-p:SefVersion=0.0.0-dev.<n>` and `SefLocalModeTests` passed 12 of 12; without the mapping,
restore resolved 0.1.0 with NU1603; with an unknown dev version and `WarningsAsErrors=NU1603`, restore failed.
