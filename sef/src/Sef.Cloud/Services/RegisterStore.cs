using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Sef.Cloud.Data;
using Sef.Contracts;
using Sef.Core.Keys;
using Sef.Core.Store;
using Sef.Fiscal.Xk;

namespace Sef.Cloud.Services;

public sealed class UsableRegister(SefRegister register, string privateKeyPem, string certificateThumbprint)
{
    public SefRegister Register { get; } = register;
    public string PrivateKeyPem { get; } = privateKeyPem;
    public string CertificateThumbprint { get; } = certificateThumbprint;

    public override string ToString() => $"UsableRegister {{ Register = {Register.Id} }}";
}

public sealed class RegisterStore(SefDbContext db, IKeyStore keys)
{
    public async Task<SefRegister> GetActiveAsync(Guid tenantId, Guid registerId, CancellationToken ct) =>
        await db.Registers.AsNoTracking().SingleOrDefaultAsync(r => r.TenantId == tenantId && r.Id == registerId && r.IsActive, ct)
            ?? throw new SefProblemException(ProblemCodes.NotFound, 404, "The register does not exist.");

    public Task<List<SefRegister>> ListAsync(Guid tenantId, Guid? registerId, CancellationToken ct) =>
        db.Registers.AsNoTracking().Where(r => r.TenantId == tenantId && (registerId == null || r.Id == registerId)).OrderBy(r => r.Branch).ThenBy(r => r.Pos).ThenBy(r => r.Id).ToListAsync(ct);

    public bool KeyAvailable(SefRegister register)
    {
        if (string.IsNullOrEmpty(register.EncryptedPrivateKeyPem)) return false;
        try
        {
            _ = keys.Unprotect(register.EncryptedPrivateKeyPem, register.Id);
            return true;
        }
        catch (Exception ex) when (ex is KeyNotConfiguredException or KeyUnreadableException)
        {
            return false;
        }
    }

    public async Task<UsableRegister> GetUsableAsync(Guid tenantId, Guid registerId, DateTimeOffset at, CancellationToken ct)
    {
        var register = await GetActiveAsync(tenantId, registerId, ct);

        if (string.IsNullOrEmpty(register.EncryptedPrivateKeyPem))
        {
            throw new SefProblemException(ProblemCodes.KeyUnavailable, 503, "The register has no signing key.");
        }

        string pem;
        try
        {
            pem = keys.Unprotect(register.EncryptedPrivateKeyPem, register.Id);
        }
        catch (Exception ex) when (ex is KeyNotConfiguredException or KeyUnreadableException)
        {
            throw new SefProblemException(ProblemCodes.KeyUnavailable, 503, "The register's signing key is unavailable.");
        }

        if (string.IsNullOrEmpty(register.CertificatePem))
        {
            throw new SefProblemException(ProblemCodes.CertificateExpired, 409, "The register has no certificate.");
        }

        DateTime notBefore, notAfter;
        string thumbprint;
        try
        {
            var (publicKey, from, until, print) = FiscalPki.ReadCertificate(register.CertificatePem);
            publicKey.Dispose();
            (notBefore, notAfter, thumbprint) = (from, until, print);
        }
        catch (Exception ex) when (ex is CryptographicException or FiscalCouponException)
        {
            throw new SefProblemException(ProblemCodes.CertificateExpired, 409, "The register's certificate cannot be read.");
        }

        var now = at.UtcDateTime;
        if (now < notBefore || now > notAfter)
        {
            throw new SefProblemException(ProblemCodes.CertificateExpired, 409, "The register's certificate is not valid now.");
        }

        return new UsableRegister(register, pem, thumbprint);
    }
}
