# SEF Plan 7: SEF as its own repo with versioned releases

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax.

**Goal:** SEF lives only in the private repo `soloop-solutions/sef`; PAKO consumes pinned, released versions (NuGet packages for the libraries, a released `Sef.Local` win-x64 binary for the desktop). `pako` carries no SEF source.

**Architecture:** The `sef` repo (seeded from `git subtree split -P sef`, 60 commits, already pushed to `main`) builds, tests and releases on a `vX.Y.Z` tag: six packages to GitHub Packages (`Sef.Contracts`, `Sef.Client`, `Sef.Fiscal.Xk`, `Sef.Core`, `Sef.Hosting`, `Sef.Local`), plus `Sef.Local-win-x64-X.Y.Z.zip`, its SHA-256, and a test report as release assets. `pako` replaces `ProjectReference` with `PackageReference` at one pinned version recorded in `sef.version.json`, and the desktop build downloads and verifies the released binary. The release gate and dossier record the SEF version and hash.

**Tech Stack:** .NET 10, NuGet via GitHub Packages (`https://nuget.pkg.github.com/soloop-solutions/index.json`), GitHub Actions, Node scripts in `scripts/sef` and `scripts/build-desktop.mjs`.

## Global Constraints

- Nothing is pushed to `pako` `main` until Task 6 is done and Erion says go. The `sef` repo push of the split history is already done and authorised.
- No SEF source may remain under `pako/sef/` after Task 6.
- Repo rules (CLAUDE.md): no inline code comments; short commit messages, no Co-Authored-By; stage by name, never `git add -A`; localization additive; generated client never hand-edited.
- Secrets never enter a repo: the package feed token lives in a user-level `~/.nuget/NuGet.Config` and in CI secrets, never in `nuget.config` committed to either repo.
- `Sef:AllowRemote` stays unset.
- A release is immutable: never re-tag; fix forward with a new version.

## Review Focus

- A consumer restore with no token: a clear failure naming the missing token, not a hang or a silent fallback to a stale cache.
- Pinned version drift: `Pako.Api`, `Pako.Tests` and the desktop build must all use the same SEF version, enforced by a test.
- The downloaded `Sef.Local` binary: refused on SHA-256 mismatch, never executed.
- The gate must not pass while the pinned SEF version has no release or no green test report.
- A dev loop for changing SEF and PAKO together without publishing a release (local feed override documented and tested).

---

### Task 1: Release pipeline in the `sef` repo

**Files (in a clone of `soloop-solutions/sef`):**
- Create: `Directory.Build.props` (shared package metadata, `Version` read from the git tag, `RepositoryUrl`), `.github/workflows/ci.yml` (build and test `Sef.slnx` on every push), `.github/workflows/release.yml` (on tag `v*`), `docs/RELEASING.md`
- Modify: `src/Sef.Contracts`, `Sef.Client`, `Sef.Fiscal.Xk`, `Sef.Core`, `Sef.Hosting`, `Sef.Local` csproj files: `IsPackable` true; `Sef.Cloud` and the test projects `IsPackable` false.

**Interfaces:**
- Produces: package ids as above at version `X.Y.Z` from the tag; release assets `Sef.Local-win-x64-X.Y.Z.zip`, `Sef.Local-win-x64-X.Y.Z.zip.sha256`, `test-report-X.Y.Z.trx.zip`.

- [ ] Step 1: In the `sef` clone, add the props, workflows and `RELEASING.md`; `release.yml` runs `dotnet test Sef.slnx`, `dotnet pack` for the six packages, `dotnet publish src/Sef.Local -r win-x64 --self-contained -c Release`, zips and hashes it, pushes packages with `GITHUB_TOKEN` (`packages: write`), and creates the GitHub release with the assets.
- [ ] Step 2: Verify locally: `dotnet pack` produces six `.nupkg` with the expected ids and a version taken from `-p:Version=0.0.0-local`; `dotnet test Sef.slnx` is green.
- [ ] Step 3: Commit to a branch, push, open the repo's first PR; do not tag yet.

### Task 2: First release `v0.1.0` of SEF

**Files:** none in `pako`; `sef` repo tag.

- [ ] Step 1: After Task 1 merges and Erion approves, tag `v0.1.0` on the `sef` repo and let `release.yml` run.
- [ ] Step 2: Verify: six packages are visible in the `sef` repo's Packages tab; the release has the three assets; `sha256sum -c` passes on the downloaded zip.
- [ ] Step 3: Record the version, the zip hash and the commit in `sef.version.json` in the `pako` merge branch (Task 3 creates the file).

### Task 3: PAKO consumes packages

**Files (merge branch `merge/sef-stock-into-main`):**
- Create: `sef.version.json` (`{ "version": "0.1.0", "localZipSha256": "..." }`), `backend/Directory.Packages.props` or a `<SefVersion>` property read from it, `nuget.config` (source URL only, no token), `backend/Pako.Tests/SefVersionPinTests.cs`
- Modify: `backend/Pako.Api/Pako.Api.csproj`, `backend/Pako.Tests/Pako.Tests.csproj` (ProjectReference to `..\..\sef\src\...` becomes PackageReference), `.github/workflows/*.yml` (restore with `GITHUB_TOKEN` or a read token).

**Interfaces:**
- Consumes: packages from Task 2.
- Produces: `SefVersionPinTests.AllReferencesUseThePinnedVersion` asserting every `Sef.*` PackageReference version equals `sef.version.json` `version`.

- [ ] Step 1: Write `SefVersionPinTests.AllReferencesUseThePinnedVersion` (parses the csproj files and `sef.version.json`); run it, expect FAIL (still project references).
- [ ] Step 2: Replace the ProjectReferences with PackageReferences using the pinned version; `SefLocalModeTests` uses the `Sef.Local` package.
- [ ] Step 3: `dotnet build` and run `SefLocalModeTests`, the fiscal suite and `SefVersionPinTests`; expect PASS.
- [ ] Step 4: Document the dev loop (`dotnet nuget add source <local dir> -n sef-local`, `dotnet pack` in the `sef` clone with a prerelease version) in `docs/SEF_CUTOVER.md`.
- [ ] Step 5: Commit.

### Task 4: Desktop build uses the released binary

**Files:** Modify `scripts/build-desktop.mjs`, `scripts/build-desktop.test.mjs`; Create `scripts/sef/fetch-sef-local.mjs` and its test.

**Interfaces:**
- Produces: `fetchSefLocal({ version, sha256, outDir, download })` which downloads `Sef.Local-win-x64-<version>.zip` from the `sef` release (token from `GH_TOKEN` or `gh auth token`), refuses on SHA-256 mismatch (throws before extracting), and extracts to `apps/desktop/resources/sef`.

- [ ] Step 1: Write failing tests: mismatch hash throws and extracts nothing; matching hash extracts; missing token names the variable to set.
- [ ] Step 2: Implement; replace the `dotnet publish sef/src/Sef.Local` step in `build-desktop.mjs` with `fetchSefLocal` reading `sef.version.json`; keep `PAKO_DESKTOP_SEF_EXE` as the dev override.
- [ ] Step 3: Run `node --test scripts/*.test.mjs` and the desktop vitest; expect PASS. Commit.

### Task 5: Gate and dossier record the SEF version

**Files:** Modify `scripts/sef/suites.json`, `run-suites.mjs`, `release-gate.mjs`, `dossier.mjs`, `docs/certification/controls.json`, tests.

- [ ] Step 1: Failing tests: gate FAILs when `sef.version.json` names a version with no release or no `test-report` asset; the dossier `build.json` includes `sef: { version, localZipSha256, commit }`.
- [ ] Step 2: Remove the `sef-solution` suite from `suites.json` (it now runs in the `sef` repo's CI); replace with a `sef-release` check that queries the release via `gh release view` and verifies the report asset and the hash in `sef.version.json`.
- [ ] Step 3: In `controls.json`, `code` paths that pointed at `sef/src/...` become `sef:<path>@<version>` references; `dossier.mjs` verifies them against the release tag via `gh api` (contents at the tag) instead of the local tree.
- [ ] Step 4: Run `node --test scripts/sef/*.test.mjs`; expect PASS. Commit.

### Task 6: Remove `sef/` from `pako` and finish the merge

**Files:** Delete `sef/` from the merge branch; Modify `CLAUDE.md`, `docs/SEF_CUTOVER.md`, `docs/STOCK_SYNC.md`, `.github/workflows/*.yml`.

- [ ] Step 1: `git rm -r sef/` on the merge branch; fix any path references found by `grep -rn "sef/" scripts docs .github`.
- [ ] Step 2: Full verification on a quiet machine: `dotnet build`, `pnpm --filter web typecheck`, `pnpm sef:release-gate`, `node scripts/sef/dossier.mjs`; all green.
- [ ] Step 3: Update docs (consumption model, release process, dev loop, what needs a token). Commit.
- [ ] Step 4: Stop. Erion decides on pushing `main` and on `pako` visibility.

### Task 7: Final review

- [ ] One whole-branch review (opus) over Tasks 1 to 6; one fix wave; scoped re-review.

## Erion's steps

- E-A: create a classic or fine-grained token with `read:packages` (and `repo` for downloading release assets) and put it in `~/.nuget/NuGet.Config` and `GH_TOKEN` on each dev machine.
- E-B: in the `sef` repo's package settings, give the `pako` repository Read access to each package (GitHub UI), so `pako` CI can restore with its own `GITHUB_TOKEN`.
- E-C: approve the `v0.1.0` tag.
- E-D: code signing certificate for `Sef.Local.exe` (also the existing E5 item); until then the release is unsigned.
- E-E: decide `pako` visibility and say go before `main` is pushed.
