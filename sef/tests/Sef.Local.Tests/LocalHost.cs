using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sef.Core.Keys;
using Sef.Core.Sending;
using Sef.Core.Signing;
using Sef.Core.Store;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Atk;
using Sef.Local.Data;

namespace Sef.Local.Tests;

internal sealed class LocalHost : ISefHost
{
    private readonly WebApplicationFactory<LocalProgram> _factory;
    private readonly MutableClock _clock;
    private readonly bool _ownsDirectory;

    private LocalHost(WebApplicationFactory<LocalProgram> factory, MutableClock clock, LinkedMonotonicClock mono, FakeAtk atk, string directory,
        bool ownsDirectory, string token, Guid tenantId)
    {
        _factory = factory;
        _clock = clock;
        _ownsDirectory = ownsDirectory;
        Mono = mono;
        Atk = atk;
        Directory = directory;
        Token = token;
        TenantId = tenantId;
        Client = ClientWithToken(token);
    }

    public string Directory { get; }

    public string Token { get; }

    public Guid TenantId { get; }

    public HttpClient Client { get; }

    public FakeAtk Atk { get; }

    public LinkedMonotonicClock Mono { get; }

    public DateTimeOffset Now => _clock.Now;

    public string CouponsTable => "coupons";

    public string AuditEventsTable => "audit_events";

    public IServiceProvider Services => _factory.Services;

    public static string NewToken() =>
        $"sef_{Guid.NewGuid():N}_{Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";

    public static string NewDirectory() => Path.Combine(Path.GetTempPath(), "sef-local-host-tests", Guid.NewGuid().ToString("N"));

    public static async Task<LocalHost> StartAsync(bool bind = true, Action<ILoggingBuilder>? logging = null, string? directory = null, Guid? tenantId = null)
    {
        var ownsDirectory = directory is null;
        directory ??= NewDirectory();
        var token = NewToken();
        var clock = MutableClock.StartingNow();
        var mono = new LinkedMonotonicClock(clock);
        var atk = new FakeAtk();
        var factory = new WebApplicationFactory<LocalProgram>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("SEF_LOCAL_DATA", directory);
            b.UseSetting("SEF_LOCAL_TOKEN", token);
            b.UseSetting("urls", "http://127.0.0.1:0");
            b.UseSetting("Sef:Jobs:Send:Enabled", "false");
            b.UseSetting("Sef:Jobs:Deadline:Enabled", "false");
            b.UseSetting("Sef:AllowDevKey", "true");
            if (logging is not null) b.ConfigureLogging(logging);
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<TimeProvider>(clock);
                s.AddSingleton<IMonotonicClock>(mono);
                s.AddHttpClient<AtkFiscalClient>().ConfigurePrimaryHttpMessageHandler(() => atk);
            });
        });
        var host = new LocalHost(factory, clock, mono, atk, directory, ownsDirectory, token, tenantId ?? Guid.NewGuid());
        if (bind) await host.BindDirectlyAsync();
        return host;
    }

    public HttpClient ClientWithToken(string? token)
    {
        var client = _factory.CreateClient();
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public void SetNow(DateTimeOffset now) => _clock.Now = now;

    public void JumpWall(TimeSpan by)
    {
        _clock.Now += by;
        Mono.Skew -= by;
    }

    public async Task<Guid> OnboardedRegisterAsync(int branch, int pos)
    {
        using var key = FiscalPki.GenerateKey();
        var request = new CertificateRequest("C=RKS, O=811234567, OU=1, L=1, CN=Test", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), DateTimeOffset.UtcNow.AddYears(2));
        var register = new SefRegister
        {
            Id = Guid.NewGuid(), TenantId = TenantId, Branch = branch, Pos = pos, BusinessId = 811234567,
            NuiOrFiscalNo = "811234567", StoreLocation = "Prishtine", ApplicationId = 77,
            CertificatePem = certificate.ExportCertificatePem(),
        };
        register.EncryptedPrivateKeyPem = _factory.Services.GetRequiredService<IKeyStore>().Protect(key.ExportECPrivateKeyPem(), register.Id);
        await WithStoreAsync(async db =>
        {
            db.Registers.Add(register);
            await db.SaveChangesAsync();
            return 0;
        });
        return register.Id;
    }

    public Task RunSendOnceAsync() => ActivatorUtilities.CreateInstance<CouponSendJob>(_factory.Services).RunOnceAsync(CancellationToken.None);

    public async Task<T> WithStoreAsync<T>(Func<SefStoreContext, Task<T>> work)
    {
        using var scope = _factory.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<SefStoreContext>());
    }

    private async Task BindDirectlyAsync() =>
        await WithStoreAsync(async db =>
        {
            var settings = await ((LocalDbContext)db).Settings.SingleAsync();
            settings.TenantId = TenantId;
            settings.BoundAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            return 0;
        });

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _factory.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (!_ownsDirectory) return;
        try
        {
            System.IO.Directory.Delete(Directory, true);
        }
        catch (IOException)
        {
        }
    }
}

internal sealed class LinkedMonotonicClock(MutableClock wall) : IMonotonicClock
{
    private readonly DateTimeOffset _origin = wall.Now;

    public TimeSpan Skew { get; set; }

    public bool Fail { get; set; }

    public long ElapsedMilliseconds => Fail ? throw new InvalidOperationException("Monotonic clock unavailable.") : (long)(wall.Now - _origin + Skew).TotalMilliseconds;
}
