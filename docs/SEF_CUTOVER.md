# SEF cutover runbook

How PAKO moves a register from signing coupons itself (in-process) to the SEF service (Sef.Cloud),
and how to undo it. This document describes a procedure; nothing in it has been run against
production. Every production step needs Erion's explicit go.

Read the BLOCKERS section first. As of 2026-12-08, `Sef:AllowRemote` must not be set in
Production.

## 1. Modes

PAKO chooses how it issues coupons with `Sef:Mode` (read once at startup by `SefModeOptions`):

| Mode | Who signs | Who sends to ATK | SEF reached? |
| --- | --- | --- | --- |
| `InProcess` (default) | PAKO, with the key in `pos_registers.EncryptedPrivateKeyPem` | PAKO | never |
| `Shadow` | PAKO (authoritative) | PAKO | yes, in the background, as Training coupons |
| `Remote` | the SEF | the SEF (and, until blocker (ii) is fixed, PAKO as well) | on every non-training sale |

- `Shadow` and `Remote` need `Sef:BaseUrl` (https; plain http only to localhost in Development);
  PAKO refuses to start without it. Each company has its own SEF tenant (tenant id = PAKO company id)
  and credential: mint it with `mint-credential --tenant <PAKO company id>` and store it as a platform
  administrator with `PUT api/companies/{companyId}/pos/sef-credential`; PAKO checks it against the
  SEF's `GET /v1/tenant` and keeps only the ciphertext (`sef_credentials`, AAD
  `pako-sef-credential:<companyId>`). A company without one gets `PosSefCredentialMissing`.
  `Sef:ApiKey` is retired: PAKO refuses to start while it is set.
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
  - `atk-onboard` first runs the same PAKO pending-coupon check as in-process onboarding (400
    `PosReonboardPendingCoupons` while the register has PAKO coupons Pending at ATK);
  - `atk-verify` calls `POST /v1/registers/{id}/verify`, `atk-onboard` calls
    `POST /v1/registers/{id}/onboard`, `certificate` calls `PUT /v1/registers/{id}/certificate`
    (it needs a linked register, otherwise 400 `PosSefRegisterNotLinked`);
  - PAKO keeps only the public certificate (PEM, thumbprint, expiry) that the SEF returns.
- A sale in Remote mode on a register without `SefRegisterId` is refused with
  `PosSefRegisterNotLinked` before the SEF is called. In Shadow mode such a sale is not shadowed
  (Debug log only).
- The SEF register cannot be edited from PAKO. If a store's branch number, the register's POS
  number, the NUI or the fiscalization number changes after linking, the SEF register keeps the old
  values. Treat those fields as frozen once `SefRegisterId` is set.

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
3. Set `Sef:Mode=Shadow` with the SEF URL and key, restart PAKO.

Pass criteria, per register taking part:

- at least N = 200 consecutive Training shadow sales (non-training PAKO sales shadowed as SEF
  Training coupons),
- spread over at least 3 calendar days,
- zero `SefShadowMismatch` warnings and zero `SefShadowFailed` warnings in that window.

Any mismatch or failure resets the count. Not compared in shadow: coupon type, branch, POS and
the reference number (shadow always sends Training, with no reference, to another branch/POS).

Before cutover, clear the shadow link (`UPDATE pos_registers SET "SefRegisterId" = NULL ...`) on
every register that will be onboarded for real; otherwise Remote onboarding would reuse the shadow
SEF register.

## 3. Numbering seed rule

ATK requires `CouponId` unique per business, and PAKO has already reported coupons for each
branch/POS. The SEF derives the next `CouponId` from the highest `CouponId` of the tenant's SEF
coupons in that branch/POS range, Training included (`SefNumbering`). It knows nothing about PAKO's
`fiscal_documents`.

`:sef_tenant_id` below is the SEF tenant guid, the one passed to `mint-credential --tenant` for the
credential in PAKO's `Sef:ApiKey`. It is not a PAKO company id. `:sef_register_id` is
`pos_registers."SefRegisterId"` of the register being switched.

Rule: for each register switched to Remote, the first SEF `CouponId` must be strictly greater than
the highest PAKO `CouponId` for the same branch/POS, Training coupons included:

```sql
-- PAKO: highest coupon id per branch/POS of a company (Training included)
SELECT s."FiscalBranchNumber" AS branch, r."FiscalPosNumber" AS pos, max(d."CouponId") AS max_coupon_id
FROM fiscal_documents d
JOIN pos_registers r ON r."Id" = d."RegisterId"
JOIN pos_stores s ON s."Id" = r."StoreId"
WHERE d."CompanyId" = :company_id
GROUP BY s."FiscalBranchNumber", r."FiscalPosNumber";
```

```sql
-- SEF: highest coupon id in the branch/POS range of the register being switched.
-- SefNumbering takes the max over the whole tenant range, so every SEF register on that
-- branch/POS counts (a shadow register on the same pair, or another PAKO company's register).
SELECT r."Id" AS sef_register_id, max(c."CouponId") AS max_coupon_id
FROM sef.registers target
JOIN sef.registers r ON r."TenantId" = target."TenantId" AND r."Branch" = target."Branch" AND r."Pos" = target."Pos"
LEFT JOIN sef.coupons c ON c."TenantId" = r."TenantId" AND c."RegisterId" = r."Id"
WHERE target."Id" = :sef_register_id AND target."TenantId" = :sef_tenant_id
GROUP BY r."Id";
```

The SEF has no way to seed this floor today (see blocker (v)). Until it does, the only safe state
is: no register is switched to Remote.

Overlap check before switching (must return no rows): every `CouponId` the SEF holds for the
branch/POS must be above PAKO's maximum, and no SEF coupon may reuse a number PAKO has reported to
ATK. Export the SEF coupon ids of the register to CSV (`\copy (SELECT "CouponId" FROM sef.coupons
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

DailyNumber: the SEF counts its own coupons per register per Kosovo day and starts at 1. Switch a
register before its first sale of a Kosovo calendar day, so the SEF's daily count does not restart
in the middle of a day PAKO already numbered.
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

## 5. Pilot re-onboarding, per register

Pilot on one register of one company, agreed with Erion, before any wider rollout.

1. Close the register's session; check section 4 returns no rows.
2. Record the PAKO maximum `CouponId` for the register's branch/POS (section 3).
3. Clear any shadow link: `SefRegisterId` must be NULL or already point to the real SEF register.
4. Make sure PAKO's process-wide `Sef:ApiKey` is a tenant-wide credential of the SEF tenant
   reserved for this pilot company (blocker (vii)), and that the SEF's
   `SEF_ATK_APPLICATION_ID` is the same application id PAKO uses (`ATK_APPLICATION_ID`); the SEF
   signs with its own configured value.
5. Switch PAKO to `Sef:Mode=Remote` with `Sef:AllowRemote=true` (only after every BLOCKER is closed).
   The mode is process-wide, so every non-training register of every company on that PAKO instance
   goes Remote at once. `[ERION TO CONFIRM: a pilot needs either a dedicated PAKO instance or a per-register switch; the per-register switch does not exist.]`
6. Run `atk-verify` for the register (creates and links the SEF register, returns ATK's
   verification code), then `atk-onboard` with that code and the business name. The SEF generates
   the new key and gets the certificate from ATK; PAKO stores only the public certificate.
7. Verify the SEF numbering floor (section 3) before the first sale.
8. Make one real low-value sale and check: PAKO `fiscal_documents` row with the SEF coupon id, SEF
   coupon state `Accepted` after the outbox run, and only one submission to ATK for that coupon
   (blocker (ii)).
9. Run the order check (section 6) at the end of the first day and daily during the pilot.

## 6. Post-cutover order check

Every PAKO order after the cutover has a coupon, and every SEF coupon has a PAKO order.
`:cutover` is the UTC instant the register was switched.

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

## 8. BLOCKERS: required before `Sef:AllowRemote` may be set in Production

None of these is built. Remote stays behind `Sef:AllowRemote` until each is closed and reviewed.

- **(i) No orphan SEF coupons.** In Remote mode the SEF signs and numbers the coupon before PAKO
  has finished its own checks. `FiscalizeAsync` must run after every PAKO refusal (gift cards,
  serials, loyalty, tickets, memberships, lock dates, the final `SaveChanges`), or a SEF
  void/reconciliation path must exist. Today a sale PAKO refuses after the SEF signed leaves a
  signed, numbered SEF coupon that the SEF outbox still sends to ATK.
- **(ii) PAKO must stop sending SEF-issued coupons to ATK.** PAKO still stores Remote coupons as
  `AtkStatus.Pending`, and its retry job, the controller's post-commit send and the session-close
  pending check all act on them, while the SEF outbox sends the same signed coupon. A SEF-owned
  status that all three skip, with the ATK status read back from the SEF, is required.
- **(iii) OrderedAt vs coupon IssuedAt.** For an online Remote sale the coupon carries the SEF
  clock (`IssuedAt`) while `pos_orders.OrderedAt` is PAKO's clock, so the two can differ by the call
  latency. A policy is needed (adopt the SEF time for online server-signed orders, or document the
  difference for reports and the ATK books). `[ERION TO CONFIRM: which time is the legal order time?]`
- **(iv) Removing PAKO's own fiscal data is a separate, production-data change.** Dropping
  `pos_registers.EncryptedPrivateKeyPem`, `fiscal_documents` or `PAKO_FISCAL_KEY` from PAKO is not
  part of this plan and needs Erion's explicit go, after the pilot.
- **(v) SEF numbering floor.** The SEF cannot be seeded above PAKO's highest `CouponId` for a
  branch/POS (section 3). A per-register floor (or an import of PAKO's numbers into the SEF) must be
  built and tested before the first real Remote sale.
  `[ERION TO CONFIRM: floor column on sef.registers vs importing PAKO's fiscal_documents into sef.coupons as history.]`
- **(vi) Per-register or per-company switch.** `Sef:Mode` is process-wide; a pilot of one register
  is only possible on a dedicated PAKO instance until a narrower switch exists.
- **(vii) Tenant isolation between PAKO companies.** One process-wide `Sef:ApiKey` means one SEF
  tenant for every PAKO company on the instance. Branch/POS pairs and coupon ids then collide across
  companies (two companies can both have branch 1 / POS 1), and the SEF numbers them from one shared
  range. A design decision is required before any multi-company Remote use:
  option A, one SEF tenant per PAKO company, with a per-company encrypted credential stored in PAKO;
  option B, the NUI in the SEF register identity (unique `(TenantId, BusinessId, Branch, Pos)`,
  coupon ids unique per `(TenantId, BusinessId)`, `BusinessId` in `RegisterResponse`). Until it is
  decided, a Remote pilot is limited to ONE company per PAKO instance and per SEF tenant.
  `[ERION TO CONFIRM: option A or B, and the one-company pilot limit.]`
- **(viii) Till-signed (offline) coupons on a Remote register.** Remote onboarding replaces
  `pos_registers.CertificatePem` with the SEF certificate, so a till-signed coupon then fails
  `PosFiscalSignatureInvalid` and the 48 h offline path stops working for that register. If a register
  is linked without replacing the certificate instead, the till's numbering and `SefNumbering` draw
  from the same branch/POS range and ATK receives duplicate `CouponId`s. Rule until Plans 3/5: a
  Remote register accepts no till-signed coupons.
- **(ix) Resend after a crash.** The SEF resends a coupon when it crashed between ATK accepting it and
  saving the result. This assumes ATK treats a repeated `CouponId` idempotently.
  `[ERION TO CONFIRM with ATK: unverified.]`
- **(x) Rejected-coupon queue.** Rejected coupons need a human queue; there is no endpoint yet
  (`CouponDispatcher.ListRejectedAsync` is unused). It must exist before Remote goes live.
- **(xi) Register link integrity.** `pos_registers.SefRegisterId` has no unique index, and PAKO's
  branch, POS and NUI stay editable after linking (the SEF keeps the old values).
- **(xii) SEF hardening.** `sef.audit_events` is write-once but not hash-chained; API credentials have
  no expiry and no `LastUsedAt`; failed authentication is not rate limited.

## 9. The lifted SEF repository

`~/dev/sef` is a local lifted copy of `sef/` with its history preserved (`git subtree split -P sef`,
branch `sef-lift` at `e975473`, lifted from worktree commit `d16dda0`; the new repository's own
commit on top is `59dbf94`). It has no remote. The in-repo `sef/` stays the source of truth until
the PAKO side switches to consuming SEF as a package or a submodule
`[ERION TO CONFIRM: package or submodule, and when]`. Until then any change must be mirrored in both.
Already diverged in the lifted copy only: neutral wording of the PAKO mentions in `Sef.Fiscal.Xk`
comments and two key-store tests, and the test connection variable `SEF_TEST_POSTGRES_CONNECTION`
(the in-repo tests read `PAKO_TEST_POSTGRES_CONNECTION`).

Status after the final fix wave: `~/dev/sef` (HEAD `49794f8`) is one SEF code commit behind the in-repo
`sef/`. Re-apply there: `62256e7` (audit events `RegisterCreated`, `CertificateUploaded`,
`CouponRetried`) and the `sef/README.md` audit-events sentence from the docs commit that follows it.
`5b41d32` (credential CLI usage text) and the README key-requirement line are already mirrored.
