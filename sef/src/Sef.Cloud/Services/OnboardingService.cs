using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Sef.Cloud.Data;
using Sef.Contracts;
using Sef.Core.Keys;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Issuing;

namespace Sef.Cloud.Services;

public sealed class OnboardingService(
    SefDbContext db,
    IKeyStore keys,
    AtkFiscalClient atk,
    SefAtkOptions options,
    TimeProvider clock,
    ICredentialScope caller,
    ILogger<OnboardingService> logger)
{
    public async Task<SefRegister> CreateAsync(Guid tenantId, CreateRegisterRequest request, CancellationToken ct)
    {
        if (request.Branch is < 1 or > 999 || request.Pos is < 1 or > 999) throw Invalid("Branch and POS numbers must be between 1 and 999.");
        var fiscalizationNo = request.FiscalizationNo.Trim();
        var location = request.StoreLocation.Trim();
        if (fiscalizationNo.Length > 32) throw Invalid("The fiscalization number is too long.");
        if (location.Length > 256) throw Invalid("The store location is too long.");

        var register = new SefRegister
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Branch = request.Branch, Pos = request.Pos, BusinessId = request.BusinessId,
            NuiOrFiscalNo = fiscalizationNo, StoreLocation = location, ApplicationId = options.ApplicationId,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        var floorGiven = request.CouponIdFloor is not null || request.DailyNumberFloor is not null || request.DailyNumberFloorDate is not null;
        if (floorGiven)
        {
            if (request.DailyNumberFloor is > 0 && request.DailyNumberFloorDate is null) throw FloorInvalid("A daily number floor needs its date.");
            await ValidateFloorAsync(register, request.CouponIdFloor ?? 0, request.DailyNumberFloor ?? 0, true, ct);
            ApplyFloor(register, request.CouponIdFloor ?? 0, request.DailyNumberFloor ?? 0, request.DailyNumberFloorDate);
        }
        db.Registers.Add(register);
        Audit(AuditKinds.RegisterCreated, register, register.CreatedAt, $"Register created for branch {register.Branch}, POS {register.Pos}.");
        if (floorGiven) AuditFloor(register, register.CreatedAt);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new SefProblemException(ProblemCodes.RegisterExists, 409, "A register with this branch and POS number already exists.");
        }
        logger.LogInformation("Register {RegisterId} created for tenant {TenantId}, branch {Branch}, POS {Pos}",
            register.Id, tenantId, register.Branch, register.Pos);
        return register;
    }

    public async Task<SefRegister> SetNumberingFloorAsync(Guid tenantId, Guid registerId, NumberingFloorRequest request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var register = await FindAsync(tenantId, registerId, ct);
        await SefNumbering.LockRangeAsync(db, tenantId, register.Branch, register.Pos, ct);
        await db.Entry(register).ReloadAsync(ct);

        var unchanged = request.CouponIdFloor == register.CouponIdFloor;
        if (request.CouponIdFloor < register.CouponIdFloor) throw FloorInvalid("The coupon number floor cannot be lowered.");
        if (request.DailyNumberFloorDate < register.DailyNumberFloorDate) throw FloorInvalid("The daily number floor cannot move to an earlier day.");
        await ValidateFloorAsync(register, request.CouponIdFloor, request.DailyNumberFloor, !unchanged, ct);
        var daily = request.DailyNumberFloorDate == register.DailyNumberFloorDate
            ? Math.Max(request.DailyNumberFloor, register.DailyNumberFloor)
            : request.DailyNumberFloor;
        if (unchanged && daily == register.DailyNumberFloor && request.DailyNumberFloorDate == register.DailyNumberFloorDate) return register;

        ApplyFloor(register, request.CouponIdFloor, daily, request.DailyNumberFloorDate);
        AuditFloor(register, clock.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        logger.LogInformation("Numbering floor of register {RegisterId} set to coupon id {CouponIdFloor}, daily number {DailyNumberFloor} on {Date}",
            register.Id, register.CouponIdFloor, register.DailyNumberFloor, register.DailyNumberFloorDate);
        return register;
    }

    private async Task ValidateFloorAsync(SefRegister register, long couponIdFloor, int dailyNumberFloor, bool againstRangeMax, CancellationToken ct)
    {
        var first = CouponIds.CouponIdFor(register.Branch, register.Pos, 1);
        var last = CouponIds.CouponIdFor(register.Branch, register.Pos, CouponIds.LastSequence);
        if (couponIdFloor != 0 && (couponIdFloor < first || couponIdFloor > last))
        {
            throw FloorInvalid("The coupon number floor is outside the register's branch and POS range.");
        }
        if (dailyNumberFloor < 0) throw FloorInvalid("The daily number floor cannot be negative.");
        if (againstRangeMax && couponIdFloor < (await SefNumbering.RangeMaxAsync(db, register.TenantId, register.Branch, register.Pos, ct) ?? 0))
        {
            throw new SefProblemException(ProblemCodes.NumberingFloorBelowRange, 409, "The coupon number floor is below the highest coupon number already issued in this range.");
        }
    }

    private static void ApplyFloor(SefRegister register, long couponIdFloor, int dailyNumberFloor, DateOnly? date)
    {
        register.CouponIdFloor = couponIdFloor;
        register.DailyNumberFloor = dailyNumberFloor;
        register.DailyNumberFloorDate = date;
    }

    private void AuditFloor(SefRegister register, DateTime now) =>
        Audit(AuditKinds.NumberingFloorSet, register, now,
            register.DailyNumberFloorDate is { } date
                ? $"Numbering floor set to coupon id {register.CouponIdFloor}, daily number {register.DailyNumberFloor} on {date:yyyy-MM-dd}."
                : $"Numbering floor set to coupon id {register.CouponIdFloor}, no daily number floor.");

    private static SefProblemException FloorInvalid(string message) => new(ProblemCodes.Validation, 409, message);

    public async Task<VerifyRegisterResponse> VerifyAsync(Guid tenantId, Guid registerId, CancellationToken ct)
    {
        var register = await FindAsync(tenantId, registerId, ct);
        RequireAtkIdentity(register);
        if (string.IsNullOrWhiteSpace(register.NuiOrFiscalNo)) throw Invalid("The register has no fiscalization number.");

        var result = await CallAtkAsync(register.Id, () => atk.VerifyAsync(register.BusinessId, register.NuiOrFiscalNo,
            (ulong)register.Pos, (ulong)register.Branch, options.ApplicationId, ct));
        return new VerifyRegisterResponse(result.BusinessName, result.VerificationCode);
    }

    public async Task<SefRegister> OnboardAsync(Guid tenantId, Guid registerId, OnboardRegisterRequest request, CancellationToken ct)
    {
        if (!await TryLockAsync(tenantId, registerId, ct)) throw Busy();
        try
        {
            return await OnboardLockedAsync(tenantId, registerId, request, ct);
        }
        finally
        {
            await UnlockAsync(tenantId, registerId);
        }
    }

    private async Task<SefRegister> OnboardLockedAsync(Guid tenantId, Guid registerId, OnboardRegisterRequest request, CancellationToken ct)
    {
        var register = await FindAsync(tenantId, registerId, ct);
        if (string.IsNullOrWhiteSpace(request.VerificationCode) || string.IsNullOrWhiteSpace(request.BusinessName))
        {
            throw Invalid("The verification code and business name from ATK's verification are required.");
        }
        RequireAtkIdentity(register);

        var now = clock.GetUtcNow().UtcDateTime;
        if (IsOnboarded(register, now, request.ReplaceUnreadableKey, out var replacedKeyId))
        {
            throw new SefProblemException(ProblemCodes.RegisterExists, 409, "The register is already onboarded: its certificate is valid and its signing key is held.");
        }
        if (await db.Coupons.AnyAsync(c => c.TenantId == tenantId && c.RegisterId == registerId && c.State == Data.CouponState.Pending, ct))
        {
            throw new SefProblemException(ProblemCodes.PendingCoupons, 409, "The register has coupons waiting to be sent to ATK.");
        }

        var businessName = request.BusinessName.Trim();
        using var key = FiscalPki.GenerateKey();
        string csr;
        try
        {
            csr = FiscalPki.CreateCsr(key, register.BusinessId, (ulong)register.Branch, (ulong)register.Pos, businessName);
        }
        catch (Exception ex) when (ex is FiscalCouponException or CryptographicException or ArgumentException)
        {
            throw Invalid("The business name cannot be used in a certificate request.");
        }

        string protectedKey;
        try
        {
            protectedKey = keys.Protect(key.ExportECPrivateKeyPem(), register.Id);
        }
        catch (KeyNotConfiguredException)
        {
            throw new SefProblemException(ProblemCodes.KeyUnavailable, 503, "No key is configured to protect the register's signing key.");
        }

        var signed = await CallAtkAsync(register.Id, () => atk.SignCsrAsync(new AtkSignCsrRequest(businessName, register.BusinessId,
            (ulong)register.Branch, request.VerificationCode.Trim(), (ulong)register.Pos, options.ApplicationId, csr), ct));
        var certificatePem = signed.SignedCertificate?.Trim();
        if (!IssuedForKey(certificatePem, key, now, out var thumbprint, out var notAfter))
        {
            logger.LogWarning("ATK returned an unusable certificate for register {RegisterId}", register.Id);
            throw new SefProblemException(ProblemCodes.AtkRejected, 422, "ATK returned a certificate that does not match the register's new key.");
        }

        Archive(register, now);
        register.EncryptedPrivateKeyPem = protectedKey;
        register.CertificatePem = certificatePem;
        register.ApplicationId = options.ApplicationId;
        if (replacedKeyId is not null)
        {
            Audit(AuditKinds.OnboardKeyReplaced, register, now, $"Unreadable signing key (key id {replacedKeyId}) replaced by a new key with certificate {thumbprint}.");
        }
        Audit(AuditKinds.RegisterOnboarded, register, now, $"Certificate {thumbprint} valid until {notAfter:O}.");
        await db.SaveChangesAsync(ct);

        logger.LogInformation("Register {RegisterId} onboarded with certificate {Thumbprint} valid until {NotAfter:O}", register.Id, thumbprint, notAfter);
        return register;
    }

    public async Task<SefRegister> UploadCertificateAsync(Guid tenantId, Guid registerId, UploadCertificateRequest request, CancellationToken ct)
    {
        if (!await TryLockAsync(tenantId, registerId, ct)) throw Busy();
        try
        {
            return await UploadLockedAsync(tenantId, registerId, request, ct);
        }
        finally
        {
            await UnlockAsync(tenantId, registerId);
        }
    }

    private async Task<SefRegister> UploadLockedAsync(Guid tenantId, Guid registerId, UploadCertificateRequest request, CancellationToken ct)
    {
        var register = await FindAsync(tenantId, registerId, ct);
        var pem = request.CertificatePem;
        if (pem.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase)) throw Invalid("Send only the certificate; key material is never accepted.");
        if (string.IsNullOrEmpty(register.EncryptedPrivateKeyPem))
        {
            throw Invalid("The register holds no signing key: onboard it first. A certificate can only be uploaded for a key the SEF holds.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        X509Certificate2 certificate;
        try
        {
            certificate = X509Certificate2.CreateFromPem(pem);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw InvalidCertificate();
        }

        using (certificate)
        {
            string thumbprint;
            DateTime notAfter;
            try
            {
                var (publicKey, notBefore, until, print) = FiscalPki.ReadCertificate(pem);
                publicKey.Dispose();
                if (until <= now || notBefore > now.AddMinutes(5)) throw InvalidCertificate();
                (thumbprint, notAfter) = (print, until);
            }
            catch (Exception ex) when (ex is FiscalCouponException or CryptographicException or ArgumentException)
            {
                throw InvalidCertificate();
            }

            if (!Checked(() => SubjectMatches(certificate, register.BusinessId, (ulong)register.Branch, (ulong)register.Pos)))
            {
                throw Invalid("The certificate was issued for another business, branch or POS.");
            }

            using (var held = ECDsa.Create())
            {
                try
                {
                    held.ImportFromPem(keys.Unprotect(register.EncryptedPrivateKeyPem, register.Id));
                }
                catch (Exception ex) when (ex is KeyNotConfiguredException or KeyUnreadableException or CryptographicException or ArgumentException)
                {
                    throw new SefProblemException(ProblemCodes.KeyUnavailable, 503, "The register's signing key is unavailable.");
                }
                using var presented = certificate.GetECDsaPublicKey();
                if (presented is null || !held.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(presented.ExportSubjectPublicKeyInfo()))
                {
                    throw Invalid("The certificate does not carry the public key of the register's signing key.");
                }
            }

            if (options.CaRoots.Count > 0 && !Checked(() => options.ChainsToCaRoot(certificate)))
            {
                throw Invalid("The certificate is not trusted: it does not chain to ATK's CA root.");
            }

            if (ThumbprintOf(register.CertificatePem) == thumbprint) return register;
            Archive(register, now);
            register.CertificatePem = pem.Trim();
            Audit(AuditKinds.CertificateUploaded, register, now, $"Certificate {thumbprint} valid until {notAfter:O}.");
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Certificate {Thumbprint} valid until {NotAfter:O} saved for register {RegisterId}", thumbprint, notAfter, register.Id);
        }
        return register;
    }

    private async Task<SefRegister> FindAsync(Guid tenantId, Guid registerId, CancellationToken ct) =>
        await db.Registers.SingleOrDefaultAsync(r => r.TenantId == tenantId && r.Id == registerId && r.IsActive, ct)
            ?? throw new SefProblemException(ProblemCodes.NotFound, 404, "The register does not exist.");

    private static void RequireAtkIdentity(SefRegister register)
    {
        if (register.BusinessId == 0) throw Invalid("The register has no NUI.");
        if (register.Branch < 1 || register.Pos < 1) throw Invalid("The register has no valid branch or POS number.");
    }

    private async Task<T> CallAtkAsync<T>(Guid registerId, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (AtkRejectedException ex)
        {
            logger.LogWarning("ATK refused an onboarding request for register {RegisterId} with status {Status}", registerId, ex.StatusCode);
            throw new SefProblemException(ProblemCodes.AtkRejected, 400, "ATK refused the request: " + ex.Error);
        }
        catch (AtkUnavailableException)
        {
            logger.LogWarning("ATK could not be reached for an onboarding request for register {RegisterId}", registerId);
            throw new SefProblemException(ProblemCodes.AtkUnavailable, 503, "ATK cannot be reached. Try again later.");
        }
    }

    private async Task<bool> TryLockAsync(Guid tenantId, Guid registerId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        var claimed = await db.Database
            .SqlQuery<bool>($"SELECT pg_try_advisory_lock(hashtextextended({LockKey(tenantId, registerId)}, 0)) AS \"Value\"")
            .SingleAsync(CancellationToken.None);
        if (!claimed) await db.Database.CloseConnectionAsync();
        return claimed;
    }

    private async Task UnlockAsync(Guid tenantId, Guid registerId)
    {
        try
        {
            try
            {
                await db.Database
                    .SqlQuery<bool>($"SELECT pg_advisory_unlock(hashtextextended({LockKey(tenantId, registerId)}, 0)) AS \"Value\"")
                    .SingleAsync(CancellationToken.None);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not release the onboarding lock of register {RegisterId}", registerId);
        }
    }

    private static string LockKey(Guid tenantId, Guid registerId) => $"sef-onboard:{tenantId:D}:{registerId:D}";

    private static SefProblemException Busy() =>
        new(ProblemCodes.OnboardingInProgress, 409, "Another onboarding or certificate change of this register is in progress.");

    private void Audit(string kind, SefRegister register, DateTime now, string detail) =>
        db.AuditEvents.Add(new SefAuditEvent
        {
            Id = Guid.NewGuid(), TenantId = register.TenantId, CredentialId = caller.CredentialId, Kind = kind, RegisterId = register.Id,
            At = now, Detail = detail,
        });

    private bool IsOnboarded(SefRegister register, DateTime now, bool replaceUnreadableKey, out string? replacedKeyId)
    {
        replacedKeyId = null;
        if (string.IsNullOrEmpty(register.EncryptedPrivateKeyPem)) return false;
        if (!keys.HasKey)
        {
            throw new SefProblemException(ProblemCodes.KeyUnavailable, 503, "No key is configured to read the register's signing key.");
        }
        var keyId = keys.KeyIdOf(register.EncryptedPrivateKeyPem);
        if (keyId is not null && !keys.HasKeyId(keyId))
        {
            throw new SefProblemException(ProblemCodes.KeyUnavailable, 503,
                $"The key '{keyId}' that protects the register's signing key is not configured on this server.");
        }

        using var held = ECDsa.Create();
        try
        {
            held.ImportFromPem(keys.Unprotect(register.EncryptedPrivateKeyPem, register.Id));
        }
        catch (Exception ex) when (ex is KeyUnreadableException or KeyNotConfiguredException or CryptographicException or ArgumentException)
        {
            if (!replaceUnreadableKey)
            {
                throw new SefProblemException(ProblemCodes.KeyUnreadable, 409,
                    "The register's signing key cannot be decrypted. Check the server key configuration; to replace the key anyway, onboard with replaceUnreadableKey.");
            }
            logger.LogCritical("Replacing the unreadable signing key of register {RegisterId} (key id {KeyId}) at the operator's request",
                register.Id, keyId ?? "unknown");
            replacedKeyId = keyId ?? "unknown";
            return false;
        }

        if (string.IsNullOrEmpty(register.CertificatePem)) return false;
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(register.CertificatePem);
            if (certificate.NotAfter.ToUniversalTime() <= now) return false;
            using var presented = certificate.GetECDsaPublicKey();
            return presented is not null && held.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(presented.ExportSubjectPublicKeyInfo());
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    private void Archive(SefRegister register, DateTime now)
    {
        if (string.IsNullOrEmpty(register.CertificatePem)) return;
        string? thumbprint = null;
        DateTime? notBefore = null, notAfter = null;
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(register.CertificatePem);
            (thumbprint, notBefore, notAfter) = (certificate.Thumbprint, certificate.NotBefore.ToUniversalTime(), certificate.NotAfter.ToUniversalTime());
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
        }
        db.RegisterCertificates.Add(new SefRegisterCertificate
        {
            Id = Guid.NewGuid(), TenantId = register.TenantId, RegisterId = register.Id, CertificatePem = register.CertificatePem,
            Thumbprint = thumbprint, NotBefore = notBefore, NotAfter = notAfter, ReplacedAt = now,
        });
    }

    private static string? ThumbprintOf(string? pem)
    {
        if (string.IsNullOrEmpty(pem)) return null;
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(pem);
            return certificate.Thumbprint;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    private static bool Checked(Func<bool> check)
    {
        try
        {
            return check();
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or InvalidOperationException)
        {
            throw InvalidCertificate();
        }
    }

    private bool IssuedForKey(string? pem, ECDsa key, DateTime now, out string thumbprint, out DateTime notAfter)
    {
        thumbprint = string.Empty;
        notAfter = default;
        if (string.IsNullOrEmpty(pem) || pem.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(pem);
            using var presented = certificate.GetECDsaPublicKey();
            if (presented is null || !key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(presented.ExportSubjectPublicKeyInfo())) return false;
            var notBefore = certificate.NotBefore.ToUniversalTime();
            notAfter = certificate.NotAfter.ToUniversalTime();
            if (notAfter <= now || notBefore > now.AddMinutes(5)) return false;
            if (options.CaRoots.Count > 0 && !options.ChainsToCaRoot(certificate)) return false;
            thumbprint = certificate.Thumbprint;
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool SubjectMatches(X509Certificate2 certificate, ulong nui, ulong branch, ulong pos)
    {
        string? Value(string oid) => certificate.SubjectName.EnumerateRelativeDistinguishedNames()
            .Where(r => r.GetSingleElementType().Value == oid).Select(r => r.GetSingleElementValue()).FirstOrDefault();
        return ulong.TryParse(Value("2.5.4.10"), out var o) && o == nui && nui != 0
            && ulong.TryParse(Value("2.5.4.11"), out var ou) && ou == pos
            && ulong.TryParse(Value("2.5.4.7"), out var l) && l == branch;
    }

    private static SefProblemException Invalid(string message) => new(ProblemCodes.Validation, 400, message);

    private static SefProblemException InvalidCertificate() => Invalid("The certificate is not a valid, current ECDSA certificate.");
}
