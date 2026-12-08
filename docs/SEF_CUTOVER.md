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

## 9. The lifted SEF repository

`~/dev/sef` is a local lifted copy of `sef/` with its history preserved (`git subtree split -P sef`,
branch `sef-lift` at `e975473`, lifted from worktree commit `d16dda0`; the new repository's own
commit on top is `59dbf94`). It has no remote. The in-repo `sef/` stays the source of truth until
the PAKO side switches to consuming SEF as a package or a submodule
`[ERION TO CONFIRM: package or submodule, and when]`. Until then any change must be mirrored in both.
Already diverged in the lifted copy only: neutral wording of the PAKO mentions in `Sef.Fiscal.Xk`
comments and two key-store tests, and the test connection variable `SEF_TEST_POSTGRES_CONNECTION`
(the in-repo tests read `PAKO_TEST_POSTGRES_CONNECTION`).

Status as of 2026-12-08: `~/dev/sef` (HEAD `5e05a14`) is in sync with the in-repo `sef/` as of worktree
commit `ced038f` (last `sef/` change); the mirror was re-applied commit by commit from `5b41d32`
(credential CLI usage text) through `466a088`, then `e6c476d` (daily number from the highest issued) and `ced038f`
(`NumberingFloorBelowRange`) as `b4ca7ea` and `5e05a14`, and `dotnet test Sef.slnx` there passes 308 of 308. The only
differences left are the divergences above, the lifted README, `.github/` and `docs/` of the lifted repository.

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
- [ ] Audit chain intact: `dotnet run --project sef/src/Sef.Cloud -- verify-audit --tenant <PAKO company id>` prints
  `OK` (exit code 1 and `Broken at sequence N.` otherwise).
- [ ] ATK duplicate-send answer (blocker (ix)) confirmed in writing. `[ERION TO CONFIRM: not verified.]`
- [ ] SEF `IssuedAt` confirmed as the legal order time (blocker (iii)). `[ERION TO CONFIRM]`
- [ ] Erion's written go for the pilot company, naming the register(s) and the PAKO instance. `[ERION TO CONFIRM]`
