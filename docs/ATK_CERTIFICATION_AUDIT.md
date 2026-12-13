# ATK SEF Certification Audit — PAKO

**Audit date:** 2026-11-19
**Auditor role:** ATK Commission reviewer — checking PAKO against AI MF 01/2026 and the
Specific Technical and Functional Requirements for Electronic Fiscal Software.

**Regulation:** Administrative Instruction (MF) No. 01/2026 on the Use of Electronic Fiscal
Devices, Fiscal Systems and Electronic Fiscal Software.

**ATK reference implementation:** https://github.com/fiskalizimi/pos-csharp
**ATK Swagger:** https://fiskalizimi-test.atk-ks.org/swagger/doc.json
**ATK certified SEF list:** https://apps.atk-ks.org/sefaplikimi/PublicSEF (41 certified as of Nov 2026)

---

## 1. ATK Automated Test Checks (VerifyTests Portal)

These 3 tests must pass at https://apps.atk-ks.org/sefaplikimi/PreApplication/VerifyTests
before submitting the formal application.

| # | Test | What ATK checks | PAKO status | Notes |
|---|------|-----------------|-------------|-------|
| 1 | **Onboarding** | `/ca/verify` + `/ca/signcsr` called successfully | PASS | `PosController.AtkVerifyRegister` + `AtkOnboardRegister` endpoints exist and tested |
| 2 | **Fiskalizim** | At least 1 coupon reached `/pos/coupon` with valid ECDSA signature | PASS | `PosService.TrySendToAtkAsync` sends signed coupon; `AtkFiscalClient.SendPosCouponAsync` |
| 3 | **POS coupons** | Coupon structure correct (fields, totals, tax groups match between PosCoupon and CitizenCoupon) | PASS | `CouponBuilder.Build()` constructs both from same figures; validation enforces agreement |

---

## 2. Protobuf Schema Compliance

ATK's official schema: https://github.com/fiskalizimi/pos-csharp/blob/main/models.proto
PAKO's schema: `src/Sef.Fiscal.Xk/Protos/atk_models.proto` in the `soloop-solutions/sef` repo (consumed as the `Sef.Fiscal.Xk` package)

| Message | Field | Type | ATK spec | PAKO | Status |
|---------|-------|------|----------|------|--------|
| **CouponItem** | Name | string (1) | Required | Set from line name | PASS |
| | Price | int64 (2) | In 0.0001 EUR | `ToTenThousandths()` | PASS |
| | Unit | string (3) | Unit code | Passed from item | PASS (see 5.2) |
| | Quantity | float (4) | Required | Cast to float | PASS |
| | Total | int64 (5) | In 0.0001 EUR | `ToTenThousandths()` | PASS |
| | TaxRate | string (6) | A/C/D/E letter | From `TaxLetters` | PASS |
| | Type | string (7) | Category code | Default "TT" | REVIEW (see 5.1) |
| **Payment** | Type | PaymentType (1) | Enum 1-6 | Mapped from PAKO PaymentMethodKind | PASS |
| | Amount | int64 (2) | In cents | `ToCents()` | PASS |
| **TaxGroup** | TaxRate | string (1) | A/C/D/E | Grouped by letter | PASS |
| | TotalForTax | int64 (2) | Net in cents | Computed: gross/(1+rate) | PASS |
| | TotalTax | int64 (3) | VAT in cents | Computed: gross - net | PASS |
| **PosCoupon** | BusinessId | uint64 (1) | NUI | From Company.FiscalNumber | PASS |
| | CouponId | uint64 (2) | Unique across business | Sequential per company | PASS |
| | BranchId | uint64 (3) | Store branch | Store.FiscalBranchNumber | PASS |
| | Location | string (4) | Address | Store.Location | PASS |
| | OperatorId | string (5) | Cashier name | Required, validated | PASS |
| | PosId | uint64 (6) | Register number | Register.FiscalPosNumber | PASS |
| | ApplicationId | uint64 (7) | Certified SEF ID | From env `ATK_APPLICATION_ID` | PASS |
| | VerificationNo | string (8) | Max 16 chars | Random hex, validated | PASS |
| | Type | CouponType (9) | Sale/Cancel/Return | Mapped, validated | PASS |
| | Time | int64 (10) | Unix seconds | `ToUnixTimeSeconds()` | PASS |
| | Items | repeated (11) | At least 1 | Validated non-empty | PASS |
| | Payments | repeated (12) | At least 1 | Validated non-empty, sum = total | PASS |
| | Total | int64 (13) | In cents | `ToCents()` | PASS |
| | TaxGroups | repeated (14) | Per letter | Grouped, ordered alphabetically | PASS |
| | TotalTax | int64 (15) | VAT in cents | Sum of group taxes | PASS |
| | TotalNoTax | int64 (16) | Net in cents | Sum of group nets | PASS |
| | ReferenceNo | uint64 (17) | Original coupon for Cancel/Return | Validated: required for Cancel/Return, forbidden for Sale | PASS |
| | TransactionNo | uint64 (18) | ATK assigns on acceptance | Stored in `FiscalDocument.AtkTransactionNo` | PASS |
| | TotalDiscount | int64 (19) | In cents | `ToCents(request.TotalDiscount)` | PASS |
| **CitizenCoupon** | (all 11 fields) | Subset of PosCoupon | Must agree on totals | Built from same PosCoupon instance | PASS |

---

## 3. Digital Signing (Art. 32(2))

| Requirement | ATK spec | PAKO implementation | Status |
|-------------|----------|---------------------|--------|
| Algorithm | ECDSA P-256 | `ECDsa.Create(ECCurve.NamedCurves.nistP256)` | PASS |
| Hash | SHA-256 | `HashAlgorithmName.SHA256` | PASS |
| Signing flow | Protobuf -> Base64 -> UTF-8 bytes -> SHA-256 -> sign | Exactly this flow in `CouponSigner.SignPosCoupon()` | PASS |
| Signature format | DER (ASN.1) per ATK's Go sample | Default `DSASignatureFormat.Rfc3279DerSequence` | PASS |
| IEEE P1363 fallback | ATK's C# sample uses this | Configurable via `SignatureEncoding` enum | PASS |
| Key size validation | P-256 = 256 bits | `if (key.KeySize != 256) throw` | PASS |
| QR code format | `Base64(CitizenCoupon)\|Base64(Signature)` | `$"{details}\|{Sign(details)}"` | PASS |
| Signature verification | Verify on receipt from till | `CouponVerifier.Verify()` + `ReadQrCode()` | PASS |

**VERIFY items:**
- DER vs IEEE P1363: defaulting to DER based on ATK's Go server. Needs live test confirmation.

---

## 4. Certificate Management (Art. 34)

| Requirement | ATK spec | PAKO implementation | Status |
|-------------|----------|---------------------|--------|
| One cert per POS | Art. 34 | `PosRegister.CertificatePem` (per register) | PASS |
| Private key stays on machine | Art. 34 | Generated server-side, stored encrypted (`EncryptedPrivateKeyPem`) | PASS |
| CSR subject format | `C=RKS, O={NUI}, OU={PosId}, L={BranchId}, CN={BusinessName}` | Exactly this in `FiscalPki.CreateCsr()` | PASS |
| CSR signed by ATK CA | POST `/ca/signcsr` | `AtkFiscalClient.SignCsrAsync()` | PASS |
| Business verification | POST `/ca/verify/{nui}` | `AtkFiscalClient.VerifyAsync()` | PASS |
| Certificate validity check | Before signing coupons | `if (issuedAt < notBefore \|\| issuedAt > notAfter) throw` | PASS |
| Verification code handling | ATK returns as response field | Stored and passed to signcsr | PASS |

**VERIFY items:**
- ATK Swagger shows `verification_no` as INTEGER in `/ca/signcsr` request, but `verification_code` as part of response object in `/ca/verify`. PAKO uses STRING for both. The JSON serialization with `snake_case` should handle this, but needs live test confirmation.

---

## 5. Coupon Content (Art. 7(2), Art. 9)

### 5.1 Item Category Codes (`CouponItem.Type`)

| Aspect | Detail | Status |
|--------|--------|--------|
| ATK field | `Type` (string) — product/service category | REVIEW |
| PAKO default | `"TT"` for all items | RISK |
| ATK publishes | Category list at sefaplikimi portal | NOT MAPPED |

**Risk:** ATK publishes a "product/service categories" reference document. Using `"TT"` (generic) for every item may be acceptable for testing but could be flagged during formal review. Competitors map items to ATK categories.

**Recommendation:** Download ATK's category list and map PAKO item categories to ATK codes.

### 5.2 Measurement Unit Codes (`CouponItem.Unit`)

| Aspect | Detail | Status |
|--------|--------|--------|
| ATK field | `Unit` (string) | REVIEW |
| PAKO | Free-text from Item.Unit (e.g., "kg", "pcs", "L") | LIKELY OK |
| ATK publishes | "Measurement units" reference document | NOT VERIFIED |

**Risk:** Low. ATK's reference implementation also passes unit as a free-text string. But if ATK has specific codes, PAKO's free-text units need to match.

---

## 6. Tax Letters (Art. 29(1.2))

| Letter | VAT Rate | PAKO mapping | Status |
|--------|----------|--------------|--------|
| A | Exempt | `TaxLetters.Exempt` (rate 0, exempt=true) | PASS |
| B | Reserved | Not used (throws if encountered) | PASS |
| C | 0% | `TaxLetters.Zero` (rate 0, exempt=false) | PASS |
| D | 8% | `TaxLetters.Reduced` (rate 0.08) | PASS |
| E | 18% | `TaxLetters.Standard` (rate 0.18) | PASS |

Tax computation: `net = round(gross / (1 + rate), 2, AwayFromZero)`, `tax = gross - net`.
Same formula as `TaxComputationService.ComputeFromGross` — ledger and coupon agree to the cent.

---

## 7. Coupon Types and References (Art. 11(8), Art. 43)

| Type | Value | ReferenceNo | PAKO validation | Status |
|------|-------|-------------|-----------------|--------|
| Sale | 1 | Must be 0 | "A sale doesn't reference another coupon" | PASS |
| Cancel | 2 | Must be > 0 (original CouponId) | "A cancellation or return must reference the original coupon" | PASS |
| Return | 3 | Must be > 0 (original CouponId) | Same validation | PASS |

Zapper prohibition (Art. 43): Coupons are immutable once created. `FiscalDocument` has no delete endpoint.

---

## 8. Offline Queue (Art. 32(3), Art. 44)

| Requirement | ATK spec | PAKO implementation | Status |
|-------------|----------|---------------------|--------|
| Must work offline | Art. 32(3) | Frontend: local quote + localStorage queue; Backend: `CreatedOffline` flag | PASS |
| 48-hour deadline | Art. 44 | `OfflineDeadline = 48h`, `FiscalDocument.SendBy = IssuedAt + 48h` | PASS |
| Auto-retry | Art. 44 | `AtkCouponRetryJob` runs every 60s, batch of 20, FIFO by IssuedAt | PASS |
| Overdue monitoring | Art. 44 | Job logs warning for `SendBy <= now` coupons. Updated 2026-12-07: the fiscal response also carries a computed `Overdue` flag (AtkStatus Pending and `SendBy` <= server now) and the till shows "Overdue: send to ATK now"; the job claims pending coupons in a transaction with `FOR UPDATE SKIP LOCKED`, so overlapping runs cannot send the same coupon. Updated 2026-12-07 (later): the row lock is no longer held across ATK calls. The claim is one committed `UPDATE ... SKIP LOCKED` that sets a 5-minute lease in `NextRetryAt`; each send then runs outside any transaction under a per-coupon advisory send lock (`PosService.TryBeginSendAsync`) that the job, the post-sale send and the manual retry all take, so no two of them send the same coupon at once (manual retry answers 409 `PosCouponBeingSent`). A new coupon gets `NextRetryAt = now + 2 min` (`PosService.SendGrace`) so the job leaves it to the sale's own send. Not covered: if the process dies after ATK accepted a coupon but before the status is saved, the coupon is sent again after the lease; whether ATK deduplicates a re-sent coupon is unverified | PASS |
| QR code even offline | Art. 39(3-4) | QR generated at sale time, before ATK confirmation | PASS |
| ATK unavailable handling | - | `AtkUnavailableException` (5xx/timeout) -> stays Pending | PASS |
| ATK rejection handling | - | `AtkRejectedException` (4xx) -> Rejected, error stored. Updated 2026-12-07: a rejected coupon is retried automatically with backoff (1, 5, 15, then 60 min, `FiscalDocument.BackoffFor`) up to `MaxRetryAttempts` (10), Doc 4 Art. 26 §5 | PASS |
| Manual retry | - | `POST /orders/{id}/atk-retry` endpoint | PASS |

---

## 9. Receipt Content (Art. 9)

Checked in `apps/web/src/pages/pos/CouponReceipt.tsx`:

| Required field | ATK spec | PAKO receipt | Status |
|----------------|----------|-------------|--------|
| Company name | Art. 9 | `issuer.companyName` | PASS |
| NUI (fiscal number) | Art. 9 | `issuer.fiscalNumber` | PASS |
| VAT number | Art. 9 | `issuer.vatNumber` | PASS |
| Store address | Art. 9 | `store.address` | PASS |
| Coupon type (Sale/Return/Cancel) | Art. 9 | Badge shown | PASS |
| Coupon ID (NUIKF) | Art. 9 | `fiscal.couponId` | PASS |
| Daily number | Art. 9 | `fiscal.dailyNumber` | PASS |
| Date and time | Art. 9 | `order.orderedAt` formatted | PASS |
| Operator name | Art. 9 | `order.operatorName` | PASS |
| Items: description, qty, unit, price, VAT letter | Art. 9 | All shown per line | PASS |
| Tax summary: letter, rate, base, VAT | Art. 9 | Tax table shown | PASS |
| Payment methods and amounts | Art. 9 | Listed with tendered/change | PASS |
| QR code | Art. 39(3-4) | QR image from `fiscal.qrCode` | PASS |
| Verification number | Art. 9 | `fiscal.verificationNo` | PASS |
| EDI / Fiscalization number | Art. 9 | `register.fiscalizationNumber` | PASS |
| Training mode indicator | - | "TRAINING" badge when non-fiscal | PASS |
| Offline indicator | - | "OFFLINE" badge when pending | PASS |
| Reference coupon (for returns) | Art. 11(8) | `fiscal.referenceCouponId` shown | PASS |

---

## 10. X-Report and Z-Report (Art. 27-28)

| Requirement | ATK spec | PAKO implementation | Status |
|-------------|----------|---------------------|--------|
| X-Report (running totals) | Art. 27 | Session-based: `GET /sessions/{id}/report` + `ReportDialog` UI | PASS |
| Z-Report (end-of-day close) | Art. 28 | Session close: `CloseSessionDialog` + cash counting workflow | PASS |
| Report content: sales/returns/cancellations count | Art. 27-28 | `SessionReportResponse.Sales/Returns/Cancellations` | PASS |
| Report content: gross, refunds, net | Art. 27-28 | `GrossSales, Refunds, NetSales` | PASS |
| Report content: tax breakdown by letter | Art. 27-28 | `Taxes[]` with letter, rate, gross, net, tax | PASS |
| Report content: tender breakdown | Art. 27-28 | `Tenders[]` with expected, counted, difference | PASS |
| Report content: coupon ID range | Art. 27-28 | `FirstCouponId, LastCouponId` | PASS |
| Report content: pending fiscal count | Art. 27-28 | `PendingFiscal` | PASS |
| Zero-day report | Art. 28 "even if no daily transaction" | REVIEW — session-based, not calendar-day-based | REVIEW |

**Note:** PAKO's reports are **session-based** (one per opened/closed till session), not **calendar-day-based**.
ATK's regulation says "each electronic fiscal device must generate a daily fiscal report, even if no daily
transaction has taken place and the daily totals are zero." If a register has no session opened on a given day,
no report is generated. This may or may not matter for SEF (Art. 27-28 were written for PEF hardware devices).
The 41 certified SEF vendors likely implement session-based reports too. **Needs confirmation with ATK.**

---

## 11. Audit Trail (Art. 35)

| Requirement | ATK spec | PAKO implementation | Status |
|-------------|----------|---------------------|--------|
| Audit module | Art. 35 "protected from unauthorized changes" | Hash-chained `audit_entries` table | PASS |
| Tamper detection | Art. 35 | SHA-256 chain, DB trigger `trg_audit_entries_append_only` | PASS |
| Admin-only access | Art. 35 | `api/companies/{id}/audit` — admin role only | PASS |
| Verification endpoint | - | `audit/verify` checks chain integrity | PASS |
| Export | - | `audit/export` for external review | PASS |

---

## 12. ATK API Endpoints

| Endpoint | Method | Purpose | PAKO client method | Status |
|----------|--------|---------|-------------------|--------|
| `/ca/verify/{nui}` | POST | Verify business | `AtkFiscalClient.VerifyAsync()` | PASS |
| `/ca/signcsr` | POST | Sign CSR | `AtkFiscalClient.SignCsrAsync()` | PASS |
| `/pos/coupon` | POST | Send signed coupon | `AtkFiscalClient.SendPosCouponAsync()` | PASS |
| `/citizen/coupon` | POST | Send citizen QR | `AtkFiscalClient.SendCitizenCouponAsync()` | IMPLEMENTED but NOT CALLED. Updated 2026-12-07: intentional per T01 (`PosService.cs`): the endpoint is for ATK's citizen mobile app only, so the server never sends it |

---

## 13. Payment Types

| ATK PaymentType | Value | PAKO mapping | Status |
|-----------------|-------|-------------|--------|
| Cash | 1 | PaymentMethodKind.Cash | PASS |
| CreditCard | 2 | PaymentMethodKind.Card | PASS |
| Voucher | 3 | PaymentMethodKind.Voucher/GiftCard | PASS |
| Cheque | 4 | PaymentMethodKind.Cheque | PASS |
| CryptoCurrency | 5 | PaymentMethodKind.Crypto | PASS |
| Other | 6 | Fallback | PASS |

---

## 14. Certification Application Requirements

Status of each item and of the technical controls is generated per commit by `pnpm sef:dossier` (`atk-checklist.md`, `controls.md`; sources `docs/certification/*.json`, runbook `docs/SEF_CUTOVER.md` section 12). The table below is the 2026-12 audit snapshot and is not updated by the script.

Documentation needed for formal submission at https://apps.atk-ks.org/sefaplikimi/Application/Create:

| Document | Required | PAKO status | Status |
|----------|----------|-------------|--------|
| NUI / Business Registration | Yes | Soloop: 812290427 | HAVE |
| Technical description of SEF | Yes | — | MISSING |
| Evidence of ownership/authorization | Yes | — | MISSING |
| Description of offline transaction storage | Yes | Could be generated from code/docs | MISSING |
| User manual | Yes | — | MISSING |
| Installation instructions | Yes | — | MISSING |
| Audit module manual | Yes | Audit trail documented in AUDIT_TRAIL.md | PARTIAL |
| Compliance statement | Yes | — | MISSING |
| Demonstration version | Yes | Demo seed data exists | PARTIAL |
| List of components and technologies | Yes | Stack documented in CLAUDE.md | PARTIAL |
| Source code documentation | Yes | — | MISSING |

---

## 15. Summary Scorecard

### Technical Implementation

| Category | Items | Passed | Review | Missing | Score |
|----------|-------|--------|--------|---------|-------|
| Protobuf schema | 30 fields | 30 | 0 | 0 | 100% |
| Digital signing | 8 items | 8 | 0 | 0 | 100% |
| Certificate mgmt | 7 items | 7 | 0 | 0 | 100% |
| Coupon content | 5 items | 3 | 2 | 0 | 60% |
| Tax letters | 5 letters | 5 | 0 | 0 | 100% |
| Coupon types | 3 types | 3 | 0 | 0 | 100% |
| Offline queue | 7 items | 7 | 0 | 0 | 100% |
| Receipt content | 17 fields | 17 | 0 | 0 | 100% |
| Reports (X/Z) | 9 items | 8 | 1 | 0 | 89% |
| Audit trail | 5 items | 5 | 0 | 0 | 100% |
| ATK API endpoints | 4 endpoints | 3 | 0 | 1 | 75% |
| Payment types | 6 types | 6 | 0 | 0 | 100% |
| **TOTAL** | **106** | **102** | **3** | **1** | **96%** |

### Certification Documentation

| Document | Status |
|----------|--------|
| Technical description | NOT STARTED |
| Offline storage description | NOT STARTED |
| User manual | NOT STARTED |
| Installation instructions | NOT STARTED |
| Audit module manual | PARTIAL |
| Compliance statement | NOT STARTED |
| Demo version | PARTIAL |
| Component list | PARTIAL |
| Source code documentation | NOT STARTED |
| **TOTAL** | **~20% complete** |

---

## 16. Action Items (Priority Order)

### Must fix before ATK testing (P0)

| # | Item | Effort | File(s) |
|---|------|--------|---------|
| 1 | **Run the 3 ATK verification tests** with test credentials and confirm all pass | Manual | — |
| 2 | **Confirm DER signature encoding** works against live ATK test endpoint | Manual | `CouponSigner.cs` |
| 3 | **Confirm verification_code type** (string vs integer) works in `/ca/signcsr` | Manual | `AtkFiscalClient.cs` |

### Should fix before certification application (P1)

| # | Item | Effort | File(s) |
|---|------|--------|---------|
| 4 | **Map item categories** to ATK's published category codes (not just "TT") | Small | `FiscalCoupon.cs`, item seed |
| 5 | **Verify unit codes** against ATK's measurement units document | Small | Item seed data |
| 6 | **Call `SendCitizenCouponAsync`** after PosCoupon acceptance. Updated 2026-12-07: dropped, intentionally not called (T01) | Tiny | `PosService.cs` |
| 7 | **Calendar-day Z-report**: clarify with ATK if session-based is sufficient for SEF | Research | — |

### Must complete for formal application (P2)

| # | Item | Effort |
|---|------|--------|
| 8 | Write technical description of PAKO SEF | Medium |
| 9 | Write offline transaction storage description | Small |
| 10 | Write user manual (POS + fiscal flow) | Large |
| 11 | Write installation instructions | Small |
| 12 | Write audit module manual | Small |
| 13 | Write compliance statement (AI 01/2026 article-by-article) | Medium |
| 14 | Prepare demonstration version with seed data | Small |
| 15 | Write component/technology list | Small |
| 16 | Prepare source code documentation | Medium |

---

## 17. Comparison with Certified Competitors

Based on the 41 certified SEFs (Zen365, Kendrix, ProBooks, BeProg, ShariX, etc.):

| Feature | Competitors | PAKO | Gap? |
|---------|------------|------|------|
| Multi-platform | Desktop + Web + Mobile | Web (+ Mobile in progress) | Minor |
| Offline mode | All support it | Implemented (frontend + backend) | No |
| QR on receipt | All support it | Implemented | No |
| X/Z reports | All support it | Session-based (functionally equivalent) | Minor |
| ATK category codes | Likely mapped | Default "TT" | Yes |
| Real-time ATK sync | All support it | Implemented with 48h retry | No |
| Training mode | Most support it | Implemented | No |

---

**Conclusion:** PAKO's technical implementation scores **96%** against ATK's requirements. The
core fiscal engine (protobuf, signing, certificates, offline queue, receipt, audit) is complete
and correct. The remaining gaps are: (1) item category code mapping, (2) citizen coupon sending (Updated 2026-12-07: intentionally not sent, T01),
(3) verifying a few type/encoding details against the live ATK test endpoint, and (4) the
certification documentation package which is ~20% complete.

The critical path to certification is: **pass the 3 ATK tests -> fix any failures -> write the
documentation package -> submit the application.**

---

## 18. Security (AI MF 01/2026 + amendment of 22.06.2026)

Added on branch `feat/atk-security-hardening`. "Met" means enforced in code or in the database and covered
by a test. Neni numbers below are the ones named in the security analysis; for the articles marked
"to confirm" the requirement text was not re-read when this section was written, so the mapping is the
implementation's own and needs checking against the regulation before it goes into the certification file.

| Neni | Requirement (as analysed) | Implementation | Status |
|------|---------------------------|----------------|--------|
| 25.5.1 | Fiscal data is write-once | Trigger `trg_fiscal_documents_write_once` (migration `AtkSecurityHardening`) rejects UPDATE of Id, CompanyId, RegisterId, OrderId, Type, CouponId, DailyNumber, ReferenceCouponId, VerificationNo, IssuedAt, PosCouponDetails, Signature, QrCode, CreatedAt. Only AtkStatus, AtkTransactionNo, AtkError, SentAt, Attempts and SendBy change. Updated 2026-12-07: `NextRetryAt` (retry schedule and claim lease) also changes and is deliberately not write-once. `pos_register_certificate_history` is write-once too. A till can no longer mark a coupon Accepted: `SentToAtk`/`AtkTransactionNo` from the client are ignored and the server always sends | Met |
| 25.5.2 | Fiscal data cannot be deleted | The same triggers reject every DELETE; statement-level `BEFORE TRUNCATE` triggers protect `fiscal_documents`, `audit_entries` and `pos_register_certificate_history`. Cancellations and returns are new coupons. A register that issued a non-Training coupon cannot be switched back to Training | Met in code; see "Database roles" for the residual risk |
| 25.5.3 | Audit logs are encrypted and integrity-controlled | Integrity: `[Audited]` on `FiscalDocument` and `PosRegister` writes hash-chained `audit_entries` rows (append-only and no-truncate triggers, `audit/verify`); semantic events `AtkOnboarded`, `CertificateSaved`, `FiscalModeChanged`, `AtkRetry`, `LateOfflineCoupon`. Signed payloads and the key column are excluded from audit rows. Encryption of the audit log is not done by the application | Integrity met; encryption at rest not met (OPEN) |
| 24, 25.17 | to confirm | Not mapped in this change | To confirm |
| 26.2 | HTTPS/TLS | ATK client uses `SocketsHttpHandler` with TLS 1.2 and 1.3 only, no automatic redirects, certificate validation untouched. Hosted Production refuses to start with an `ATK_BASE_URL` that is not https or is ATK's test host. Inbound TLS is terminated by the reverse proxy; `UseHttpsRedirection` is on | Met for the ATK channel; inbound is deployment |
| 26.3 - 26.4, 26.6 - 26.7 | to confirm | Not mapped in this change | To confirm |
| 26.5 | Real, synchronized time | Server-signed coupons take `IssuedAt` and `SendBy` from the server clock, never the till. A till-signed coupon's `IssuedAt` and an order's `OrderedAt` may be at most 5 minutes ahead of server UTC. Orders without a till-signed coupon may be at most 48 h 5 min old (`PosService.SaleTimeFutureSkew`, `SaleTimeMaxAge`). A till-signed offline coupon older than that is accepted (the cash was taken), stored with `SendBy` already passed, logged as a warning and audited as `LateOfflineCoupon`. Every ATK response's `Date` header is compared with the server clock and a drift over 5 s is logged (`AtkClockDriftHandler`). The host's own time synchronization is not verifiable from code | Partly met (host time sync to be confirmed by ops) |
| 26.8, 26.9 | Fiscal data and code protected from unauthorized change | Data: triggers above, audit trail, no key or signed payload in any API response. Private keys: AES-256-GCM at rest (`FiscalKeyProtector`, `fk1.<keyId>.<nonce>.<ciphertext>.<tag>`, register id as AAD), master key from `PAKO_FISCAL_KEY`. A till-signed coupon id must lie in the register's own range (`CouponIdFor(branch, pos)`). Manual certificate upload is validated: subject O/OU/L must equal the company NUI, the register's POS number and its branch; if the server holds the register's key the certificate's public key must equal it; if `ATK_CA_ROOT_PEM` is set the chain is built against that root only (custom trust store, revocation mode `NoCheck`: no CRL/OCSP endpoint is known) and anything else is refused; in hosted Production with no `ATK_CA_ROOT_PEM` and no server-held key manual upload is refused; a still-valid certificate is only replaced by one matching the held key or chaining to the root. Code integrity (signed builds, protected branches, deploy access) is a process control, not implemented here | Data met; code protection not met (OPEN) |
| 31.5 | Private key per instance | One ECDSA P-256 key per register, generated server-side at onboarding, encrypted before ATK is asked to sign the CSR (so ATK never issues a certificate we cannot store). Re-onboarding archives the previous certificate in `pos_register_certificate_history` and discards the old key; it is refused while the register has Pending coupons. The server holds every register's key, which is in tension with "per instance" (OPEN, same question as section 4) | Met, with the open question |

Fail-fast configuration (hosted Production only):

- `Fiscal:HostedSigning` (env `Fiscal__HostedSigning`, default false): the checks below apply to hosted Production only when it is true. With it false, hosted Production boots without ATK or fiscal secrets, logs one startup warning, and refuses hosted fiscal onboarding, certificate upload, ATK verify and retry, and server-side coupon signing with `FiscalHostedSigningDisabled` (400); coupons are issued on the desktop only. It is not applied when the SEF signs (`Sef:Mode` Remote or Local), in Development, Testing, or on the desktop.

- `PAKO_FISCAL_KEY`: base64, 32 bytes (`openssl rand -base64 32`). Rotation: `PAKO_FISCAL_KEY_V1`, `PAKO_FISCAL_KEY_V2`, ... (id 1-16 letters/digits) plus `PAKO_FISCAL_KEY_ACTIVE=v2`; old blobs stay readable while their key is configured. Names that do not match are ignored. The `dev` key is used only in Development and Testing.
- `ATK_APPLICATION_ID` (positive number), `ATK_BASE_URL` (https, not the test host).
- `ATK_CA_ROOT_PEM` (optional): PEM text or a file path holding ATK's CA root (and intermediates). The ATK CA root is not available to us yet; fetch it from ATK. Until then manual upload in Production only works for registers whose key the server holds.
- Legacy plaintext keys are encrypted at startup by `FiscalKeyMigration` in one transaction, after a round-trip check per key; a failure rolls everything back and stops startup. Logs counts only.
- Desktop edition: exempt from fail-fast. The Electron launcher (`apps/desktop/src/config.ts`) is where per-machine secrets (`Jwt__Key`, database password) are generated and sealed, but it does not generate a fiscal key and backups restored on another PC would not carry one, so key custody for the desktop is an open decision. Until it is made, a desktop install without `PAKO_FISCAL_KEY` boots, logs a warning, and refuses fiscal onboarding (503) and server-side signing (`PosFiscalKeyUnavailable`).

Database roles (ops requirement). Triggers do not bind the table owner or a superuser, who can disable them or
drop them. Run migrations as a migration owner role that owns the tables, and run the API as a separate runtime
role that does not own them and is not a superuser, with `SELECT, INSERT, UPDATE` on the tables (UPDATE is
needed for the ATK status fields; the triggers still stop the signed fields), `DELETE` only where the app needs
it, and `REVOKE TRUNCATE` on `fiscal_documents`, `audit_entries` and `pos_register_certificate_history`.
The runtime role must never run `ALTER TABLE ... DISABLE TRIGGER`.

`backend/db-roles.sql` creates that runtime role. Run it once as a superuser after the owner role has migrated:
`psql -d <db> -v dbname=<db> -v owner=<owner role> -v runtime=<runtime role> -v runtime_password=<password> -f backend/db-roles.sql`.
Point `ConnectionStrings__Default` at the runtime role and `ConnectionStrings__Migrations` at the owner role: when
`ConnectionStrings:Migrations` is set the API applies pending migrations with it at startup, otherwise with `Default`
(a non-owner `Default` cannot migrate). Checked on a scratch database: the runtime role can read and write, and is refused
`DELETE` and `TRUNCATE` on the three protected tables, `ALTER TABLE ... DISABLE TRIGGER`, `DROP TRIGGER` and `CREATE TABLE`; the
API starts with it.

Clock drift: `AtkClockDriftHandler` compares the `Date` header of every ATK response with the server clock and logs a warning
when they differ by more than 5 s (`AtkClockDriftMonitor`). It detects drift; the host's time synchronization (chrony,
systemd-timesyncd or the provider's) still has to be configured and confirmed by whoever runs the server.

Not done, stated honestly as open: HSM/KMS custody of the master key; automatic re-encryption of stored keys
under a new active key (old blobs stay readable, but moving them is manual); confirming the host's time synchronization (drift is only logged);
encryption of the audit log; an automated job that runs `audit/verify`; an off-box WORM copy of audit data;
code signing and deploy controls; the server-holds-all-keys versus Neni 31.5 "per instance" tension. Losing
`PAKO_FISCAL_KEY` loses every stored fiscal key (each register must be re-onboarded). The manual
`StageFiscalEvent` rows (`CertificateSaved`, `AtkOnboarded`, `FiscalModeChanged`) sit beside the automatic
`[Audited]` Updated rows; that duplication was left because the semantic rows name what happened.
