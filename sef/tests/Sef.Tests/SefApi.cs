using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Sef.Cloud;
using Sef.Cloud.Data;
using Sef.Core.Keys;
using Sef.Fiscal.Xk;

namespace Sef.Tests;

internal sealed class FixedTenantAccessor(Guid tenantId) : ITenantAccessor
{
    public Guid TenantId { get; } = tenantId;
}

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

internal sealed class SefApi : IAsyncDisposable
{
    private readonly WebApplicationFactory<Program> _root;

    private SefApi(SefDatabase database, WebApplicationFactory<Program> root)
    {
        Database = database;
        _root = root;
    }

    public SefDatabase Database { get; }

    public IKeyStore Keys => _root.Services.GetRequiredService<IKeyStore>();

    public static async Task<SefApi> CreateAsync(TimeProvider? clock = null)
    {
        var database = await SefDatabase.CreateAsync();
        var root = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("ConnectionStrings:Sef", database.ConnectionString);
            if (clock is not null) b.ConfigureTestServices(s => s.AddSingleton(clock));
        });
        return new SefApi(database, root);
    }

    public HttpClient ClientFor(Guid tenantId) =>
        _root.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ITenantAccessor>(new FixedTenantAccessor(tenantId)))).CreateClient();

    public HttpClient AnonymousClient() => _root.CreateClient();

    public static string Certificate(ECDsa key, DateTimeOffset from, DateTimeOffset until)
    {
        var request = new CertificateRequest("C=RKS, O=811234567, OU=1, L=1, CN=Test", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(from, until);
        return certificate.ExportCertificatePem();
    }

    public async Task<SefRegister> AddRegisterAsync(Guid tenantId, bool expired = false, IKeyStore? protectWith = null, int branch = 1, int pos = 1)
    {
        using var key = FiscalPki.GenerateKey();
        var register = new SefRegister
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Branch = branch, Pos = pos, BusinessId = 811234567,
            NuiOrFiscalNo = "811234567", StoreLocation = "Prishtinë", ApplicationId = 77,
            CertificatePem = expired
                ? Certificate(key, DateTimeOffset.UtcNow.AddYears(-3), DateTimeOffset.UtcNow.AddDays(-1))
                : Certificate(key, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), DateTimeOffset.UtcNow.AddYears(2)),
        };
        register.EncryptedPrivateKeyPem = (protectWith ?? Keys).Protect(key.ExportECPrivateKeyPem(), register.Id);
        await using var db = Database.CreateContext();
        db.Registers.Add(register);
        await db.SaveChangesAsync();
        return register;
    }

    public async ValueTask DisposeAsync()
    {
        await _root.DisposeAsync();
        await Database.DisposeAsync();
    }
}
