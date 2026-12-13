# PAKO

Accounting and ERP platform for Kosovo SMEs and accounting firms, by Soloop. Competing with
FINAbit, Kubit, ProData and Bilanci under ATK's SEF regime (AI MF 01/2026).

<!-- Keep this file short. It loads into every session. Detail belongs in docs/ (read on demand)
     or .claude/rules/ (loads only when Claude touches matching files). -->

## Stack

- **Backend** `backend/` — ASP.NET Core / .NET 10, EF Core, Npgsql, self-hosted Postgres.
  Projects: `Pako.Api`, `Pako.Domain`, `Pako.Infrastructure`, `Pako.Localization.Xk`, `Pako.Tests`.
  **There is no `.sln`** — target `.csproj` files directly.
- **Web** `apps/web/` — Vite 7, React 19, TypeScript 5.9, Tailwind v4, shadcn/ui, react-intl,
  react-router 7.
- **Mobile** `apps/mobile/` — Expo Router + React Native. Out of scope for current work.
- **Shared** `packages/shared/` — Zod schemas and the **generated** NSwag API client at
  `packages/shared/src/generated/api-client.ts`. Never hand-edit it.
- Turborepo + **pnpm 10**. `fiscal-bridge/` is legacy PEF hardware-printer code, not in scope.

## Commands

```bash
pnpm install
docker compose -f backend/docker-compose.yml up -d   # Postgres on :5433

dotnet build backend/Pako.Api/Pako.Api.csproj
dotnet test  backend/Pako.Tests.Unit/Pako.Tests.Unit.csproj   # pure unit tests (~1s, no DB)
dotnet test  backend/Pako.Tests/Pako.Tests.csproj              # integration tests (~10m, needs Postgres)

pnpm generate:api-client        # after any API contract change; commit the result
pnpm --filter web typecheck
pnpm --filter web lint
pnpm --filter web test
pnpm --filter web build
```

## Repo hazards — read before your first commit

1. **`git status` lies.** ~348 files show as modified; `git diff --ignore-all-space --stat` is
   empty. It is pure CRLF line-ending churn. **Never `git add -A` or `git add .`** — stage files by
   name, and check `git diff --cached --ignore-all-space --stat` before every commit.
2. **`docs/BUILD_LOG.md` is history, not documentation.** It is the old 184 KB CLAUDE.md: a dated
   build journal through 2026-09-08. Read it for *why*, never for *what the code is now*.
3. **Read code before trusting any document**, this one included.
4. **Branch state (as of 2026-09-14):** Track A is merged into `main`. Track C is complete but
   unmerged on `origin/track-c/price-payment-debt` and conflicts with Track A (~36 hunks).
   `origin/arnit-imp-1` holds Albanian terminology fixes, unmerged.
5. **Tests run on real Postgres** via `backend/Pako.Tests/PostgresTestDatabase.cs` (compose Postgres
   on :5433; override with `PAKO_TEST_POSTGRES_CONNECTION`). The compose Postgres defaults
   (64MB shm, max_connections=100) make the full suite flaky. `backend/docker-compose.yml` now sets
   `shm_size: 256mb`; it only applies after `docker compose -f backend/docker-compose.yml up -d`.
   For a reliable full run use a throwaway container:
   `docker run -d --name pako-test-pg --shm-size=512m -e POSTGRES_PASSWORD=postgres -p 5434:5432 postgres:16-alpine -c max_connections=300`,
   create database `pako_dev`, then
   `PAKO_TEST_POSTGRES_CONNECTION="Host=localhost;Port=5434;Database=pako_dev;Username=postgres;Password=postgres"`.
6. **Regenerating the API client:** port 5248 (the nswag input) is often held by another worktree's
   API. Run the API on another port (e.g. 5398) against a scratch database, run the nswag command
   from `packages/shared/package.json` with that input URL, then restore the default baseUrl
   `http://127.0.0.1:5248/` in the generated file, stop the API by PID, drop the scratch DB.
7. **Journal numbering bug (fixed):** journals loaded `AsNoTracking` never saved their counter, so
   older data has many entries sharing `SAL-0001`/`PUR-0001` and bank/settlement entries with no
   number. Posted entries are immutable and hash-chained, so they were **not** renumbered.
   Migration `20261031140000_RepairJournalSequenceCounters` only lifts counters past the highest
   suffix found.
8. **Long test runs fail when the laptop sleeps.** Use a plain `dotnet test` and re-run failures
   alone before assuming a regression.

## Things that already exist and are easy to rebuild by mistake

- `PostingRuleValidator.ValidatePartnerSubledgerReference` — refuses a manual journal line on a
  partner-subledger account with no partner.
- `IsControl` / `IsPostable` guards in `JournalEntriesController` (posting rules R02, R04).
- `CitDeductibility.Non` — already drives the CIT add-back report.
- `Company.AccountingLockDate` / `TaxLockDate` — enforced on invoices, bills, journal entries and
  payroll. **No endpoint sets them**; `CompaniesController` has one write method.
- `Account` carries ~20 fields; `AccountResponse` returns 7.
- **Partner archive and delete**: `Partner.IsActive`, `POST partners/{id}/archive` and `/unarchive`, `DELETE partners/{id}` (refused with 409 `PartnerInUse` when any invoice, bill, journal line, payment, order or stock document points at it, or it belongs to an employee). `partnersAll` returns everyone unless `activeOnly=true`; the paged list hides archived unless `includeArchived=true`. Document pickers on the bill, invoice and return pages filter archived partners client-side; other pickers (POS, stock, purchase orders, item form) still list them.
- **Audit trail**: `PakoDbContext.SaveChanges` writes hash-chained `audit_entries` rows for `[Audited]` entities in the same transaction (opt-in attribute, admin-only `api/companies/{id}/audit` list/paged/detail/verify/export). `AuditController.Stage` is for semantic events only. Reference: `docs/AUDIT_TRAIL.md`.
- **ATK security hardening** (`docs/ATK_CERTIFICATION_AUDIT.md` section 18): `FiscalKeyProtector` (`Pako.Api/Services/Fiscal`) encrypts `PosRegister.EncryptedPrivateKeyPem` with AES-256-GCM (`fk1.<keyId>.<nonce>.<ct>.<tag>`, register id as AAD); never read that column except through it, never return or log it. Hosted Production signs coupons only when `Fiscal:HostedSigning` (env `Fiscal__HostedSigning`) is true; by default it is false, hosted fiscal actions are refused (`FiscalHostedSigningDisabled`) and no ATK or fiscal secrets are needed (coupons are issued on the desktop). With it true, hosted Production refuses to start without `PAKO_FISCAL_KEY` (base64, 32 bytes; rotation `PAKO_FISCAL_KEY_<ID>` + `PAKO_FISCAL_KEY_ACTIVE`), `ATK_APPLICATION_ID` and an https non-test `ATK_BASE_URL` (one `AtkOptions` object). `fiscal_documents` is write-once: trigger `trg_fiscal_documents_write_once` blocks DELETE and any UPDATE of the signed fields, only the ATK status fields change. Server-signed coupons use the server clock; a till-signed coupon may not be more than 5 min ahead, and one older than 48 h is accepted but audited as `LateOfflineCoupon`. Manual certificate upload is validated (subject, held key, optional `ATK_CA_ROOT_PEM`). The app DB role must not own the tables (see section 18).
- **Sending a coupon to ATK**: always between `PosService.TryBeginSendAsync`/`EndSendAsync` (per-coupon Postgres advisory lock); never hold a transaction or row lock across the ATK call. `AtkCouponRetryJob` claims with a committed 5-min lease in `NextRetryAt`; new coupons start with `NextRetryAt = now + SendGrace` (2 min) so the job leaves them to the sale's own send.
- **Coupon issuing** is host-free in `Sef.Fiscal.Xk` (`src/Sef.Fiscal.Xk/Issuing` in the `soloop-solutions/sef` repo) (`IFiscalNumbering`, `IssueRequest`, `IssuedCoupon`, `CouponIssuer`); `PosService` only orchestrates (its server-signed and Training branches go through `ISefGateway`: `InProcessSefGateway` wraps `CouponIssuer`, `ShadowSefGateway` and `HttpSefGateway` per `Sef:Mode`). `EfFiscalNumbering` reserves (CouponId, DailyNumber) under a pg advisory lock per `company:branch:pos`, needs a current transaction, and refuses past sequence 9_999_999_999 (`PosCouponIdRangeExhausted`). The key is opened before the coupon is built, so an unbuildable order on a register with an unavailable key returns 503. The ATK send happens after commit in `PosController`; the citizen coupon is intentionally never sent (T01). `AtkCouponRetryJob` claims pending coupons with `FOR UPDATE SKIP LOCKED`. Coupon bytes are pinned by golden tests (`FiscalCouponGoldenTests`, `PosFiscalGoldenTests`, `Golden/*.json`): `GOLDEN_UPDATE=1` regenerates them only for a deliberate format change, never to make a failing test pass. Key loss and escrow procedure: `docs/FISCAL_KEY_ESCROW.md`.
- **Report suite** under `api/companies/{companyId}/reports` (most with an Excel `/export`): general
  ledger, monthly P&L, comparative balance sheet, cash flow, equity statement, expense book, VAT
  declaration in the ATK form (boxes 1-72, from the same rows as the ATK sales/purchase books),
  vendor synthetic and statement, payables aging (bill lines plus by-vendor matrix), purchases by
  vendor / item / transactions, and `reports/checks` (seven reconciliation checks, the seventh is stock valuation vs inventory accounts).
  Trial balance with a period is `ledger/trial-balance` (`/totals` for whole-set sums). Plus the older P&L, balance sheet, VAT return, books,
  CIT add-back and debt aging. Reference: `docs/REPORTS.md`.
- **SEF release gate and certification dossier** (`scripts/sef/`): `pnpm sef:release-gate` runs the ordered suites in `suites.json` (PAKO suites plus the `sef-release` check, which verifies through `gh` that the release `v<version>` pinned in `sef.version.json` exists in `soloop-solutions/sef`, is not a draft, carries the `Sef.Local-win-x64-<version>.zip` whose SHA-256 equals `localZipSha256`, its `.sha256` and a complete, green `test-report-<version>.trx.zip`; SEF's own tests run in that repo's CI, not here) and exits 1 on any failure, any skip not in `skip-allowlist.json` (each entry has a reason), a filter that matches zero tests, a non-zero exit with no results, or an incomplete TRX (ResultSummary/Counters checked; a non-zero exit passes only if complete and every failure is in `knownFailures`, empty now); `--dry-run` prints the commands. Its summary and results carry commit and verdict. `pnpm sef:dossier` writes `artifacts/sef/dossier/<sha>/` (gitignored, `build.json` records the SEF version, zip hash and tag commit) and fails when a control in `docs/certification/controls.json` maps to no test, to a missing file or method (`sef:<path>@v<version>` references are checked at that tag through `gh api` and against the release test report), or to a test that is missing, skipped or failing; with `--results` it refuses a non-pass verdict or a commit other than HEAD (`--allow-stale-commit` overrides, recorded in `build.json`). Runbook: `docs/SEF_CUTOVER.md` section 12. Soak tests: `[Trait("Category","SyncSoak")]`, `PAKO_SOAK=1`, `PAKO_SOAK_BUDGET_FACTOR`; Docker power-loss chaos test: `PAKO_CHAOS_DOCKER=1`. The gate's skip allowlist names the two Docker power-loss tests (`SyncCloudPowerLossTests`, `SyncHomePowerLossTests`) and the desktop tests that need a published Sef.Local exe; soak tests are not allowlisted because the gate sets `PAKO_SOAK=1`.
- **Pilot migration** (`Pako.Api/Services/Sync/PilotMigration.cs`, `SyncPilotController`, `POST api/companies/{id}/sync/pilot/plan|apply|rollback`, company admin, 404 unless cloud side): dry run, idempotent apply (homes warehouses with zero cloud balance, refuses cloud stock, homed elsewhere, drafts, open transfers), rollback (refused while the home is not drained unless revoked); one `PilotMigrationApplied`/`PilotMigrationRolledBack` audit event per real change. It only counts `fiscal_documents` per register and reads `pos_registers` by projection: it never writes fiscal tables, never selects `EncryptedPrivateKeyPem` (`Plan_NeverReadsKeyColumns`, `Pilot_FiscalTablesUntouched`) and never posts stock on the cloud (opening documents are returned for the PC to post, in cloud ids). Runbook: `docs/STOCK_SYNC.md` section 11.
- **Dashboard PDF**: `GET dashboard/pdf` (QuestPDF, `DashboardPdfRenderer` + `DashboardChartSvg`), the
  report PDF pattern documented at the end of `docs/REPORTS.md`. Step granularity rules live in
  `Pako.Domain/Reporting/PeriodGranularity` and are mirrored by `allowedGranularities` in
  `apps/web/src/pages/dashboard/period.ts`; change both together.
- **Stock reports** under `reports/stock` (ours, additive): period `movements` (+ `/export`) and the
  exports `levels/export`, `valuation/export`, `items/{itemId}/card/export`. Web: Reports > Stock
  movements tab, Export buttons on the stock pages. `StockReportDataService` duplicates the JSON
  queries of `InventoryController`; tests assert the two agree, so change both together.
- The stock module itself (`Inventory*`, purchase orders, price lists, lots, GRNI) is owned by another
  developer and merged into this branch; plan in `docs/INVENTORY_PLAN.md`. Do not rework it from here.
- **Stock sync schema** (`Pako.Domain/Sync`, `SyncConfigurations.cs`, migration `AddStockSync`): one schema serves both sides. Cloud-only tables (`sync_homes`, `mirror_*`, `sync_received_events`, `sync_discrepancies`, `home_transfers`) carry `CompanyId` with a cascade FK like every other table (there is no global query filter in this repo: scope every query by `CompanyId`). Home-local tables (`sync_link` single row `CK Id = 1`, `sync_outbox`, `sync_id_map`) live in the desktop database. `warehouse_homes.HomeId` has no FK on purpose (desktops hold no `sync_homes`). `mirror_stock_moves` key is `(MoveId, WarehouseId, LotKey)`, `LotKey` `''` for none. `mirror_fiscal_coupons` is write-once by trigger `trg_mirror_fiscal_coupons_write_once` (DELETE and signed-field UPDATE refused; only `AtkStatus`, `AtkTransactionNo`, `AtkError`, `SentAt`, `UpdatedAt` change). `sync_master_changes.Xid` is `xid8` defaulted to `pg_current_xact_id()`.
- **Stock sync behaviour** (runbook `docs/STOCK_SYNC.md`): guard and capture run inside `PakoDbContext.SaveChanges`/`SaveChangesAsync` (`HomeGuard`, `SyncCapture`, `MasterChangeCapture`, in that order) before the audit early return, because stock entities are not `[Audited]`. Only a warehouse's home posts in it: any other side gets 409 `WarehouseHomedElsewhere` with nothing saved. The cloud mirror (`mirror_stock_moves`, `mirror_stock_balances`) is quantity-only and keyed per move, warehouse and lot; it never touches the ledger. `sync-secrets.json` (sealed home token) and `sync-epoch.json` (witness) live in the desktop data directory, outside backups; never log or commit the token or a pairing code. Regenerating the API client needs `Desktop__Enabled=true` plus `Desktop__DataDirectory`, `Desktop__LaunchSecret` and `Jwt__Key`, or the desktop controllers drop out of OpenAPI (client loses ~500 lines).
- Report money math: pure calculators in `Pako.Domain/Reporting`; shared services
  `LedgerAggregator`, `TaxReportService`, `VendorLedgerService`, `ExportLabels` in
  `Pako.Api/Services`. Controllers only orchestrate.

## SEF

- **Where SEF lives.** The fiscal service is the private repo `soloop-solutions/sef`; `pako` holds no SEF source.
  PAKO consumes released, pinned versions: six NuGet packages from GitHub Packages (feed in `nuget.config`, source name
  `github-soloop`, `Sef.*` mapped to it) at `<SefVersion>` in `backend/Directory.Build.props`, and the desktop build
  downloads the released `Sef.Local-win-x64-<version>.zip` and refuses it on SHA-256 mismatch
  (`scripts/sef/fetch-sef-local.mjs`, hash in `sef.version.json`). Restore needs a `read:packages` token; the desktop
  build and the gate need `gh` (or `GH_TOKEN`) with access to the private repo. Bump procedure, secrets and the dev
  loop: `docs/SEF_RELEASING_FOR_PAKO.md`; feed and dev loop detail: `docs/SEF_CUTOVER.md` section 13.
- The `sef` repo holds `src/Sef.Fiscal.Xk` (ATK protocol, signing, issuing), `Sef.Core` (engine: key store,
  numbering, send policy, `SefStoreContext`, signing guard), `Sef.Hosting` (shared controllers and middleware),
  `Sef.Contracts`, `Sef.Client` (typed HTTP client), `Sef.Cloud` (Postgres host, schema `sef`, one squashed migration
  `InitialSefSchema`) and `Sef.Local` (SQLite host, the desktop sidecar). Tests: `tests/Sef.Tests` (Cloud),
  `tests/Sef.Local.Tests`, and `tests/Sef.Conformance`, a host-agnostic suite run on both Cloud and Local: a behaviour
  change must pass on both. `Sef.*` never references `Pako.*`.
- PAKO picks the coupon path with `Sef:Mode`: `InProcess` (default, PAKO signs and sends), `Shadow` (PAKO signs, SEF
  gets Training copies), `Remote` (SEF signs). Shadow and Remote need `Sef:BaseUrl`; each company's SEF
  credential is stored encrypted in `sef_credentials` (platform admin, `PUT api/companies/{id}/pos/sef-credential`,
  checked against `GET /v1/tenant`). `Sef:ApiKey` is retired: PAKO refuses to start while it is set.
- `Remote` is refused outside Development unless `Sef:AllowRemote=true`, and that flag stays off in hosted environments.
  In Remote the SEF signs and sends; PAKO stores `AtkStatus.SefManaged` (never sent by PAKO), reads the state back with
  `SefCouponSync`, refuses till-signed coupons, seeds the SEF numbering floor at link and freezes the fiscal identity
  of a linked register. Blockers (iv) and (ix) in `docs/SEF_CUTOVER.md` section 8 are still open, (iii) awaits Erion's confirmation, `Sef:Mode` is still
  process-wide, and the section 10 acceptance checklist must be complete (with Erion's written go) first.
  Rollback: drain `SefManaged` rows with `POST pos/sef/sync` before InProcess; after switching back to Remote and
  before any sale, run `atk-verify` on every linked register and confirm the SEF `couponIdFloor` (section 7). Remote
  sales refuse with 409 `PosSefFloorStale` while PAKO holds a self-issued coupon above `pos_registers.SefCouponIdFloor`.
- `Local` (desktop only): PAKO talks to Sef.Local over `http://127.0.0.1`; needs `Desktop:Enabled`, `Sef:BaseUrl` and
  `Sef:LocalToken`; never reads `Sef:AllowRemote`. Sef.Local sends to ATK on its own (no manual submit). A desktop with
  an `atk.json`, a `sef/sef.db` or a `sef-secrets.json` and a broken or missing Sef.Local config fails sales, it never
  falls back to InProcess. Runbook, restore, clock guard and
  Windows steps: `docs/SEF_CUTOVER.md` section 11; Sef.Local settings and CLI: the `sef` repo README.
- `sef.db` (Sef.Local) is never rolled back by a desktop restore: the backup's copy is placed only over an absent or
  pristine store, frozen by `mark-restored` (onboarding a frozen register is refused; create a new till and onboard it).
- Sef.Local gotchas: coupons share one `IssuedAt` floor per tenant (a far-ahead clock blocks signing until support runs the audited, lock-gated `Sef.Local reset-clock-floor`, `docs/SEF_CUTOVER.md` 11.5); write-once
  triggers only hold with `PRAGMA recursive_triggers=ON` (set on every connection by `SqlitePragmas`; without it
  `INSERT OR REPLACE` bypasses them); `VACUUM INTO` output must be switched to WAL or `SchemaGuard` and the host exit 78;
  Sef.Local refuses Kestrel and `HTTP_PORTS` config, so the desktop's `SefLocalProcess` spawns with a clean allowlisted env
  and does not inherit `process.env`; `Pako.Tests` references the `Sef.Local` package. ASP.NET Core builds the validation metadata of
  record contracts lazily and not thread-safely (concurrent first requests got 500 "No property found that maps to
  constructor parameter"); `ModelMetadataWarmup` (`Sef.Hosting`) validates every bound record type at startup, so keep
  new request contracts reachable from a controller action parameter.
- Dev fiscal key: Development may use it without the flag; Testing needs `Pako:AllowDevFiscalKey`; every other
  environment refuses that flag at startup, and it must never be set in production. Dev databases from
  before Plan 3 must be recreated (migrations `AddSefRemoteSupport` and SEF `InitialSefSchema` were regenerated).
- SEF host: `SEF_KEY` (or `SEF_KEY_<ID>` + `SEF_KEY_ACTIVE`) outside Development; `Sef:AllowDevKey` only in
  Development and Testing. Config table in the `sef` repo README.
- A SEF change is made, tested and released in the `sef` repo (its `docs/RELEASING.md`), then PAKO bumps the pin. Never
  re-tag a release; fix forward with a new version. History of the lift: `docs/SEF_CUTOVER.md` section 9.

## Conventions

- **Money math lives in the domain** (`DocumentLineCalculator`, `TaxComputationService`), never in
  a controller and never in the browser.
- **Posting rules are R-numbered** (`60_Posting_Rules`). Name the rule in the test:
  `Post_RefusesLineOnControlAccount_R04`.
- **Localization is additive.** Backend strings go in `Resources/ErrorMessages.resx` *and*
  `.sq.resx`; web strings go in `apps/web/src/i18n/messages.ts` in EN and SQ. **Add keys; never
  rename or delete one.**
- **One EF migration per day, announced.** Rebase on `main` before generating. Never edit a merged
  migration — model snapshots do not merge.
- **Accounts are deactivated, never deleted** (R26), and account codes are never edited in place
  (R25).

## Report suite conventions

- Exports are language-aware: labels come from `ExportLabels` (`Export_*` keys in both resx files),
  chosen by `Accept-Language`; the web sends it (`apps/web/src/api/client.ts`). Enum cell values
  (document type, journal, aging bucket) are translated under `sq`.
- Export actions carry `[ProducesXlsx]`; errors on export routes return 400 JSON, not a file.
- `reports/checks` needs real-data setup to pass: accounts with `CashFlowCategory`, tax definitions
  with `AtkBook`, no payable lines without a partner. The opening-balance-clearing account `390100`
  resolves to Operating for cash flow. `books-match-vat-return` is informational on the web:
  reverse-charge purchases legitimately differ.
- Contract changes: additive where possible; where a shape changed it was announced and the client
  regenerated in the same commit.
- Row click-through: `ReportSourceResolver` (`Pako.Api/Services`) turns a journal entry into a
  `SourceKind` (`ReportSourceKinds`: Invoice, SalesReturn, Bill, PurchaseReturn, PayrollRun,
  StockDocument, JournalEntry as fallback) plus `SourceId`, always company-scoped. Report row records
  carry these as trailing optional members next to `AccountId`/`PartnerId`/`ItemId`.
- A new report gets row links by passing `getRowLink` (`DataGrid`) or `rowLink`/`ReportRow.href`
  (`ReportGrid`) built with `apps/web/src/lib/entityLinks.ts` (`entityPath`, `accountPath`,
  `partnerPath`, `itemPath`); never hand-write routes in a tab. Table in `docs/REPORTS.md`.
- Records in `Pako.Api.Contracts` must not have a non-nullable struct with a default (`Guid X =
  default`): it breaks `/openapi/v1.json`; use `Guid? X = null`. `ContractOpenApiSchemaTests` enforces it.

## Where the plan lives

Read these on demand — they are not loaded automatically.

| File | What |
| --- | --- |
| `docs/ACCOUNTANT_MILESTONE.md` | Plan of record: "one month, closed and filed", 12 weeks, 3 checkpoints |
| `docs/BACKEND_BRIEF.md` | Backend lane — tasks B1–B15 with acceptance criteria |
| `docs/FRONTEND_BRIEF.md` | Frontend lane — tasks F1–F12 with acceptance criteria |
| `docs/AI_BACKEND_AGENT.md` | Full operating manual for an agent working the backend lane |
| `docs/AI_FRONTEND_AGENT.md` | Full operating manual for an agent working the frontend lane |
| `docs/ODOO_COMPARISON.md` | Why numbering, account hierarchy, period locking and dimensions are designed the way they are |
| `docs/ARCHITECTURE.md` | Module breakdown (current as of 2026-09-08) |
| `docs/V2_PARALLEL_TRACKS.md` | The previous release plan — Tracks A/B/C |
| `docs/BUILD_LOG.md` | Archive. History only. |

Lane-specific rules load automatically when you touch `backend/` or `apps/web/` — see
`.claude/rules/`.

## Working in parallel

Two developers, split by layer. The API is the contract between them:

1. **Contract before implementation.** Records + a stub controller returning a realistic fixture,
   merged in their own commit, with the fixture saved as JSON at `apps/web/src/mocks/` and the
   NSwag client regenerated in the same commit.
2. The fixture becomes the web mock now and the test's expected payload later.
3. Never change a response shape after its contract commit without saying so explicitly.

## Stop and ask — open decisions

- Attachments on documents, partners, or both; is OCR expected in the same breath? *(F11 built
  document-level attachments only, fully mocked pending a real backend — see feat/fe-mvp.)*
- Who may override an invoice number, and what happens to documents already numbered `INV-0001`?
- Does ATK accept a sales return as a nota kreditore? (needs the partner accounting firm)

## Frontend-lane decisions made (worth confirming, not silently final)

Made on `feat/fe-mvp` where `ACCOUNTANT_MILESTONE.md`/`FRONTEND_BRIEF.md` gave no house
recommendation — each documented with its reasoning in the relevant commit, not picked silently:

- **Item saved with no default accounts**: superseded. `ItemsController` now requires revenue,
  expense and inventory default accounts (`ItemDefaultAccountsRequired`) and the item form keeps
  Save disabled until all three are set.
- **Manual journal line description autofill**: defaults to the *previous line's* description —
  `FRONTEND_BRIEF.md` names a specific person to consult on this one ("ask Adonis from what"), so
  treat this as a default awaiting explicit sign-off, not settled.
- **Lock exception grantor**: gated the same way `MembersPanel.tsx` already gates admin-only
  actions (`FirmAdmin`/`ClientAdmin`, excluding `FirmAccountant`) — no narrower role model exists
  in this repo to draw a tighter line.

## Web shared UI (UI/UX workstream)

- **Server-side list search**: `usePagedGrid` + `serverSideColumns` (`components/data-grid/usePagedGrid.ts`)
  read page/size/sort/`q`/column filters from the DataGrid URL state and call the `…/paged`
  endpoints (partners, invoices, bills, journal entries; `search`, `sort`, `documentType`,
  `excludeDocumentType`, `state`, `from`/`to`). Lists that still load everything (`*All`) filter
  client-side across the full set.
- **Dates**: `<Input type="date">` and `type="month"` render `DatePicker`/`MonthPicker`
  (`components/ui/date-picker.tsx`); the value stays `yyyy-MM-dd`/`yyyy-MM`, the display is
  `dd.mm.yyyy`, and `onChange` still receives `e.target.value`. `time`/`datetime-local` stay native.
- **Nav per business type**: `config/navLayout.ts` is the one table (category order, lead items,
  visible count, firm overlay); sidebar prefs are stored per layout scope. Nothing is removed from
  reach, and module/pack gating in `Sidebar.tsx` is untouched.
- Use `Checkbox`, `Select`, `TabButton`, `EmptyState`, `useConfirm` (never `window.confirm`) and
  theme tokens (`text-warning-foreground`, `bg-success`, …) rather than raw elements or palette colours.
- Tests choose a custom `Select` option with `chooseOption` (`src/test/chooseOption.ts`).
