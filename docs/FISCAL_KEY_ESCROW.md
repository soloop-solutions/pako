# Fiscal key escrow procedure

Custody of `PAKO_FISCAL_KEY`, the master key that protects every register's ATK signing key.
Code facts below were checked against `backend/Pako.Api/Services/Fiscal/FiscalKeyProtector.cs`,
`FiscalKeyMigration.cs` and `backend/Pako.Api/Program.cs`. Items in `[ERION TO FILL: ...]` are
decisions only Erion makes.

## 1. What the key protects

- One ECDSA P-256 private key per POS register, generated server-side at onboarding. Each register's
  coupons are signed with it.
- Stored in `PosRegister.EncryptedPrivateKeyPem` as `fk1.<keyId>.<nonce>.<ciphertext>.<tag>`
  (base64 parts): AES-256-GCM, 12-byte nonce, 16-byte tag, AAD `pako-fiscal-key:<registerId>`.
  A blob copied to another register's row does not decrypt.
- Read only through `IFiscalKeyProtector` (`Protect`/`Unprotect`). Never select, return or log that
  column.
- `PAKO_FISCAL_KEY` is the AES key that wraps all of them. It is not stored in the database.

## 2. Where the key lives, format, generation

- Environment variable (any .NET configuration source) on the API host: `PAKO_FISCAL_KEY`.
- Format: base64 of exactly 32 bytes. Anything else fails startup ("must be a base64-encoded 32-byte key").
- Generate (from the ATK audit, section 18): `openssl rand -base64 32`. Never reuse a key across
  environments. Never commit it, paste it in tickets or logs.
- Setting both `PAKO_FISCAL_KEY` and `PAKO_FISCAL_KEY_V1` fails startup ("configured twice", `FiscalKeyProtector.cs:54`).
- Plain `PAKO_FISCAL_KEY` has key id `v1`. Named keys `PAKO_FISCAL_KEY_<ID>` (id 1-16 letters or
  digits, lowercased) have id `<id>`. The id is written into each blob.
- Hosted Production refuses to start without a key (`Program.cs`, `strictFiscalConfig`).
- Development and Testing use a built-in `dev` key derived from a constant in source, only when no key
  is configured (`FiscalKeyProtector.cs:58-63`). It is public. Blobs written under it are worthless as protection and must never reach production data.
- Desktop edition is exempt: without a key it boots, warns, and refuses fiscal onboarding and
  server-side signing. Desktop key custody is undecided (ATK audit section 18).

## 3. Rotation

What the code does:

- Configure the new key as `PAKO_FISCAL_KEY_V2` (suggested name), keep the old one configured, set
  `PAKO_FISCAL_KEY_ACTIVE=v2`. Without `_ACTIVE`, the active key defaults to `v1` when a v1 key
  exists (plain `PAKO_FISCAL_KEY` or `PAKO_FISCAL_KEY_V1`), `FiscalKeyProtector.cs:68`. **A forgotten
  `_ACTIVE` does not stop startup: the old v1 key silently stays active and new blobs keep using it.**
  Startup fails only when several keys are configured, none is `v1` and `_ACTIVE` is unset (`:69`), or
  when `_ACTIVE` names an unconfigured key.
- New and re-onboarded registers are encrypted under the active key. Existing blobs stay readable
  as long as the key named in their blob is still configured.
- Startup `FiscalKeyMigration` only encrypts legacy plaintext rows (those not starting with `fk1.`).
  It does not touch rows already `fk1.`. **There is no automatic re-encryption on rotation, and no
  command or endpoint for it in the repo.** The ATK audit lists this as open.

Consequence: rotating the active key does not retire the old key. Removing the old key from
configuration makes every register still encrypted under it unreadable (`FiscalKeyUnreadableException`),
the same as a loss (section 4). Until a re-encryption tool exists, keep every key that any row
still references.

Manual re-encryption (gap, not implemented): would need a one-off job that, per register, runs
`Unprotect` then `Protect` under the active key, round-trip checks like `FiscalKeyMigration` does,
in one transaction. Build and test on a staging copy first. Do not hand-edit the column.

Rotation steps (suggestion, with the limitation above):
1. Generate the new key (section 2) and store its escrow copy before deploying.
2. Deploy with old key plus new key plus `PAKO_FISCAL_KEY_ACTIVE=<new id>`.
3. Verify by decrypting, not by startup or training mode: startup never decrypts an existing `fk1.`
   blob, and a training-mode coupon is signed with a throw-away key. Run the key check in section 6
   (every register must report `ok`) against a staging copy with the new configuration.
4. Confirm the switch took effect: a newly onboarded or re-onboarded register's blob must start
   with `fk1.<new id>.` (suggestion: inspect the first two dot-separated parts only, never the rest).
   If it still shows `fk1.v1.`, `PAKO_FISCAL_KEY_ACTIVE` is missing or not applied.
5. Keep the old key configured and escrowed until a re-encryption job exists and has been verified.

## 4. Loss scenario

If every copy of a key is lost:

- Every register whose blob names that key id cannot be decrypted. No server-side signing, and a
  manually uploaded certificate cannot be validated against the held key (`PosController.cs:223`
  decrypts it for the public-key comparison).
- Each affected register must be re-onboarded with ATK (new key, new CSR, new certificate). Re-onboarding
  is refused while the register has Pending coupons (ATK audit, 31.5), so those must be resolved first.
- Coupons already signed and stored as Pending do not need the key: their signature is in
  `fiscal_documents`, which is write-once, and sending them to ATK still works.
- There is no recovery from the database alone. AES-256-GCM cannot be brute-forced.
- Not verified: whether ATK permits or charges for re-onboarding many registers, and how long it takes.

## 5. Escrow and custody

Not verifiable from code, to be completed by Erion:

| Item | Value |
| --- | --- |
| Custodians holding an escrow copy | [ERION TO FILL: custodian names] |
| Storage location of escrow copy | [ERION TO FILL: storage location of escrow copy] |
| Date of last restore drill | [ERION TO FILL: date of last restore drill] |

Principles (suggestions): at least two custodians, each copy stored apart from the database backups
(a backup that sits beside its own key protects nothing), every key id still referenced by any row
escrowed, access logged, the escrow list reviewed when a custodian changes.

Not verified by me: where the production API is hosted, how `PAKO_FISCAL_KEY` is injected there,
whether database backups exist and where, and who holds the key today.

## 6. Restore drill checklist

Run against a staging database copy and a staging API, never production. Record the date in section 5.

**The restored API must not reach ATK.** The backup holds Pending coupons, and `AtkCouponRetryJob`
(started by `BackgroundJobsHostedService`, `Program.cs`) sends them within a minute of startup. Start
the drill API with `BackgroundJobs__Enabled=false` (configuration key `BackgroundJobs:Enabled`) and
an `ATK_BASE_URL` that is unreachable (for example `http://127.0.0.1:9/`) or ATK's test environment,
and not with `ASPNETCORE_ENVIRONMENT=Production` (hosted Production refuses a test or non-https URL).

What proves the key: only an actual decryption. Startup does not decrypt existing blobs
(`FiscalKeyMigration` touches legacy plaintext rows only), and training mode never reads
`EncryptedPrivateKeyPem` (it signs with a key generated per coupon). A clean startup and a training
coupon therefore prove nothing about the escrowed key.

Key check (manual procedure, no production code): a throw-away .NET 10 file-based script, kept
outside the repo, that decrypts every register's blob with `IFiscalKeyProtector.Unprotect` and prints
only `ok` or `FAILED` per register id, never the key:

```csharp
#:sdk Microsoft.NET.Sdk.Web
#:project <repo>/backend/Pako.Api/Pako.Api.csproj
using Microsoft.Extensions.Configuration;
using Npgsql;
using Pako.Api.Services.Fiscal;

var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
var keys = FiscalKeyProtector.From(config, allowDevFallback: false);
await using var db = new NpgsqlConnection(config["CHECK_DB"]);
await db.OpenAsync();
await using var cmd = new NpgsqlCommand("SELECT \"Id\", \"EncryptedPrivateKeyPem\" FROM pos_registers WHERE \"EncryptedPrivateKeyPem\" IS NOT NULL", db);
await using var rows = await cmd.ExecuteReaderAsync();
var failed = 0;
while (await rows.ReadAsync())
{
    var id = rows.GetGuid(0);
    try { keys.Unprotect(rows.GetString(1), id); Console.WriteLine($"{id} ok"); }
    catch (Exception ex) { failed++; Console.WriteLine($"{id} FAILED {ex.GetType().Name}"); }
}
Console.WriteLine(failed == 0 ? "all readable" : $"{failed} unreadable");
return failed == 0 ? 0 : 1;
```

Run it as `PAKO_FISCAL_KEY=... CHECK_DB="<scratch connection string>" dotnet run check-fiscal-keys.cs`
(plus `PAKO_FISCAL_KEY_<ID>` for every other key id in the data). It reads the database only.
Checked 2026-12-07 against a scratch table: the right key prints `ok`, a wrong 32-byte key prints
`FAILED FiscalKeyUnreadableException` and exits 1.

1. Take a recent database backup and restore it to a scratch database (not the production host).
2. Retrieve the escrow copy from the custody location in section 5. Note who did it and how long it took.
3. Confirm its length: it must decode to 32 bytes (suggested: `printf '%s' "$KEY" | base64 -d | wc -c` prints 32).
4. Start a staging API against the restored database with only that key as `PAKO_FISCAL_KEY`
   (and `PAKO_FISCAL_KEY_<ID>` + `PAKO_FISCAL_KEY_ACTIVE` for every key id present in the data),
   `BackgroundJobs__Enabled=false` and an unreachable or test `ATK_BASE_URL` (see above). Startup
   must complete without throwing; this checks only the key's format, not that it is the right key.
5. Check which key ids the rows use: `SELECT split_part("EncryptedPrivateKeyPem", '.', 2), count(*)
   FROM pos_registers GROUP BY 1;` (suggestion: verify the real table and column names first). Every
   id must be configured.
6. Run the key check above against the restored database. Every register must print `ok`.
   Optionally also make one server-signed test sale (SEF mode, no till signature) on a restored
   register: it must be stored as Pending, not refused with `PosFiscalKeyUnavailable`. The
   register's certificate must be valid today, since an expired certificate is refused before the
   key is read.
7. Negative test: run the key check with a wrong 32-byte key. Every register must print `FAILED`
   and the script exits 1; it writes nothing. (A server-signed sale under the wrong key is refused
   with 503 `PosFiscalKeyUnavailable` and nothing is saved.)
8. Destroy the scratch database and any copies of the key on the test machine. Record the drill date.

## 7. Open questions for ATK

Regulatory context: `docs/ATK_SEF_ARCHITECTURE_OPTIONS.md` (requirements R1 to R6, questions Q1 to
Q6; not present on branch `feat/sef-separation` when this was written, so the section numbers were
not re-checked) and `docs/ATK_CERTIFICATION_AUDIT.md` section 18.

This document does not claim compliance. In particular:

- Whether a master key held on a server meets Neni 34.2 ("high security level") is **unconfirmed**.
  The reading is ours, ATK has not answered.
- Whether ATK expects the master key in a KMS or HSM. Today it is an environment variable. The audit
  lists HSM/KMS custody as not done.
- Whether the server holding every register's key conflicts with Neni 31.5 "private key per instance"
  (audit section 18 marks this open).
- Whether the absence of automatic re-encryption on rotation is acceptable to ATK.
- Whether re-onboarding all registers after a key loss is permitted without penalty.

Put these in the question set to ATK (plan task: draft the questions, spec section 9).
