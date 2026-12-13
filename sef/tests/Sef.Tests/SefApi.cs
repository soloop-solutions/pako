using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sef.Cloud.Auth;
using Sef.Core.Sending;
using Sef.Core.Keys;
using Sef.Core.Store;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Atk;

namespace Sef.Tests;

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

    public IServiceProvider Services => _root.Services;

    public CouponSendJob NewJob() => ActivatorUtilities.CreateInstance<CouponSendJob>(_root.Services);

    public static async Task<SefApi> CreateAsync(TimeProvider? clock = null, HttpMessageHandler? atk = null, Action<IServiceCollection>? services = null)
    {
        var database = await SefDatabase.CreateAsync();
        var root = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("ConnectionStrings:Sef", database.ConnectionString);
            b.UseSetting("Sef:Jobs:Send:Enabled", "false");
            b.UseSetting("Sef:Jobs:Deadline:Enabled", "false");
            b.UseSetting("Sef:AllowDevKey", "true");
            if (clock is not null) b.ConfigureTestServices(s => s.AddSingleton(clock));
            if (atk is not null) b.ConfigureTestServices(s => s.AddHttpClient<AtkFiscalClient>().ConfigurePrimaryHttpMessageHandler(() => atk));
            if (services is not null) b.ConfigureTestServices(services);
        });
        return new SefApi(database, root);
    }

    public HttpClient ClientFor(Guid tenantId, Guid? registerId = null) => ClientWithToken(Mint(tenantId, registerId).Token);

    public HttpClient ClientWithToken(string token)
    {
        var client = _root.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public (SefApiCredential Credential, string Token) Mint(Guid tenantId, Guid? registerId = null)
    {
        var minted = CredentialTokens.Create(tenantId, registerId, DateTime.UtcNow);
        using var db = Database.CreateContext();
        db.ApiCredentials.Add(minted.Credential);
        db.SaveChanges();
        return minted;
    }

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

    public async Task<SefCoupon> AddCouponAsync(SefRegister register, DateTime issuedAt, DateTime? nextRetryAt,
        CouponState state = CouponState.Pending, int attempts = 0, long? couponId = null, string kind = "Sale", int? dailyNumber = null)
    {
        var id = couponId ?? Interlocked.Increment(ref _nextCouponId);
        var coupon = new SefCoupon
        {
            Id = Guid.NewGuid(), TenantId = register.TenantId, RegisterId = register.Id, IdempotencyKey = $"seed-{id}", RequestHash = "seed",
            Kind = kind, CouponId = id, DailyNumber = dailyNumber ?? (int)(id % 100000), VerificationNo = $"V{id}", IssuedAt = issuedAt,
            PosCouponDetails = Convert.ToBase64String(new PosCoupon { CouponId = (ulong)id, Total = 300 }.ToByteArray()),
            Signature = $"sig-{id}", QrCode = $"qr-{id}", State = state, Attempts = attempts,
            SendBy = state == CouponState.NotSent ? null : issuedAt + TimeSpan.FromHours(48), NextRetryAt = nextRetryAt, CreatedAt = issuedAt,
        };
        await using var db = Database.CreateContext();
        db.Coupons.Add(coupon);
        await db.SaveChangesAsync();
        return coupon;
    }

    public async Task<SefCoupon> CouponAsync(Guid id)
    {
        await using var db = Database.CreateContext();
        return await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == id);
    }

    public async Task<List<SefTransmissionLog>> LogAsync()
    {
        await using var db = Database.CreateContext();
        return await db.TransmissionLog.AsNoTracking().OrderBy(l => l.AttemptNumber).ThenBy(l => l.Timestamp).ToListAsync();
    }

    private static long _nextCouponId = 1_000_000;

    public async ValueTask DisposeAsync()
    {
        await _root.DisposeAsync();
        await Database.DisposeAsync();
    }
}
