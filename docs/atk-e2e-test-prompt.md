# ATK SEF E2E Test Prompt

Copy everything below this line and paste it into a fresh Claude Code instance after restarting (so Playwright MCP is loaded).

---

## Context

PAKO is an accounting/ERP platform for Kosovo SMEs with a POS module that implements ATK's electronic fiscal software (SEF) requirements under AI MF 01/2026. We just completed all 27 ATK certification fix tickets and need to manually verify every fiscal flow works end-to-end in the browser.

## Sources of truth

- ATK official documents 1-8 in `docs/atk-fiskalizimi-manual/` (Doc 4 is the main technical spec)
- ATK reference implementation at https://github.com/fiskalizimi/pos-csharp
- The coupon samples in Doc 4, Shtojca F (pages 79-83) define the exact receipt layout

## What to do

Use the Playwright MCP browser tools to open Chromium, navigate to the PAKO dev server, log in, and manually walk through every test scenario below. For each scenario, verify what's on screen and report PASS or FAIL with a screenshot or description.

### Login credentials
- URL: `http://localhost:5173` (or whatever the dev server URL is — check with the user)
- Email: `market.owner@pako.test`
- Password: `Demo-Passw0rd!`

### Navigation
After login, select the demo company, then navigate to the POS module. The POS till is at the "Point of Sale" section in the sidebar.

---

## Test Scenarios (48 total)

### A. POS Setup & Onboarding (5 tests)

**A1. Create/verify a store exists with fiscal fields**
- Navigate to POS > Settings > Stores
- Verify a store has: code, name, address, location, fiscal branch number, phone number
- PASS if all fields are visible and populated

**A2. Create/verify a register exists in Training mode**
- Navigate to POS > Settings > Registers
- Verify a register exists with fiscal POS number and mode = Training
- PASS if visible

**A3. Verify register can switch from Training to SEF**
- Check that the register's fiscal mode dropdown has Training and SEF options
- Do NOT actually switch it unless it has a certificate
- PASS if the option exists

**A4. Verify SEF mode requires ATK certificate**
- If you try to switch to SEF without a certificate, verify an error appears
- PASS if error shown or the option is disabled

**A5. Verify SEF sale refuses without NUI**
- This is a backend guard — if the company has no NUI and register is SEF, the sale should fail with "PosNuiMissing"
- PASS if the demo company has a NUI configured (check company settings)

### B. Regular Sale — Receipt Content (16 tests)

Open the POS till, make a sale with at least 2 different items (preferably at different VAT rates — e.g. one at 8% and one at 18%), pay with cash, and inspect the printed coupon:

**B1. Make a cash sale with multiple items**
- Add 2+ items to basket, complete payment with cash
- PASS if sale completes and coupon is shown

**B2. Receipt header: company name, NUI, VAT number**
- Check the top of the coupon shows: company name (bold), NUI line, VAT number line
- PASS if all three are visible

**B3. Receipt header: store name, address, location, phone**
- Check the coupon shows: store name + address, location (VENDI), phone (TELEFONI)
- PASS if all visible (phone may be empty if not configured)

**B4. Receipt: operator name and code**
- Check the coupon shows the operator/cashier name
- PASS if visible

**B5. Receipt: items with qty, unit price (4 decimals), gross, VAT letter**
- Each line should show: `{qty} {unit} × {price with 4 decimals}` and `{gross} {letter}`
- Example: `2 copë × 2.5000    5.00 E`
- PASS if unit prices have exactly 4 decimal places

**B6. Receipt: total for payment**
- Bold total line like `GJITHSEJ    12.90 €`
- PASS if visible

**B7. Receipt: total without VAT (TOTALI PA TVSH)**
- Line showing the net total after the total line or after the VAT table
- PASS if visible

**B8. Receipt: VAT breakdown per letter**
- Table with columns: letter+rate, base (net), VAT amount
- Example: `D 8%    4.63    0.37`
- PASS if visible for each tax rate used

**B9. Receipt: payment method and amount**
- Shows "KESH 12.90" or similar
- PASS if visible

**B10. Receipt: coupon ID, daily number, verification number, date/time**
- Bottom section: Kuponi: {id}, Nr. i ditës: {number}, Verifikimi: {code}
- Date and time of sale
- PASS if all visible

**B11. Receipt: SEF identifier (Branch-NUI-POS)**
- Line like `SEF: 1-812345678-1`
- PASS if visible (Training mode may not show this)

**B12. Receipt: QR code**
- A QR code image on the coupon
- PASS if visible

**B13. Receipt: RKS MF fiscal logo**
- The Kosovo coat of arms image with "RKS MF" text near the bottom
- PASS if visible (should NOT be just plain "RKS" text anymore)

**B14. Receipt: "e-kupon" text**
- The text "e-kupon" appears on the coupon
- PASS if visible

**B15. Receipt: item count (ARTIKUJ - N)**
- Near the coupon ID, a line like `ARTIKUJ - 3`
- PASS if visible

**B16. Make a sale with card payment**
- Complete a sale using card payment method
- Verify the receipt shows the card payment method name
- PASS if card payment works

### C. Return (6 tests)

**C1. Return one item from a previous sale**
- Find a previous sale, select return, pick 1 item, enter reason, complete
- PASS if return coupon is generated

**C2. Return coupon title: "KUPON KTHIMI"**
- The coupon title should say return coupon (SQ: KUPON KTHIMI)
- PASS if correct title

**C3. Return coupon: original coupon reference**
- Shows the original coupon number and date
- Example: `KUPON FISKAL NR. 123 DATE: 04/12/2026 14:30`
- PASS if visible

**C4. Return coupon: returned items with amounts**
- The returned items should be listed
- PASS if items visible

**C5. Return requires a reason**
- Try to submit a return without a reason — should be blocked
- PASS if reason is required

**C6. Return coupon: item count returned**
- Shows `ARTIKUJ TE KTHYER - 1` (or however many)
- PASS if visible

### D. Cancellation (5 tests)

**D1. Cancel a previous sale**
- Find a previous sale, click cancel, enter reason, confirm
- PASS if cancellation coupon is generated

**D2. Cancel coupon title: "KUPON ANULIMI"**
- PASS if correct title

**D3. Cancel coupon: original coupon reference**
- Shows original coupon number and date
- PASS if visible

**D4. Cancel coupon: cancellation reason**
- Shows `ARSYEJA E ANULIMIT: {reason}` in italic
- PASS if visible

**D5. Cancellation requires a reason**
- Can't submit without entering a reason
- PASS if enforced

### E. €1,000 Confirmation (1 test)

**E1. Sale >= €1,000 triggers confirmation dialog**
- Make a sale totaling €1,000 or more
- Before completing, a confirmation dialog should appear asking if the amount is correct
- PASS if dialog appears

### F. Session Management (4 tests)

**F1. Open a session with opening float**
- Open a new POS session, enter the opening cash amount
- PASS if session opens

**F2. View X-Report**
- During an open session, view the running session report
- PASS if report shows sales count, totals, VAT breakdown

**F3. Close session (Z-Report)**
- Close the session, enter cash count
- PASS if Z-report summary is shown

**F4. Z-Report content**
- Shows: sales/returns/cancellations count, gross, VAT by letter, payment methods
- PASS if all sections visible

### G. Coupon Reprint (2 tests)

**G1. Reprint a coupon from order history**
- Go to POS Home / order list, click on a past order, view/reprint the coupon
- PASS if coupon is shown

**G2. Reprinted coupon shows "KOPJE E KUPONIT"**
- The reprinted coupon has a banner saying it's a copy
- PASS if visible

### H. Offline Mode (3 tests)

**H1. SEF register shows error when offline**
- Disconnect internet (or simulate), try to complete a sale
- If register is in SEF mode, should show error "Nuk ka lidhje interneti..."
- PASS if error shown and sale blocked

**H2. Error message is clear and visible**
- The offline error should be a red banner in the payment dialog
- PASS if clearly visible

**H3. Training mode works offline**
- In Training mode, offline sales should queue normally
- PASS if sale queues with "offline done" dialog

### I. Fiscal Report & Exports (3 tests)

**I1. Fiscal report by period**
- Navigate to POS reports area, generate a fiscal report
- Should show: coupon counts, totals, VAT breakdown, payment types, ATK status
- PASS if report loads

**I2. Export transmission log**
- Download the transmission log as CSV or Excel
- PASS if file downloads

**I3. Export unsent coupons**
- Download unsent coupons as CSV
- PASS if file downloads (may be empty if all coupons are accepted)

### J. Audit Trail (3 tests)

**J1. Sale creates audit entry**
- After a sale, check the audit trail (admin section) for a PosOrder/Sale entry
- PASS if entry exists

**J2. Cancellation creates audit entry with reason**
- After cancelling, check audit for PosOrder/Cancel with reason
- PASS if entry exists

**J3. Register config change creates audit entry**
- Change a register setting, check audit trail
- PASS if entry exists

### K. Tax Letters (4 tests)

**K1-K4. Items at different VAT rates show correct letters**
- Make sales with items at each tax rate and verify the correct letter appears
- A = exempt, C = 0%, D = 8%, E = 18%
- PASS if each letter appears correctly on the coupon

### L. Data Integrity (2 tests)

**L1. Transactions can't be deleted**
- Verify there's no delete button on orders — only return/cancel
- PASS if no delete option

**L2. Identical articles merge into one line**
- Add the same item twice (same price, same tax rate) to the basket
- Verify the coupon shows one line with quantity 2, not two separate lines
- PASS if merged

---

## Reporting

After completing all tests, create a summary table:

```
| # | Scenario | Result | Notes |
|---|----------|--------|-------|
| A1 | Store with fiscal fields | PASS/FAIL | ... |
| A2 | Register in Training | PASS/FAIL | ... |
...
```

Save the results to `docs/atk-e2e-test-results.md`.

For any FAIL, describe exactly what was expected vs what happened, with a screenshot if possible.
