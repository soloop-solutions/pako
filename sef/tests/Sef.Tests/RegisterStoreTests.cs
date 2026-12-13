using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Sef.Cloud.Data;
using Sef.Core;
using Sef.Core.Issuing;
using Sef.Contracts;
using Sef.Core.Keys;
using Sef.Core.Store;
using Sef.Fiscal.Xk;

namespace Sef.Tests;

public class RegisterStoreTests
{
    private static readonly AesGcmKeyStore Keys = new(new Dictionary<string, byte[]> { ["v1"] = RandomNumberGenerator.GetBytes(32) }, "v1", "SEF_KEY");
    private static readonly AesGcmKeyStore OtherKeys = new(new Dictionary<string, byte[]> { ["v1"] = RandomNumberGenerator.GetBytes(32) }, "v1", "SEF_KEY");

    private static string Certificate(ECDsa key, DateTimeOffset from, DateTimeOffset until)
    {
        var request = new CertificateRequest("C=RKS, O=810000001, OU=2, L=1, CN=Test", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(from, until);
        return certificate.ExportCertificatePem();
    }

    private static readonly DateTimeOffset NotBefore = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset NotAfter = new(2028, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static async Task<(SefRegister Register, string Pem)> AddRegister(SefDbContext db, Guid tenantId, string? certificatePem = null, bool valid = true, bool fixedValidity = false)
    {
        using var key = FiscalPki.GenerateKey();
        var pem = key.ExportECPrivateKeyPem();
        var register = new SefRegister
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Branch = 1, Pos = 2, BusinessId = 810000001,
            NuiOrFiscalNo = "810000001", StoreLocation = "Prishtine", ApplicationId = 1,
            CertificatePem = certificatePem ?? (fixedValidity ? Certificate(key, NotBefore, NotAfter) : valid
                ? Certificate(key, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2))
                : Certificate(key, DateTimeOffset.UtcNow.AddYears(-3), DateTimeOffset.UtcNow.AddDays(-1))),
        };
        register.EncryptedPrivateKeyPem = Keys.Protect(pem, register.Id);
        db.Registers.Add(register);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (register, pem);
    }

    [Fact]
    public async Task RegisterStore_HealthyRegister_ReturnsDecryptedKey()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (register, pem) = await AddRegister(db, Guid.NewGuid());

        var usable = await new RegisterStore(db, Keys).GetUsableAsync(register.TenantId, register.Id, DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(register.Id, usable.Register.Id);
        Assert.Equal(pem, usable.PrivateKeyPem);
    }

    [Fact]
    public async Task RegisterStore_ForeignTenantRegister_IsNotFound()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (register, _) = await AddRegister(db, Guid.NewGuid());

        var ex = await Assert.ThrowsAsync<SefProblemException>(() =>
            new RegisterStore(db, Keys).GetUsableAsync(Guid.NewGuid(), register.Id, DateTimeOffset.UtcNow, CancellationToken.None));

        Assert.Equal(ProblemCodes.NotFound, ex.Code);
        Assert.Equal(404, ex.Status);
    }

    [Fact]
    public async Task RegisterStore_InactiveRegister_IsNotFound()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (register, _) = await AddRegister(db, Guid.NewGuid());
        register.IsActive = false;
        db.Registers.Update(register);
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<SefProblemException>(() =>
            new RegisterStore(db, Keys).GetUsableAsync(register.TenantId, register.Id, DateTimeOffset.UtcNow, CancellationToken.None));

        Assert.Equal(ProblemCodes.NotFound, ex.Code);
    }

    [Fact]
    public async Task RegisterStore_UnreadableKey_Is503KeyUnavailable_AndMessageHasNoKeyMaterial()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (register, pem) = await AddRegister(db, Guid.NewGuid());

        var ex = await Assert.ThrowsAsync<SefProblemException>(() =>
            new RegisterStore(db, OtherKeys).GetUsableAsync(register.TenantId, register.Id, DateTimeOffset.UtcNow, CancellationToken.None));

        Assert.Equal(ProblemCodes.KeyUnavailable, ex.Code);
        Assert.Equal(503, ex.Status);
        Assert.Null(ex.InnerException);
        Assert.DoesNotContain("PRIVATE KEY", ex.ToString());
        Assert.DoesNotContain(register.EncryptedPrivateKeyPem!, ex.ToString());
        Assert.DoesNotContain(pem, ex.ToString());
    }

    [Fact]
    public async Task RegisterStore_KeyNotConfigured_Is503KeyUnavailable()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (register, _) = await AddRegister(db, Guid.NewGuid());
        var none = new AesGcmKeyStore(new Dictionary<string, byte[]>(), null, "SEF_KEY");

        var ex = await Assert.ThrowsAsync<SefProblemException>(() =>
            new RegisterStore(db, none).GetUsableAsync(register.TenantId, register.Id, DateTimeOffset.UtcNow, CancellationToken.None));

        Assert.Equal(ProblemCodes.KeyUnavailable, ex.Code);
        Assert.Equal(503, ex.Status);
    }

    [Fact]
    public async Task RegisterStore_ExpiredCertificate_Refused_Neni26_5()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (register, _) = await AddRegister(db, Guid.NewGuid(), valid: false);

        var ex = await Assert.ThrowsAsync<SefProblemException>(() =>
            new RegisterStore(db, Keys).GetUsableAsync(register.TenantId, register.Id, DateTimeOffset.UtcNow, CancellationToken.None));

        Assert.Equal(ProblemCodes.CertificateExpired, ex.Code);
        Assert.Equal(409, ex.Status);
    }

    [Fact]
    public async Task RegisterStore_MalformedCertificate_IsRefused()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (register, _) = await AddRegister(db, Guid.NewGuid(), "-----BEGIN CERTIFICATE-----\nnot a certificate\n-----END CERTIFICATE-----");

        var ex = await Assert.ThrowsAsync<SefProblemException>(() =>
            new RegisterStore(db, Keys).GetUsableAsync(register.TenantId, register.Id, DateTimeOffset.UtcNow, CancellationToken.None));

        Assert.Equal(ProblemCodes.CertificateExpired, ex.Code);
        Assert.Equal(409, ex.Status);
    }

    [Fact]
    public async Task UsableRegister_ToString_NeverContainsThePrivateKey()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (register, pem) = await AddRegister(db, Guid.NewGuid());

        var usable = await new RegisterStore(db, Keys).GetUsableAsync(register.TenantId, register.Id, DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal($"UsableRegister {{ Register = {register.Id} }}", usable.ToString());
        Assert.DoesNotContain("PRIVATE KEY", $"{usable}");
        Assert.DoesNotContain(pem, $"{usable}");
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task RegisterStore_CertificateValidUntilExactlyNotAfter_ExpiredJustAfter_Neni26_5(int secondsAfter, bool usable)
    {
        await AssertUsableAt(NotAfter.AddSeconds(secondsAfter), usable);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, false)]
    public async Task RegisterStore_CertificateValidFromExactlyNotBefore_NotYetValidJustBefore_Neni26_5(int secondsAfter, bool usable)
    {
        await AssertUsableAt(NotBefore.AddSeconds(secondsAfter), usable);
    }

    private static async Task AssertUsableAt(DateTimeOffset at, bool usable)
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (register, _) = await AddRegister(db, Guid.NewGuid(), fixedValidity: true);
        var store = new RegisterStore(db, Keys);

        if (usable)
        {
            Assert.Equal(register.Id, (await store.GetUsableAsync(register.TenantId, register.Id, at, CancellationToken.None)).Register.Id);
            return;
        }
        var ex = await Assert.ThrowsAsync<SefProblemException>(() => store.GetUsableAsync(register.TenantId, register.Id, at, CancellationToken.None));
        Assert.Equal(ProblemCodes.CertificateExpired, ex.Code);
        Assert.Equal(409, ex.Status);
    }
}
