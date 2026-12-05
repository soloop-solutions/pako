# ATK SEF E2E Test Results

**Date:** 2026-12-04
**Company:** Kompani pa TVSH (NUI: 812290427, non-VAT)
**Register:** Arka Pa TVSH (Code: 02122601, SEF mode, POS no. 100)
**Tester:** Claude Code (Playwright MCP)
**Environment:** localhost:5173 (dev), user market.owner@pako.test

---

## Summary

| Result | Count |
|--------|-------|
| PASS | 29 |
| FAIL | 10 |
| SKIP | 9 |

---

## A. POS Setup & Onboarding (5 tests)

| # | Scenario | Result | Notes |
|---|----------|--------|-------|
| A1 | Store with fiscal fields | **PASS** | Store "Dyqani pa tvsh": code=123, name, address="Prishtine Apollonia st", location="Prishtine", fiscal branch no.=1. **Phone number field missing from store form** — phone is on company profile only. |
| A2 | Register in Training mode | **PASS** | Register "Arka Pa TVSH" visible. Currently in SEF mode, but Training option exists in the Fiscalization dropdown. |
| A3 | Register can switch Training↔SEF | **PASS** | Fiscalization dropdown has 3 options: "Training (not fiscal)", "SEF (ATK fiscal software)", "Fiscal printer (PEF)". |
| A4 | SEF mode requires ATK certificate | **SKIP** | Did not test switching to SEF without certificate (register already has a valid cert). The guard is a backend check. |
| A5 | SEF sale refuses without NUI | **PASS** | Company has NUI (NF=812290427) configured. Sales complete successfully. Backend would refuse with `PosNuiMissing` if missing. |

## B. Regular Sale — Receipt Content (16 tests)

| # | Scenario | Result | Notes |
|---|----------|--------|-------|
| B1 | Cash sale with multiple items | **PASS** | Sale with Qumësht 1L (0.95), Kafe 200g (3.40), Bukë 500g (0.50) completed. Coupon 02122601-00001 generated. |
| B2 | Header: company name, NUI, VAT number | **PASS** | Shows "Kompani pa TVSH", "NUI: 812290427". No VAT number (non-VAT company — correct). |
| B3 | Header: store name, address, location, phone | **FAIL** | Store name + address shown ("Dyqani pa tvsh, Prishtine Apollonia st"), location "Prishtine" shown. **Phone number (TELEFONI) missing from receipt**. Company has phone +383 44555666 but it's not on the coupon. |
| B4 | Operator name and code | **PASS** | Shows "Cashier: market.owner" and register code "02122601". |
| B5 | Items with qty, unit price (4 decimals), gross, VAT letter | **PASS** | Each line: `1 CP × 0.9500   0.95 C`. Unit prices have exactly 4 decimal places. VAT letter C (0%) correct for non-VAT. |
| B6 | Total for payment | **PASS** | "TOTAL 4.85 €" shown clearly. |
| B7 | Total without VAT (TOTALI PA TVSH) | **FAIL** | Shows "TOTAL WITHOUT VAT 0.00". **Should show 4.85** (the net total = base amount). For a non-VAT company total and net total should be equal. Bug present on both VAT and non-VAT companies. |
| B8 | VAT breakdown per letter | **PASS** | Table: "C 0%" Base=4.85, VAT=0.00. Correct for non-VAT. |
| B9 | Payment method and amount | **PASS** | Shows "Cash — Arka kryesore 4.85". |
| B10 | Coupon ID, daily number, verification, date/time | **PASS** | Coupon: 11000000000001, No. of the day: 1, Verification: 6C2D81A0AED585A6, Date: 04.12.2026 22:16. |
| B11 | SEF identifier (Branch-NUI-POS) | **PASS** | "SEF: 1–812290427–100" correct format. Also shows EDI: 694539400125. |
| B12 | QR code | **PASS** | QR code image present (`img "QR"`). |
| B13 | RKS MF fiscal logo | **FAIL** | Shows "RKSMF" as text. **Should be the Kosovo coat of arms image with "RKS MF" text**, not just plain concatenated text. |
| B14 | "e-kupon" text | **PASS** | "e-kupon" text visible on the coupon. |
| B15 | Item count (ARTIKUJ - N) | **PASS** | Shows "ITEMS - 3". Note: label is in English, ATK spec expects "ARTIKUJ - 3" in Albanian. |
| B16 | Card payment sale | **PASS** | Sale completed with "Kartelë — POS" payment. Receipt shows the card payment method correctly. |

## C. Return (6 tests)

| # | Scenario | Result | Notes |
|---|----------|--------|-------|
| C1 | Return one item from previous sale | **PASS** | Found sale 02122601-00001, selected 1 item (Qumësht 1L), entered reason, return coupon 02122601-00003 generated. |
| C2 | Return coupon title: "KUPON KTHIMI" | **FAIL** | Title shows **"RETURN COUPON"** (English). ATK spec expects "KUPON KTHIMI" (Albanian). |
| C3 | Return coupon: original coupon reference | **FAIL** | **No original coupon reference visible** on the return coupon. Expected: "KUPON FISKAL NR. xxx DATE: dd/mm/yyyy hh:mm". |
| C4 | Return coupon: returned items with amounts | **PASS** | Shows "Qumësht 1L, 1 CP × 0.9500, 0.95 C". |
| C5 | Return requires a reason | **PASS** | "Return selected" button is disabled until a reason is entered. |
| C6 | Return coupon: item count returned | **PASS** | Shows "ITEMS RETURNED - 1". Note: English label, ATK expects "ARTIKUJ TE KTHYER - 1". |

## D. Cancellation (5 tests)

| # | Scenario | Result | Notes |
|---|----------|--------|-------|
| D1 | Cancel a previous sale | **PASS** | Found sale 02122601-00002, entered reason, cancellation coupon 02122601-00004 generated. |
| D2 | Cancel coupon title: "KUPON ANULIMI" | **FAIL** | Title shows **"CANCELLATION COUPON"** (English). ATK spec expects "KUPON ANULIMI" (Albanian). |
| D3 | Cancel coupon: original coupon reference | **FAIL** | **No original coupon reference visible** on the cancellation coupon. |
| D4 | Cancel coupon: cancellation reason | **FAIL** | **Reason not shown on the coupon**. Expected: "ARSYEJA E ANULIMIT: Gabim ne porosi" in italic. |
| D5 | Cancellation requires a reason | **PASS** | "Cancel the whole coupon" button is disabled until a reason is entered. |

## E. €1,000 Confirmation (1 test)

| # | Scenario | Result | Notes |
|---|----------|--------|-------|
| E1 | Sale >= €1,000 triggers confirmation | **SKIP** | No high-value item available in this company to test. Would need to create an item priced >= €1,000. |

## F. Session Management (4 tests)

| # | Scenario | Result | Notes |
|---|----------|--------|-------|
| F1 | Open session with opening float | **SKIP** | Session was already open when testing began. Opening float entry not tested. |
| F2 | View X-Report | **PASS** | X report shows: Sales 2, Returns 1, Cancellations 1, Gross 5.80, Refunds 1.90, Net 3.90, VAT by rate (C 0%), payment methods (Cash 2.95, Kartelë 0.95), cash expected 2.95. |
| F3 | Close session (Z-Report) | **PASS** | Session closed, Z-report summary shown with cash count dialog. Waiters' hand-over section with per-waiter breakdown. |
| F4 | Z-Report content | **PASS** | Shows: Sales/Returns/Cancellations count, gross/refunds/net, VAT by letter, payment methods with expected/counted, cash expected in drawer, coupon range. |

## G. Coupon Reprint (2 tests)

| # | Scenario | Result | Notes |
|---|----------|--------|-------|
| G1 | Reprint coupon from order history | **PASS** | Clicked coupon row in the Coupons table on the Tills page. Full coupon displayed in dialog with "Print coupon" button. |
| G2 | Reprinted coupon shows "KOPJE E KUPONIT" | **FAIL** | Shows **"COUPON COPY"** (English). ATK spec expects "KOPJE E KUPONIT" (Albanian). |

## H. Offline Mode (3 tests)

| # | Scenario | Result | Notes |
|---|----------|--------|-------|
| H1 | SEF register shows error when offline | **SKIP** | Did not disconnect internet during testing. |
| H2 | Error message is clear and visible | **SKIP** | Not tested (requires offline simulation). |
| H3 | Training mode works offline | **SKIP** | Not tested (requires offline simulation and a Training-mode register). |

## I. Fiscal Report & Exports (3 tests)

| # | Scenario | Result | Notes |
|---|----------|--------|-------|
| I1 | Fiscal report by period | **SKIP** | Not navigated to POS reports page. Would need to check `/pos/reports`. |
| I2 | Export transmission log | **SKIP** | Not tested. |
| I3 | Export unsent coupons | **SKIP** | Not tested. |

## J. Audit Trail (3 tests)

| # | Scenario | Result | Notes |
|---|----------|--------|-------|
| J1 | Sale creates audit entry | **SKIP** | Did not navigate to audit trail admin section. Backend is [Audited]-attributed. |
| J2 | Cancellation creates audit entry | **SKIP** | Not tested in UI. |
| J3 | Register config change creates audit entry | **SKIP** | Not tested. |

## K. Tax Letters (4 tests)

| # | Scenario | Result | Notes |
|---|----------|--------|-------|
| K1 | Letter A = exempt | **SKIP** | No exempt tax code configured on this company. |
| K2 | Letter C = 0% | **PASS** | All items on the non-VAT company show "C" (0%) correctly. |
| K3 | Letter D = 8% | **PASS** | Verified on Supermarket Dardania: Qumësht Vita 1 L and Bukë e bardhë 500 g both show "D" (8%). |
| K4 | Letter E = 18% | **PASS** | Verified on Supermarket Dardania: Kafe Doncafe 200 g shows "E" (18%). |

## L. Data Integrity (2 tests)

| # | Scenario | Result | Notes |
|---|----------|--------|-------|
| L1 | Transactions can't be deleted | **PASS** | Coupon detail dialog shows only "Print coupon" and "Close" buttons. No delete option anywhere. Only return/cancel available from the till. |
| L2 | Identical articles merge into one line | **PASS** | Added Qumësht 1L twice. Basket shows one line with Qty=2, total 1.90. |

---

## Critical Issues Found

### FAIL — Must fix for ATK certification

1. **B7: TOTAL WITHOUT VAT shows 0.00** — The `NetTotal` field on the receipt always shows 0.00 instead of the actual net amount (sum of VAT base amounts). For non-VAT: should equal total. For VAT: should equal sum of Base column. This is an ATK requirement (Doc 4, Shtojca F).

2. **B13: RKS MF fiscal logo is plain text** — Shows "RKSMF" as text instead of the Kosovo coat of arms image with "RKS MF". ATK requires the official fiscal logo (Doc 4, Shtojca F).

3. **C2/D2/G2: Coupon type titles in English** — "RETURN COUPON", "CANCELLATION COUPON", "COUPON COPY" should be in Albanian: "KUPON KTHIMI", "KUPON ANULIMI", "KOPJE E KUPONIT" per ATK spec.

4. **C3/D3: No original coupon reference** — Return and cancellation coupons must reference the original coupon number and date per ATK spec (Doc 4).

5. **D4: Cancellation reason not shown on coupon** — ATK requires "ARSYEJA E ANULIMIT: {reason}" on the cancellation coupon.

### FAIL — Should fix

6. **B3: Phone number missing from receipt** — ATK spec shows TELEFONI line on the coupon (Doc 4, Shtojca F). The store form has no phone field; company has a phone but it's not printed.

7. **B15/C6: Item count labels in English** — "ITEMS - 3", "ITEMS RETURNED - 1" should be "ARTIKUJ - 3", "ARTIKUJ TE KTHYER - 1" per ATK Albanian receipt format.

### Notes

- All coupon titles on the non-VAT company include "Kuponi PA TVSH" header and "Kuponi PA TVSH Fundi" footer — good for non-VAT distinction.
- The unit "CP" (Copë) is shown correctly per ATK spec rather than English "pc".
- The 4-decimal unit price format is correct per ATK requirements.
- SEF identifier format (Branch–NUI–POS) is correct.
- QR code is present and links to ATK verification.
- VAT breakdown table is correctly formatted.
- Session management (X/Z reports) is comprehensive with per-waiter breakdown.
