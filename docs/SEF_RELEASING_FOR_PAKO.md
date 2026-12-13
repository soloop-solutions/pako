# SEF in PAKO: consuming a release, bumping the pin, secrets

SEF (the fiscal service) lives only in the private repository `soloop-solutions/sef`. `pako` holds no SEF source.
How a SEF release is made is in that repository's `docs/RELEASING.md`; this page covers the PAKO side. Feed details
and the dev loop for changing SEF and PAKO together without a release: `docs/SEF_CUTOVER.md` section 13.

## What PAKO consumes

- **Packages.** `Sef.Fiscal.Xk`, `Sef.Core`, `Sef.Client` (`Pako.Api`) and `Sef.Fiscal.Xk`, `Sef.Local` (`Pako.Tests`),
  with their dependencies `Sef.Contracts` and `Sef.Hosting`, from GitHub Packages
  (`https://nuget.pkg.github.com/soloop-solutions/index.json`). `nuget.config` names that feed `github-soloop` and maps
  `Sef.*` to it; it holds no credentials. Every `Sef.*` `PackageReference` uses `$(SefVersion)` from
  `backend/Directory.Build.props`.
- **Desktop binary.** `scripts/build-desktop.mjs` calls `scripts/sef/fetch-sef-local.mjs`, which downloads
  `Sef.Local-win-x64-<version>.zip` and its `.sha256` from release `v<version>`, refuses to extract when the zip does not
  hash to `localZipSha256` in `sef.version.json`, and extracts to `apps/desktop/resources/sef`. `PAKO_DESKTOP_SEF_EXE`
  stays the dev override.
- **Pin.** `sef.version.json` (`version`, `commit`, `localZipSha256`) and `<SefVersion>` in `backend/Directory.Build.props`.
  `SefVersionPinTests.AllReferencesUseThePinnedVersion` fails when they disagree.

## Bumping to a new SEF release

1. The release `vX.Y.Z` exists in `soloop-solutions/sef`, is not a draft, and has the three assets
   (`Sef.Local-win-x64-X.Y.Z.zip`, `.zip.sha256`, `test-report-X.Y.Z.trx.zip`):
   `gh release view vX.Y.Z -R soloop-solutions/sef`.
2. Take the zip hash from the release: `gh release download vX.Y.Z -R soloop-solutions/sef -p '*.zip.sha256' -O -`.
3. Edit `sef.version.json`: `version` to `X.Y.Z`, `localZipSha256` to that hash, `commit` to the commit the tag points at
   (`gh api repos/soloop-solutions/sef/commits/vX.Y.Z --jq .sha`). The gate and the dossier fail when the tag resolves to
   another commit.
4. Edit `backend/Directory.Build.props`: `<SefVersion>X.Y.Z</SefVersion>`.
5. Move every `sef:<path>@v<old>` reference in `docs/certification/controls.json` to `@vX.Y.Z`. Check that each path
   still exists at the new tag: `node scripts/sef/dossier.mjs --check-controls`.
6. Build and run the pin test:
   `dotnet build backend/Pako.Tests/Pako.Tests.csproj` and
   `dotnet test backend/Pako.Tests/Pako.Tests.csproj --no-build --filter "FullyQualifiedName~SefVersionPinTests"`.
   A quick release-only check: `pnpm sef:release-gate --only sef-release`.
7. Commit the three files together, then run the full `pnpm sef:release-gate` on that commit before any release of
   PAKO, and build the dossier from its results (`docs/SEF_CUTOVER.md` section 12).

The gate refuses a prerelease (a `-` in the version or a release flagged prerelease) and `controls.json` references that
name another version. Never point PAKO at a prerelease or a dev version in a commit, and never re-tag a SEF release: fix forward with a new
version.

## Tokens and secrets

None of these goes into a file in either repository.

| Where | What | How |
| --- | --- | --- |
| Developer machine, restore | Classic token with `read:packages` | User-level NuGet config, source name `github-soloop` (`docs/SEF_CUTOVER.md` section 13). Without it restore fails with `NU1301 ... 401`. |
| Developer machine, desktop build, gate and dossier | Read access to the private `soloop-solutions/sef` repo (release assets, contents at the tag) | `gh auth login`, or `GH_TOKEN` with `repo` scope. |
| CI `ci.yml` and `desktop-windows.yml`, restore | Workflow `GITHUB_TOKEN` with `permissions: packages: read` | Passed as `NuGetPackageSourceCredentials_github-soloop`. Each of the six packages must grant the `pako` repository Read access in its package settings. |
| CI `desktop-windows.yml`, `Sef.Local` download | Repository secret `SEF_RELEASE_TOKEN` | Passed as `GH_TOKEN` to `pnpm build:desktop`. `GITHUB_TOKEN` cannot read another private repository, so this must be a token that can read `soloop-solutions/sef` releases: a fine-grained token on that repository with `Contents: read`, or a classic token with `repo`. Erion creates it in the `pako` repository settings (Secrets and variables, Actions). Without it the build stops with `fetch-sef-local: no GitHub token`. |
| Docker image (`backend/Dockerfile`) | BuildKit secret `nuget_token`, a token with `read:packages` | Mounted only for `dotnet restore`; never in a layer, build arg or env of the image. |

### Docker build

From the repository root, with the token in a file outside the build context:

```bash
docker build -f backend/Dockerfile --secret id=nuget_token,src=$HOME/.config/pako/nuget_token -t pako-api .
```

or from an environment variable: `--secret id=nuget_token,env=NUGET_TOKEN`. BuildKit is required (the default
builder in current Docker). Whatever host or service builds the image for deployment must supply this secret; a build
without it fails at `dotnet restore` because the `Sef.*` packages cannot be fetched.
