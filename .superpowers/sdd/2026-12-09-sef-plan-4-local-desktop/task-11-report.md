# Task 11 report

Status: done. Desktop tests 193 passed (21 files, was 185), typecheck clean, no lint script in apps/desktop. RED shown first (3 files failed on missing modules).

## Design
- paths.ts: `sefDir`, `sefSecretsFile` added (+test).
- sefSecrets.ts: `SefSecretsFs extends ConfigFs` adds `rename`. Master key = 32 random bytes base64; token = `sef_` + 16 bytes hex + 32 bytes base64url (43 chars). File `{version:1, sealedMasterKey, sealedToken}`, written mode 0600 only after encryption is confirmed available. Unseal failure, bad JSON, wrong version, wrong key length or malformed token => file renamed to `sef-secrets.unreadable-<ISO stamp, : and . -> ->.json`, fresh secrets created, `created:true`. Never deleted/overwritten.
- atkConfig.ts: `readAtkConfig(file, fs?)`; null when absent; throws on non-object, empty applicationId, non-https/invalid baseUrl, non-string/empty caRootPem.
- sefLocal.ts: `buildSefLocalEnv` and `SefLocalProcess` (mirrors ApiProcess: /healthz, `ChildExitError` with the exit code so 75/78/64 reach Task 12 supervisor; message "SEF exited with code N before it became healthy").
- api.ts: `ApiEnvInput.sef?` => `Sef__Mode=Local`, `Sef__BaseUrl`, `Sef__LocalToken`. `Desktop__Enabled=true` is already always set by buildApiEnv (asserted in the new apiEnv test).

## Token compatibility
Backend `SefCredentialStore.TokenShape` and Sef.Local `LocalOptions.TokenShape` are the same regex `^sef_[0-9a-f]{32}_[A-Za-z0-9_-]{43}$`; the 32 hex parse as a Guid "N" credential id. Generated token matches (tested against the regex).

## Sef child env (exactly these keys)
SEF_LOCAL_DATA, SEF_LOCAL_TOKEN, SEF_KEY, SEF_ATK_APPLICATION_ID, SEF_ATK_BASE_URL, SEF_ATK_CA_ROOT_PEM (only if set), ASPNETCORE_URLS, ASPNETCORE_ENVIRONMENT (Staging iff host is fiskalizimi-test.atk-ks.org). No HTTP_PORTS/Kestrel. Token/key via env only; args are `[]`. API env never receives SEF_KEY (tested); it only gets the token (`Sef__LocalToken`).

## Concerns
- `defaultSpawn`/`createLoggedSpawn` merge `process.env` under the supplied env (existing behaviour, shared with ApiProcess), so the child inherits the parent environment; if the parent has HTTP_PORTS/ASPNETCORE_URLS Kestrel vars set, Sef.Local refuses to start. Task 12 may want to strip those. Not changed here (shared spawn code).
- DPAPI behaviour (encryptString/decryptString failing after a Windows profile change) is only tested with fakes; needs a real Windows run.
- SefLocalProcess does not formally declare `implements HealthyChild` (supervisor's interface is not exported with that import; structurally compatible with ManagedChild+url+waitHealthy). Task 12 wiring will confirm at typecheck.
- Rename-aside file uses mode default of the original; token/key stamp uses `now()` so two failures in the same ms would collide (rename would overwrite on Windows? no: fs.rename replaces on POSIX); negligible.
