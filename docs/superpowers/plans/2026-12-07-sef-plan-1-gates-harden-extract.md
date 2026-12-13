# SEF Separation, Plan 1: Gates, Hardening, Issuing Extraction

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Clear the ATK facts the rest of the programme depends on, fix the known fiscal defects in place, and move coupon issuing (numbering, building, signing) behind a host-free interface in `Pako.Fiscal.Xk`, with PAKO still one deployable and every existing test green.

**Architecture:** Coupon issuing becomes `CouponIssuer` in `Pako.Fiscal.Xk/Issuing`, taking a numbering port (`IFiscalNumbering`, implemented in `Pako.Api` over `fiscal_documents` with a per-register lock) and a caller-supplied key. `PosService` keeps order mapping, `FiscalDocument` persistence, the till-signed verification path and `TrySendToAtkAsync`; those move in Plan 2 when the SEF repo exists. Golden tests pin the coupon bytes before anything moves.

**Tech Stack:** .NET 10, EF Core, Npgsql, xUnit on real Postgres (`PostgresTestDatabase`), Google.Protobuf, React 19 + Vitest for the receipt.

**Spec:** `docs/superpowers/specs/2026-12-07-sef-separation-design.md` (phases 0, 1, 2). Background: `docs/ATK_SEF_ARCHITECTURE_OPTIONS.md`, `docs/atk-application/INTERNAL-open-items-before-signing.md`.

**Later plans (not in this document):** Plan 2 SEF repo, contract v1, cut-over (phases 3, 4). Plan 3 Sef.Local and desktop wiring (5). Plan 4 PAKO Station (6). Plan 5 escrow replication, reconciliation hub, chaos tests (7, 8). Plan 6 pilot migration and certification package (9, 10). Each is written when the one before it has produced its interfaces. The Station plan also waits for the Task 2 spike result.

## Global Constraints

- No inline or function-level code comments (Erion's rule). Exception: a block comment that IS a data table.
- Commit messages short and direct, no `Co-Authored-By` line (Erion's rule).
- `git status` lies (CRLF churn): never `git add -A` or `git add .`; stage files by name and run `git diff --cached --ignore-all-space --stat` before every commit.
- No `.sln`: target `.csproj` files. Build `dotnet build backend/Pako.Api/Pako.Api.csproj`; test `dotnet test backend/Pako.Tests/Pako.Tests.csproj`. For a full run use the throwaway Postgres in `CLAUDE.md` hazard 5 (`PAKO_TEST_POSTGRES_CONNECTION`, port 5434).
- Backend strings go in `Resources/ErrorMessages.resx` and `.sq.resx`; web strings in `apps/web/src/i18n/messages.ts` EN and SQ. Add keys; never rename or delete.
- Contract changes additive; regenerate the NSwag client in the same commit (`CLAUDE.md` hazard 6). Records in `Pako.Api.Contracts` use `Guid? X = null`, never a non-nullable struct default.
- No new EF migration in this plan. If a task seems to need one, stop and say so.
- Posting rules and fiscal behaviour: money math stays in the domain. Test names carry the rule or article, e.g. `..._Neni26_5`.
- `FiscalDocument` signed fields are write-once (`trg_fiscal_documents_write_once`); never UPDATE them.
- Never read `PosRegister.EncryptedPrivateKeyPem` except through `IFiscalKeyProtector`; never log or return it.
- Do not run anything against ATK production or send real coupons. ATK test credentials come from Erion by environment variable and are never written to a file or committed.
- Production gate: nothing here touches production. Sending the ATK/BNT questions is Erion's act.

## Review Focus

1. Two sales on one register at the same instant must never get the same coupon id or daily number (covered: Task 7).
2. A server-signed coupon with an expired register certificate must be refused before signing, not rejected later by ATK (Task 6).
3. A pending coupon must not be sent twice when two retry-job instances overlap (Task 5).
4. A sale with a discount, several tax letters and mixed payments must produce identical coupon bytes after the extraction as before (Task 8, golden).
5. A training-mode register must still issue with a throwaway key and never reach ATK (Task 9).

## File Structure

- Create `backend/Pako.Fiscal.Xk/Issuing/IssueRequest.cs` (records `IssueRequest`, `IssuedCoupon`), `IFiscalNumbering.cs`, `CouponIssuer.cs`.
- Create `backend/Pako.Api/Services/Fiscal/EfFiscalNumbering.cs`.
- Modify `backend/Pako.Api/Services/PosService.cs` (fiscal region ~1127 to 1230, constructor), `backend/Pako.Api/Services/AtkCouponRetryJob.cs`, `backend/Pako.Api/Contracts/PosContracts.cs`, `backend/Pako.Api/Program.cs` (DI), `apps/web/src/pages/pos/CouponReceipt.tsx`, `apps/web/src/i18n/messages.ts`.
- Create tests: `backend/Pako.Tests/FiscalCouponGoldenTests.cs` (+ `backend/Pako.Tests/Golden/*.json`), `backend/Pako.Tests/CouponIssuerTests.cs`, `backend/Pako.Tests/FiscalNumberingTests.cs`; extend `FiscalAtkLiveTests.cs`, `PosFiscalHardeningTests.cs`, `CouponReceipt.test.tsx`.
- Create docs: `docs/ATK_LIVE_TEST_RESULTS.md`, `docs/superpowers/specs/2026-12-spike-browser-localhost-results.md`, `docs/ATK_QUESTIONS_DRAFT.md`, `docs/FISCAL_KEY_ESCROW.md`.

---

## Part A: Gates (no product code)

### Task 1: Live ATK tests and duplicate-send behaviour

**Files:**
- Modify: `backend/Pako.Tests/FiscalAtkLiveTests.cs`
- Create: `docs/ATK_LIVE_TEST_RESULTS.md`

**Interfaces:**
- Produces: a written answer to "does ATK accept the DER encoding and the three VerifyTests" and "what does ATK do with a repeated send of the same coupon". Plan 2's contract and every later idempotency rule rest on these.

- [ ] **Step 1: Erion exports `ATK_LIVE_TEST=true` plus `ATK_NUI`, `ATK_FISCALIZATION_NO`, `ATK_APPLICATION_ID`, `ATK_BASE_URL` (test host) in the shell.** Claude never writes them to disk.
- [ ] **Step 2: Run the existing live tests.** `dotnet test backend/Pako.Tests/Pako.Tests.csproj --filter FullyQualifiedName~FiscalAtkLiveTests`. Expected: all pass with DER. If a verify test fails, rerun with `ATK_SIGNATURE_ENCODING=P1363` and record which encoding ATK accepts.
- [ ] **Step 3: Add `FiscalAtkLiveTests.SendingTheSameCouponTwice_RecordsHowAtkTreatsTheDuplicate`.** It onboards a test register as the existing live tests do, sends one signed coupon, sends the identical bytes again, and writes both outcomes (status, transaction id, error text) to `ITestOutputHelper`. First run asserts nothing about the duplicate.
- [ ] **Step 4: Run it, record the outcome, then pin it.** Replace the output-only test with assertions for the observed behaviour (same transaction id, or a specific rejection). Run again: PASS.
- [ ] **Step 5: Write `docs/ATK_LIVE_TEST_RESULTS.md`:** date, ATK host, encoding that passed, duplicate-send behaviour, any divergence from `docs/ATK_CERTIFICATION_AUDIT.md`. Commit the test and the doc by name.

### Task 2: Browser-to-localhost spike (throwaway)

**Files:**
- Create (not committed): `spike/localhost-till/` (a ~60-line Node server on `127.0.0.1:47800` with CORS headers, and a one-file https page)
- Create: `docs/superpowers/specs/2026-12-spike-browser-localhost-results.md`

**Interfaces:**
- Produces: a pass/fail table that decides whether Plan 4 builds a browser-to-Station path or the Electron till shell.

- [ ] **Step 1: Serve the test page over https** (any dev cert or a tunnel) that does `fetch('http://127.0.0.1:47800/ping')`, a CORS preflight with a custom header, and a WebSocket to the same port.
- [ ] **Step 2: Run the matrix** and record pass or fail plus any prompt text: Chrome and Edge on Windows, Chrome on macOS, Safari on macOS, Safari on iPad, Chrome on Android. Add a LAN variant (page on one machine, Station on another via `http://192.168.x.x:47800`).
- [ ] **Step 3: Offline load test.** Install the page as a PWA with a service worker, disable the network, reload: does the page load and still reach the local server?
- [ ] **Step 4: Write the results doc** with the table and one line: "browser path works on: ...; use Electron shell on: ...". Delete `spike/`. Commit the doc by name.

### Task 3: Questions for ATK and BNT (draft only)

**Files:**
- Create: `docs/ATK_QUESTIONS_DRAFT.md`

- [ ] **Step 1: Draft in Albanian and English** the questions from spec section 9 (Cloud offline testing; server-held key under Neni 34.2; one ApplicationId across two entries; Art. 7(4) for ERP releases; meaning of "its own thing"; any API to query received coupons; whether a coupon may be sent by a party other than the signing register; expected format for the Neni 44.6 submission), plus the BNT questions from decision paper section 5. Contact details of BNT come from `https://apps.atk-ks.org/sefaplikimi/PublicSEF/Details/35`.
- [ ] **Step 2: Do not send.** Erion reviews and sends. Commit the draft by name.

---

## Part B: Hardening in place

### Task 4: `AtkCouponRetryJob` claims coupons without double-sending

**Files:**
- Modify: `backend/Pako.Api/Services/AtkCouponRetryJob.cs`
- Test: `backend/Pako.Tests/PosFiscalHardeningTests.cs`

**Interfaces:**
- Consumes: `PosService.TrySendToAtkAsync(FiscalDocument)`, `FiscalDocuments` DbSet, `PostgresTestDatabase.CreateAdditionalContext`.
- Produces: `AtkCouponRetryJob.RunAsync(IServiceProvider, CancellationToken)` unchanged in signature.

- [ ] **Step 1: Write `RetryJob_TwoOverlappingRuns_SendEachPendingCouponOnce_Neni44`.** Seed three Pending documents, two scopes (two contexts via `CreateAdditionalContext`) each with a `PosService` over a counting ATK handler that returns success; run `RunAsync` concurrently with `Task.WhenAll`; assert the handler's call count equals 3 and every document is Accepted.
- [ ] **Step 2: Run it.** Expected: FAIL (calls exceed 3).
- [ ] **Step 3: Change the claim query** to run in a transaction with `FromSqlRaw("... FOR UPDATE SKIP LOCKED")` on the same filter, ordering and `BatchSize`; commit after the batch is saved.
- [ ] **Step 4: Run the test and the existing `PosFiscalHardeningTests`.** Expected: PASS.
- [ ] **Step 5: Commit** the two files by name: `fix(fiscal): retry job claims coupons with skip locked`.

### Task 5: Overdue flag on the fiscal response

**Files:**
- Modify: `backend/Pako.Api/Contracts/PosContracts.cs` (line 144 record: add trailing `bool Overdue = false`), `backend/Pako.Api/Services/PosService.cs` (`ToResponseAsync`), `backend/Pako.Api/Services/AtkCouponRetryJob.cs` (log), `apps/web/src/pages/pos/CouponReceipt.tsx` and `PosHome.tsx` (badge), `apps/web/src/i18n/messages.ts`, `packages/shared/src/generated/api-client.ts` (regenerated)
- Test: `backend/Pako.Tests/PosFiscalHardeningTests.cs`, `apps/web/src/pages/pos/CouponReceipt.test.tsx`

**Interfaces:**
- Produces: `Overdue == (AtkStatus == Pending && SendBy <= now)`, computed, no new column and no new enum value.

- [ ] **Step 1: Write `FiscalResponse_PendingPastSendBy_IsOverdue_Neni44_5`** (backend: a Pending document with `SendBy` one hour ago yields `Overdue == true`; with `SendBy` in the future, false; Accepted never) and a Vitest case that renders the badge when `overdue` is true.
- [ ] **Step 2: Run both.** Expected: FAIL.
- [ ] **Step 3: Implement** the computed member in the response mapping and the badge using `Badge` with theme tokens; keys `till.fiscal.overdue` EN "Overdue: send to ATK now" and SQ equivalent, added only.
- [ ] **Step 4: Regenerate the client** per hazard 6, restore the default baseUrl.
- [ ] **Step 5: Run `dotnet test ... --filter PosFiscalHardening` and `pnpm --filter web test -- CouponReceipt`.** Expected: PASS.
- [ ] **Step 6: Commit** by name, including the regenerated client: `feat(fiscal): overdue flag for pending coupons past send-by`.

### Task 6: Refuse server signing with an expired register certificate

**Files:**
- Modify: `backend/Pako.Api/Services/PosService.cs` (server-signed branch of `FiscalizeAsync`, before the key is opened)
- Test: `backend/Pako.Tests/PosFiscalHardeningTests.cs`

**Interfaces:**
- Consumes: `FiscalPki.ReadCertificate(string pem)` returning `(publicKey, notBefore, notAfter, _)`; existing error key `PosCertificateExpired`.

- [ ] **Step 1: Write `ServerSignedCoupon_WithAnExpiredCertificate_IsRefusedBeforeSigning_Neni26_5`:** Sef register with an uploaded certificate whose `notAfter` is yesterday; submitting a sale returns the `PosCertificateExpired` error and creates no `FiscalDocument`.
- [ ] **Step 2: Run.** Expected: FAIL.
- [ ] **Step 3: In the server branch,** when `register.CertificatePem` is non-empty, read it and throw `Fail("PosCertificateExpired")` if `serverIssuedAt` is outside `[notBefore, notAfter]`. A register with no certificate yet keeps today's behaviour.
- [ ] **Step 4: Run the test and `PosFiscalHardeningTests`.** Expected: PASS.
- [ ] **Step 5: Commit** by name: `fix(fiscal): refuse server signing with an expired certificate`.

### Task 7: Race-free numbering (`EfFiscalNumbering`)

**Files:**
- Create: `backend/Pako.Fiscal.Xk/Issuing/IFiscalNumbering.cs`, `backend/Pako.Api/Services/Fiscal/EfFiscalNumbering.cs`
- Modify: `backend/Pako.Api/Program.cs` (register as scoped)
- Test: `backend/Pako.Tests/FiscalNumberingTests.cs`

**Interfaces:**
- Produces:
  - `public interface IFiscalNumbering { Task<(ulong CouponId, int DailyNumber)> ReserveNextAsync(Guid companyId, Guid registerId, int branch, int pos, DateTimeOffset time, CancellationToken ct); }`
  - `public sealed class EfFiscalNumbering(PakoDbContext db) : IFiscalNumbering`. It takes `pg_advisory_xact_lock(hashtextextended(<registerId>::text, 0))` first, then does what `NextCouponIdAsync` and `DailyNumberAsync` do today (max in the branch·POS range plus one; count in Kosovo's calendar day plus one). It must run inside the caller's transaction.
- Consumes: `PosService.CouponIdFor(int, int, long)`, and the Kosovo-day logic in `DailyNumberAsync` (move the helper, do not change its result).

- [ ] **Step 1: Write `ReserveNext_TwoConcurrentTransactionsOnOneRegister_NeverShareAnIdOrDailyNumber_Neni26_8`:** two contexts via `CreateAdditionalContext`, each begins a transaction, calls `ReserveNextAsync` for the same register, inserts a `FiscalDocument` with the result, commits; run concurrently 20 times; assert all ids and daily numbers are unique and consecutive.
- [ ] **Step 2: Write `ReserveNext_FirstCoupon_StartsAtSequenceOne_AndDailyNumberResetsEachKosovoDay`** (fixed `time` values around local midnight).
- [ ] **Step 3: Run both against a stub that mirrors today's unlocked logic.** Expected: the concurrency test FAILS (duplicate or unique-index violation on `(CompanyId, CouponId)`).
- [ ] **Step 4: Implement `EfFiscalNumbering`;** add DI registration.
- [ ] **Step 5: Run `FiscalNumberingTests`.** Expected: PASS, repeated 3 times for flakiness.
- [ ] **Step 6: Commit** by name: `fix(fiscal): lock per register while numbering coupons`.

### Task 8: Receipt lines (Neni 7.2.8 and 7.2.12)

**Files:**
- Modify: `apps/web/src/pages/pos/CouponReceipt.tsx`, `apps/web/src/i18n/messages.ts`
- Test: `apps/web/src/pages/pos/CouponReceipt.test.tsx`

- [ ] **Step 1: Read `CouponReceipt.tsx` and the existing test** to find where totals render. Write `CouponReceipt prints the total without tax and the subtotal before discount` asserting both figures appear with their labels for a discounted order with two tax letters.
- [ ] **Step 2: Run.** Expected: FAIL.
- [ ] **Step 3: Add the two lines** using values the response already carries (net total across letters; subtotal plus discount). Keys `till.receipt.totalNoTax` and `till.receipt.subtotal`, EN and SQ. Do not change the SEF number format, the logo or the NUI source: they wait for ATK's answer (spec section 9).
- [ ] **Step 4: Run `pnpm --filter web test -- CouponReceipt` and `pnpm --filter web typecheck`.** Expected: PASS.
- [ ] **Step 5: Commit** by name: `fix(pos): receipt shows total without tax and subtotal`.

### Task 9: Key escrow procedure (document)

**Files:**
- Create: `docs/FISCAL_KEY_ESCROW.md`

- [ ] **Step 1: Write the procedure** for `PAKO_FISCAL_KEY`: where it lives, who holds the escrow copy (blank for Erion to fill: custodian names are his), rotation with `PAKO_FISCAL_KEY_<ID>` and `PAKO_FISCAL_KEY_ACTIVE`, what happens if it is lost (every register re-onboards), a restore drill checklist. Facts from `CLAUDE.md` ATK hardening paragraph and `FiscalKeyProtector`.
- [ ] **Step 2: Mark custodian and storage-location fields `[ERION TO FILL]`.** Commit by name. Erion decides; Claude does not choose custodians.

---

## Part C: Extract issuing

### Task 10: Golden tests pin today's coupon bytes

**Files:**
- Create: `backend/Pako.Tests/FiscalCouponGoldenTests.cs`, `backend/Pako.Tests/Golden/sale.json`, `cancel.json`, `return.json`, `discount-mixed-tax.json`
- Gate: Task 1 finished (ATK accepts the current output).

**Interfaces:**
- Consumes: `CouponBuilder.Build(FiscalCouponRequest)` returning `BuiltCoupon`; `PosCoupon`, `CitizenCoupon` protobuf messages.

- [ ] **Step 1: Write `CouponBuilder_FixedRequests_MatchTheGoldenFiles`.** Four fixed `FiscalCouponRequest` values (sale with one line; cancel referencing a coupon; return; a discounted sale with letters D and E and cash plus card). For each, serialise `Pos` and `Citizen` to base64 and compare with the JSON file. A `GOLDEN_UPDATE=1` environment variable rewrites the files.
- [ ] **Step 2: Generate the files from current code** with `GOLDEN_UPDATE=1`, review the JSON by eye for plausibility (totals, letters), run without the variable. Expected: PASS.
- [ ] **Step 3: Write `ServerSignedCoupon_ThroughPosService_MatchesTheGoldenPayload`:** submit the same sale through the existing `PosTests` harness with a fixed clock and verification number if the harness allows; otherwise assert on every field except `VerificationNo` and `TransactionNo`.
- [ ] **Step 4: Commit** by name: `test(fiscal): golden files for coupon bytes`.

### Task 11: `CouponIssuer` and its port

**Files:**
- Create: `backend/Pako.Fiscal.Xk/Issuing/IssueRequest.cs`, `backend/Pako.Fiscal.Xk/Issuing/CouponIssuer.cs`
- Test: `backend/Pako.Tests/CouponIssuerTests.cs`

**Interfaces:**
- Consumes: `IFiscalNumbering` (Task 7), `CouponBuilder.Build`, `CouponSigner(ECDsa, SignatureEncoding)`, `CouponSigner.SignPosCoupon(PosCoupon)` returning `SignedPosCoupon(Details, Signature)`, `CouponSigner.QrCode(CitizenCoupon)`.
- Produces:
  - `public record IssueRequest(Guid CompanyId, Guid RegisterId, int Branch, int Pos, FiscalIssuer Issuer, FiscalCouponType Type, DateTimeOffset Time, string OperatorId, IReadOnlyList<FiscalCouponLine> Lines, IReadOnlyList<FiscalCouponPayment> Payments, ulong ReferenceNo = 0, decimal TotalDiscount = 0m);`
  - `public record IssuedCoupon(ulong CouponId, int DailyNumber, string VerificationNo, DateTimeOffset IssuedAt, string Details, string Signature, string QrCode);`
  - `public sealed class CouponIssuer(IFiscalNumbering numbering, SignatureEncoding encoding) { public Task<IssuedCoupon> IssueAsync(IssueRequest request, ECDsa key, CancellationToken ct); }`

- [ ] **Step 1: Write `CouponIssuerTests`** with an in-memory fake `IFiscalNumbering`: `Issue_ReservesNumbers_BuildsAndSigns_AndTheSignatureVerifies` (verify with `CouponVerifier.Verify`), `Issue_VerificationNo_Is16HexCharacters_AndDiffersPerCall`, `Issue_PassesBranchPosAndTimeToTheNumberingPort`, `Issue_BuildFailure_ThrowsFiscalCouponException_AndDoesNotSign`.
- [ ] **Step 2: Run.** Expected: FAIL (types missing).
- [ ] **Step 3: Implement** the records, the interface (already created in Task 7) and `CouponIssuer`; verification number is 8 random bytes as hex, as `RandomVerificationNo()` does today.
- [ ] **Step 4: Run `CouponIssuerTests`.** Expected: PASS.
- [ ] **Step 5: Commit** by name: `feat(fiscal): host-free CouponIssuer`.

### Task 12: `PosService` issues through `CouponIssuer`

**Files:**
- Modify: `backend/Pako.Api/Services/PosService.cs` (server-signed branch and Training branch of `FiscalizeAsync`; remove `NextCouponIdAsync`, `DailyNumberAsync`, `RandomVerificationNo` when unused; constructor gains `CouponIssuer`), `backend/Pako.Api/Program.cs` (DI)
- Test: existing `FiscalSefTests`, `PosFiscalHardeningTests`, `PosFiscalSecurityTests`, `PosTests`, Task 10 goldens

**Interfaces:**
- Consumes: `CouponIssuer.IssueAsync` (Task 11), `EfFiscalNumbering` (Task 7). Keep `CouponIdFor` public (the till-signed range check uses it) and leave the till-signed verification path untouched.

- [ ] **Step 1: Run the whole backend suite on the throwaway Postgres first.** Expected: green baseline recorded in the commit message body.
- [ ] **Step 2: Replace the Training branch** with a call to `IssueAsync` using `FiscalPki.GenerateKey()`; keep `AtkStatus.NotSent` and `Type = Training`.
- [ ] **Step 3: Replace the server-signed branch** the same way using the key from `IFiscalKeyProtector`; keep the key-unavailable exception mapping, `AtkStatus.Pending` and `SendBy`.
- [ ] **Step 4: Delete the now-unused private helpers** (only those this change orphaned).
- [ ] **Step 5: Run the full suite.** Expected: identical to baseline, goldens PASS, `Review Focus` tests PASS. Re-run any failure alone before assuming a regression (`CLAUDE.md` hazard 8).
- [ ] **Step 6: Commit** by name: `refactor(fiscal): PosService issues coupons through CouponIssuer`.

### Task 13: Record what was learned

**Files:**
- Modify: `CLAUDE.md` (fiscal paragraph: issuing lives in `Pako.Fiscal.Xk/Issuing`, numbering lock, retry-job claim), `docs/atk-application/INTERNAL-open-items-before-signing.md` and `docs/ATK_CERTIFICATION_AUDIT.md` (correct the stale statements: the ATK send happens after commit in `PosController`; the citizen coupon is intentionally not sent per `T01`; coupon-id race and retry lock fixed; Overdue flag added)

- [ ] **Step 1: Make the edits** with surgical changes only; do not rewrite untouched sections.
- [ ] **Step 2: Commit** by name: `docs(fiscal): record issuing extraction and corrected audit notes`.

---

## Self-review

- **Spec coverage:** phase 0 (Tasks 1 to 3: live tests, duplicate send, spike, ATK/BNT questions; reading ATK's Conditions document is Erion-gated and not a code task, noted for Plan 2), phase 1 (Tasks 4 to 9; the citizen-coupon retry is dropped because the code intentionally never sends it; the numbering race moved into Task 7), phase 2 for issuing (Tasks 10 to 12). Sending, outbox and the `FiscalDocument` entity move in Plan 2 by design, because they need the SEF repo and its store.
- **Type consistency:** `IFiscalNumbering.ReserveNextAsync` parameters match between Tasks 7 and 11; `IssueRequest` and `IssuedCoupon` are produced in Task 11 and consumed in Task 12; `Overdue` is a computed member added only in Task 5.
- **Proportion:** about 300 lines against a 300-line spec; code appears only as signatures.
- **Known unknowns this plan cannot settle:** how `ToResponseAsync` names the fiscal response fields (Task 5 step 3 reads it first); whether the Task 10 harness can fix the verification number (step 3 has a fallback); whether the receipt already carries net totals (Task 8 reads the component first).
