using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Npgsql;
using Pako.Api;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Services;
using Pako.Api.Services.Fiscal;
using Pako.Api.Services.Sef;
using Pako.Domain.Pos;
using Pako.Infrastructure;
using Sef.Contracts;
using Sef.Fiscal.Xk;
using RegisterResponse = Pako.Api.Contracts.RegisterResponse;

namespace Pako.Tests;

public partial class PosTests
{
    private static DateTime SyncNow => TillNow.AddMinutes(10);

    private sealed class SlowSef(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(50, cancellationToken);
            await _gate.WaitAsync(cancellationToken);
            try
            {
                return await base.SendAsync(request, cancellationToken);
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private static SefCouponSync Sync(PakoDbContext db, HttpMessageHandler sef, ILogger<SefCouponSync>? logger = null, DateTime? now = null) =>
        new(db, new SefClientFactory(new SefHttp(sef), new SefCredentialStore(db, Keys)), new FixedClock(now ?? SyncNow),
            logger ?? NullLogger<SefCouponSync>.Instance);

    private async Task<(RegisterResponse Register, SessionSummaryResponse Session)> LinkedRemoteRegisterAsync(Co c)
    {
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        using var key = FiscalPki.GenerateKey();
        var request = new CertificateRequest("C=RKS, O=811234567, OU=1, L=1, CN=X", key, HashAlgorithmName.SHA256);
        using var expired = request.CreateSelfSigned(TillNow.AddYears(-2), TillNow.AddDays(-1));
        var entity = await c.Db.PosRegisters.SingleAsync(r => r.Id == register.Id);
        entity.CertificatePem = expired.ExportCertificatePem();
        entity.EncryptedPrivateKeyPem = "fk1.unreadable";
        entity.SefRegisterId = await c.Db.PosRegisters.AnyAsync(r => r.SefRegisterId == LinkedSefRegister) ? Guid.NewGuid() : LinkedSefRegister;
        entity.SefCouponIdFloor = 0;
        await c.Db.SaveChangesAsync();
        return (register, session);
    }

    private static async Task<string> SefManagedSaleAsync(Co c, FakeSef fake, Guid registerId, Guid sessionId)
    {
        var uuid = Guid.NewGuid();
        var result = await SendingController(c, Remote(c, fake), new ThrowingKeys(), new SendCountingAtk()).SubmitOrder(c.Id, OneLaptop(c, sessionId, uuid));
        var created = Assert.IsAssignableFrom<ObjectResult>(result.Result);
        Assert.True(created.StatusCode == 201, $"{created.StatusCode} {created.Value}");
        c.Db.ChangeTracker.Clear();
        return PosService.SefIdempotencyKey(registerId, uuid, "Sale");
    }

    private static void SetSefState(FakeSef fake, string key, Sef.Contracts.CouponState state, ulong? transactionNo = null, string? error = null, long? couponId = null)
    {
        var (request, coupon) = fake.Stored[key];
        fake.Stored[key] = (request, coupon with { State = state, AtkTransactionNo = transactionNo, AtkError = error, CouponId = couponId ?? coupon.CouponId });
    }

    private static List<string> ByKeyLookups(FakeSef fake) =>
        fake.Paths.Where(p => p.StartsWith("GET /v1/coupons/by-key/", StringComparison.Ordinal))
            .Select(p => Uri.UnescapeDataString(p["GET /v1/coupons/by-key/".Length..])).ToList();

    [Fact]
    public async Task Sync_Accepted_SetsAcceptedAndTransactionNo()
    {
        var c = await SeedAsync();
        var (register, session) = await LinkedRemoteRegisterAsync(c);
        var fake = new FakeSef();
        var key = await SefManagedSaleAsync(c, fake, register.Id, session.Id);
        SetSefState(fake, key, Sef.Contracts.CouponState.Accepted, 9001);
        var issuedAt = (await c.Db.FiscalDocuments.AsNoTracking().SingleAsync()).IssuedAt;

        Assert.Equal((0, 0, 0), await Sync(c.Db, fake, now: issuedAt.AddSeconds(119)).RunAsync(null, SefCouponSync.BatchSize, CancellationToken.None));
        Assert.Equal(AtkStatus.SefManaged, (await c.Db.FiscalDocuments.AsNoTracking().SingleAsync()).AtkStatus);

        var result = await Sync(c.Db, fake).RunAsync(null, SefCouponSync.BatchSize, CancellationToken.None);

        Assert.Equal((1, 1, 0), result);
        Assert.Equal([key], ByKeyLookups(fake));
        var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((AtkStatus.Accepted, (ulong?)9001, (string?)null, (DateTime?)null), (doc.AtkStatus, doc.AtkTransactionNo, doc.AtkError, doc.NextRetryAt));
    }

    [Fact]
    public async Task Sync_Rejected_KeepsSefManaged_WithError()
    {
        var c = await SeedAsync();
        var (register, session) = await LinkedRemoteRegisterAsync(c);
        var fake = new FakeSef();
        var key = await SefManagedSaleAsync(c, fake, register.Id, session.Id);
        SetSefState(fake, key, Sef.Contracts.CouponState.Rejected, error: "bad tax");

        Assert.Equal((1, 0, 1), await Sync(c.Db, fake).RunAsync(null, SefCouponSync.BatchSize, CancellationToken.None));
        var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((AtkStatus.SefManaged, "SEF:Rejected:bad tax", (ulong?)null), (doc.AtkStatus, doc.AtkError, doc.AtkTransactionNo));

        SetSefState(fake, key, Sef.Contracts.CouponState.NotSent, error: new string('x', 2000));
        Assert.Equal((1, 0, 1), await Sync(c.Db, fake, now: SyncNow.AddMinutes(10)).RunAsync(null, SefCouponSync.BatchSize, CancellationToken.None));
        var again = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal(AtkStatus.SefManaged, again.AtkStatus);
        Assert.StartsWith("SEF:NotSent:xxx", again.AtkError);
        Assert.Equal(1000, again.AtkError!.Length);
    }

    [Fact]
    public async Task Sync_UsesEachCompanysCredential()
    {
        var a = await SeedAsync();
        var b = await SeedAsync(a.Db, "811234568");
        var tokenA = NewSefToken();
        var tokenB = NewSefToken();
        StoreCredential(a, a.Id, tokenA);
        StoreCredential(a, b.Id, tokenB);
        var fake = new FakeSef();
        var (registerA, sessionA) = await LinkedRemoteRegisterAsync(a);
        var (registerB, sessionB) = await LinkedRemoteRegisterAsync(b);
        var keyA1 = await SefManagedSaleAsync(a, fake, registerA.Id, sessionA.Id);
        var keyB = await SefManagedSaleAsync(b, fake, registerB.Id, sessionB.Id);
        var keyA2 = await SefManagedSaleAsync(a, fake, registerA.Id, sessionA.Id);
        foreach (var key in new[] { keyA1, keyB, keyA2 }) SetSefState(fake, key, Sef.Contracts.CouponState.Accepted, 7);
        var issued = fake.Paths.Count;

        var result = await Sync(a.Db, fake).RunAsync(null, SefCouponSync.BatchSize, CancellationToken.None);

        Assert.Equal((3, 3, 0), result);
        var lookups = fake.Paths.Skip(issued).Zip(fake.Authorizations.Skip(issued))
            .Select(x => (Key: Uri.UnescapeDataString(x.First["GET /v1/coupons/by-key/".Length..]), Authorization: x.Second))
            .OrderBy(x => x.Key).ToList();
        var expected = new[] { (keyA1, "Bearer " + tokenA), (keyB, "Bearer " + tokenB), (keyA2, "Bearer " + tokenA) }.OrderBy(x => x.Item1).ToList();
        Assert.Equal(expected, lookups.Select(x => (x.Key, x.Authorization!)).ToList());
        Assert.All(await a.Db.FiscalDocuments.AsNoTracking().ToListAsync(), d => Assert.Equal(AtkStatus.Accepted, d.AtkStatus));
    }

    [Fact]
    public async Task Sync_CompanyWithoutCredential_SkipsItsRows_WithWarning()
    {
        var a = await SeedAsync();
        var b = await SeedAsync(a.Db, "811234568");
        var fake = new FakeSef();
        var (registerA, sessionA) = await LinkedRemoteRegisterAsync(a);
        var (registerB, sessionB) = await LinkedRemoteRegisterAsync(b);
        var keyA = await SefManagedSaleAsync(a, fake, registerA.Id, sessionA.Id);
        var keyB = await SefManagedSaleAsync(b, fake, registerB.Id, sessionB.Id);
        SetSefState(fake, keyA, Sef.Contracts.CouponState.Accepted, 7);
        SetSefState(fake, keyB, Sef.Contracts.CouponState.Accepted, 8);
        await a.Db.SefCredentials.Where(x => x.CompanyId == b.Id).ExecuteDeleteAsync();
        var logger = new ListLogger<SefCouponSync>();

        var result = await Sync(a.Db, fake, logger).RunAsync(null, SefCouponSync.BatchSize, CancellationToken.None);

        Assert.Equal((1, 1, 0), result);
        Assert.Equal([keyA], ByKeyLookups(fake));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(b.Id.ToString()));
        var docB = await a.Db.FiscalDocuments.AsNoTracking().SingleAsync(d => d.CompanyId == b.Id);
        Assert.Equal((AtkStatus.SefManaged, (ulong?)null), (docB.AtkStatus, docB.AtkTransactionNo));
    }

    [Fact]
    public async Task Sync_Missing_LogsAndLeavesRow()
    {
        var c = await SeedAsync();
        var (register, session) = await LinkedRemoteRegisterAsync(c);
        var fake = new FakeSef();
        var key = await SefManagedSaleAsync(c, fake, register.Id, session.Id);
        fake.Stored.Remove(key);
        var before = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        var logger = new ListLogger<SefCouponSync>();

        var result = await Sync(c.Db, fake, logger).RunAsync(null, SefCouponSync.BatchSize, CancellationToken.None);

        Assert.Equal((1, 0, 1), result);
        var error = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("SefCouponMissing", error.Message);
        Assert.Contains(before.Id.ToString(), error.Message);
        var after = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((before.AtkStatus, before.AtkError, before.AtkTransactionNo, before.Attempts), (after.AtkStatus, after.AtkError, after.AtkTransactionNo, after.Attempts));
    }

    [Fact]
    public async Task Sync_CouponIdMismatch_LogsAndLeavesRow()
    {
        var c = await SeedAsync();
        var (register, session) = await LinkedRemoteRegisterAsync(c);
        var fake = new FakeSef();
        var key = await SefManagedSaleAsync(c, fake, register.Id, session.Id);
        var before = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        SetSefState(fake, key, Sef.Contracts.CouponState.Accepted, 9001, couponId: before.CouponId + 1);
        var logger = new ListLogger<SefCouponSync>();

        var result = await Sync(c.Db, fake, logger).RunAsync(null, SefCouponSync.BatchSize, CancellationToken.None);

        Assert.Equal((1, 0, 1), result);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("SefCouponIdMismatch") && e.Message.Contains(before.Id.ToString()));
        var after = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((AtkStatus.SefManaged, (ulong?)null, (string?)null), (after.AtkStatus, after.AtkTransactionNo, after.AtkError));
    }

    [Fact]
    public async Task Sync_TwoRunnersConcurrently_EachRowOnce()
    {
        var c = await SeedAsync();
        var (register, session) = await LinkedRemoteRegisterAsync(c);
        var fake = new FakeSef();
        var keys = new List<string>();
        for (var i = 0; i < 3; i++) keys.Add(await SefManagedSaleAsync(c, fake, register.Id, session.Id));
        foreach (var key in keys) SetSefState(fake, key, Sef.Contracts.CouponState.Accepted, 5);
        var slow = new SlowSef(fake);
        await using var first = PostgresTestDatabase.CreateAdditionalContext(c.Db);
        await using var second = PostgresTestDatabase.CreateAdditionalContext(c.Db);

        var results = await Task.WhenAll(
            Sync(first, slow).RunAsync(null, 2, CancellationToken.None),
            Sync(second, slow).RunAsync(null, 2, CancellationToken.None));

        Assert.Equal(3, results.Sum(r => r.Checked));
        Assert.Equal(3, results.Sum(r => r.Accepted));
        Assert.Equal(keys.Order().ToList(), ByKeyLookups(fake).Order().ToList());
        Assert.All(await c.Db.FiscalDocuments.AsNoTracking().ToListAsync(), d => Assert.Equal(AtkStatus.Accepted, d.AtkStatus));
    }

    [Fact]
    public async Task Sync_AfterAccepted_RetryJobStillIgnores()
    {
        var c = await SeedAsync();
        var (register, session) = await LinkedRemoteRegisterAsync(c);
        var fake = new FakeSef();
        var key = await SefManagedSaleAsync(c, fake, register.Id, session.Id);
        SetSefState(fake, key, Sef.Contracts.CouponState.Accepted, 9001);
        Assert.Equal((1, 1, 0), await Sync(c.Db, fake).RunAsync(null, SefCouponSync.BatchSize, CancellationToken.None));
        await c.Db.Database.ExecuteSqlRawAsync("UPDATE fiscal_documents SET \"NextRetryAt\" = now() - interval '1 hour'");

        var atk = new SendCountingAtk();
        await using var other = PostgresTestDatabase.CreateAdditionalContext(c.Db);
        await AtkCouponRetryJob.RunAsync(SendingScope(other, InProcess(c), atk), CancellationToken.None);

        Assert.Equal(0, atk.Calls);
        var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((AtkStatus.Accepted, (ulong?)9001, 0), (doc.AtkStatus, doc.AtkTransactionNo, doc.Attempts));
        Assert.Equal((0, 0, 0), await Sync(c.Db, fake, now: SyncNow.AddHours(1)).RunAsync(null, SefCouponSync.BatchSize, CancellationToken.None));
    }

    [Fact]
    public async Task Sync_WriteOnceTriggerAllowsTheUpdate()
    {
        var c = await SeedAsync();
        var (register, session) = await LinkedRemoteRegisterAsync(c);
        var fake = new FakeSef();
        var key = await SefManagedSaleAsync(c, fake, register.Id, session.Id);
        SetSefState(fake, key, Sef.Contracts.CouponState.Accepted, 9001);
        var before = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();

        Assert.Equal((1, 1, 0), await Sync(c.Db, fake).RunAsync(null, SefCouponSync.BatchSize, CancellationToken.None));

        var after = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal(AtkStatus.Accepted, after.AtkStatus);
        Assert.Equal((before.CouponId, before.DailyNumber, before.VerificationNo, before.IssuedAt, before.PosCouponDetails, before.Signature, before.QrCode, before.CreatedAt),
            (after.CouponId, after.DailyNumber, after.VerificationNo, after.IssuedAt, after.PosCouponDetails, after.Signature, after.QrCode, after.CreatedAt));
        await Assert.ThrowsAsync<PostgresException>(() => c.Db.Database.ExecuteSqlRawAsync("UPDATE fiscal_documents SET \"CouponId\" = \"CouponId\" + 1"));
    }

    [Fact]
    public async Task SyncAction_RunsForTheCompany_AndMapsMissingCredentialAndOutage()
    {
        var c = await SeedAsync();
        var (register, session) = await LinkedRemoteRegisterAsync(c);
        var fake = new FakeSef();
        var key = await SefManagedSaleAsync(c, fake, register.Id, session.Id);
        SetSefState(fake, key, Sef.Contracts.CouponState.Accepted, 9001);
        var credentials = new SefCredentialStore(c.Db, Keys);

        var attribute = typeof(PosController).GetMethod(nameof(PosController.SyncSefCoupons))!
            .GetCustomAttributes(typeof(RequireCompanyAccessAttribute), false).Cast<RequireCompanyAccessAttribute>().Single();
        Assert.Equal(new object[] { false, true, Pako.Domain.Hr.AccessModule.Pos, false }, attribute.Arguments);
        Assert.Equal("sef/sync", typeof(PosController).GetMethod(nameof(PosController.SyncSefCoupons))!
            .GetCustomAttributes(typeof(HttpPostAttribute), false).Cast<HttpPostAttribute>().Single().Template);

        var noSef = Assert.IsAssignableFrom<ObjectResult>((await Pos(c).SyncSefCoupons(c.Id, credentials)).Result);
        Assert.Equal((503, (object?)Text("PosSefOnboardingUnavailable")), (noSef.StatusCode, noSef.Value));

        fake.Down = true;
        var down = Assert.IsAssignableFrom<ObjectResult>((await Pos(c).SyncSefCoupons(c.Id, credentials, Sync(c.Db, fake))).Result);
        Assert.Equal((503, (object?)Text("PosSefOnboardingUnavailable")), (down.StatusCode, down.Value));

        fake.Down = false;
        var ok = Assert.IsType<OkObjectResult>((await Pos(c).SyncSefCoupons(c.Id, credentials, Sync(c.Db, fake, now: SyncNow.AddMinutes(10)))).Result);
        Assert.Equal(new SefCouponSyncResponse(1, 1, 0), ok.Value);

        await c.Db.SefCredentials.ExecuteDeleteAsync();
        var missing = Assert.IsAssignableFrom<ObjectResult>((await Pos(c).SyncSefCoupons(c.Id, credentials, Sync(c.Db, fake))).Result);
        Assert.Equal((502, (object?)Text("PosSefCredentialMissing")), (missing.StatusCode, missing.Value));
    }
}
