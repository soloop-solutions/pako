using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Services;
using Pako.Api.Services.Fiscal;
using Pako.Domain.Pos;
using Sef.Fiscal.Xk;

namespace Pako.Tests;

public partial class PosTests
{

    private static Task<IActionResult?> Upload(Co c, Guid registerId, string pem, AtkOptions? options = null, IFiscalKeyProtector? keys = null) =>
        UploadAsync(c, registerId, pem, options ?? new AtkOptions(), keys ?? Keys);

    private static async Task<IActionResult?> UploadAsync(Co c, Guid registerId, string pem, AtkOptions options, IFiscalKeyProtector keys) =>
        (await Pos(c).SaveCertificate(c.Id, registerId, new SaveRegisterCertificateRequest(pem), options, keys)).Result;

    private static (X509Certificate2 Ca, string CaPem) NewCa(string name = "ATK Test CA")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddYears(10));
        var withKey = X509CertificateLoader.LoadPkcs12(ca.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
        return (withKey, ca.ExportCertificatePem());
    }

    private static string LeafSignedBy(X509Certificate2 ca, ECDsa leafKey, string subject)
    {
        var request = new CertificateRequest(subject, leafKey, HashAlgorithmName.SHA256);
        using var leaf = request.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2), RandomNumberGenerator.GetBytes(8));
        return leaf.ExportCertificatePem();
    }

    private static string SelfSigned(ECDsa key, string subject)
    {
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2036, 1, 1, 0, 0, 0, TimeSpan.Zero));
        return cert.ExportCertificatePem();
    }

    private static IConfiguration Cfg(params (string K, string V)[] v) =>
        new ConfigurationBuilder().AddInMemoryCollection(v.ToDictionary(x => x.K, x => (string?)x.V)).Build();

    [Fact]
    public async Task ServerSignedCoupon_UsesTheServerClock_NotTheTills_Neni26_5()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, certificate));
            var entity = await c.Db.PosRegisters.SingleAsync();
            entity.EncryptedPrivateKeyPem = Keys.Protect(key.ExportECPrivateKeyPem(), entity.Id);
            await c.Db.SaveChangesAsync();

            var online = Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) }) with { OrderedAt = TillNow.AddHours(-3) };
            var sale = (PosOrderResponse)Assert.IsAssignableFrom<ObjectResult>(await Submit(c, online)!).Value!;
            Assert.Equal(TillNow, sale.OrderedAt);
            Assert.Equal((TillNow, TillNow + PosService.OfflineDeadline), (sale.Fiscal!.IssuedAt, sale.Fiscal.SendBy));

            var offline = Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) }) with { OrderedAt = TillNow.AddHours(-3), CreatedOffline = true };
            var late = (PosOrderResponse)Assert.IsAssignableFrom<ObjectResult>(await Submit(c, offline)!).Value!;
            Assert.Equal((TillNow.AddHours(-3), TillNow), (late.OrderedAt, late.Fiscal!.IssuedAt));
        }
    }

    [Fact]
    public async Task ServerSignedCoupon_WithAnExpiredCertificate_IsRefusedBeforeSigning_Neni26_5()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        using var key = FiscalPki.GenerateKey();
        var request = new CertificateRequest("C=RKS, O=811234567, OU=1, L=1, CN=X", key, HashAlgorithmName.SHA256);
        using var expired = request.CreateSelfSigned(TillNow.AddYears(-2), TillNow.AddDays(-1));
        var entity = await c.Db.PosRegisters.SingleAsync();
        entity.CertificatePem = expired.ExportCertificatePem();
        entity.EncryptedPrivateKeyPem = Keys.Protect(key.ExportECPrivateKeyPem(), entity.Id);
        await c.Db.SaveChangesAsync();

        var refused = Assert.IsAssignableFrom<ObjectResult>(await Submit(c, Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) }))!);
        Assert.Equal(400, refused.StatusCode);
        Assert.Equal(Msg("PosCertificateExpired"), refused.Value);
        Assert.Empty(await c.Db.FiscalDocuments.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task TillCannotSelfAttestAtkAcceptance_Neni25_5()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, certificate));
            var couponId = PosService.CouponIdFor(1, 1, 1);
            var claimed = SignedCoupon(key, couponId, 1m, 236m) with { SentToAtk = true, AtkTransactionNo = 999 };
            Assert.IsAssignableFrom<ObjectResult>(await Submit(c, Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) }, fiscal: claimed)));
            var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
            Assert.Equal((AtkStatus.Pending, (ulong?)null, doc.IssuedAt + PosService.OfflineDeadline), (doc.AtkStatus, doc.AtkTransactionNo, doc.SendBy));
        }
    }

    [Fact]
    public async Task Register_CannotGoBackToTraining_OnceItIssuedFiscalCoupons_Neni26_8()
    {
        var c = await SeedAsync();
        var (store, register) = await SetupAsync(c, FiscalMode.Sef);
        SaveRegisterRequest Request(FiscalMode mode) => new(store.Id, "K1", "Arka 1", RegisterProfile.Retail, mode, 1, c.Account("100100"));

        var other = await Pos(c).UpdateRegister(c.Id, register.Id, Request(FiscalMode.Training));
        Assert.IsType<OkObjectResult>(other.Result);
        Assert.IsType<OkObjectResult>((await Pos(c).UpdateRegister(c.Id, register.Id, Request(FiscalMode.Sef))).Result);
        Assert.Equal(2, await c.Db.AuditEntries.CountAsync(a => a.EntityType == "PosRegister" && a.Action == "FiscalModeChanged"));

        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, certificate));
            Assert.IsAssignableFrom<ObjectResult>(await Submit(c, Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) },
                fiscal: SignedCoupon(key, PosService.CouponIdFor(1, 1, 1), 1m, 236m))));
        }
        var refused = Assert.IsType<BadRequestObjectResult>((await Pos(c).UpdateRegister(c.Id, register.Id, Request(FiscalMode.Training))).Result);
        Assert.Equal(Msg("PosFiscalModeLocked"), refused.Value);
        Assert.Equal(FiscalMode.Sef, (await c.Db.PosRegisters.AsNoTracking().SingleAsync()).FiscalMode);
    }

    [Fact]
    public async Task SaveCertificate_RefusesACertificateForAnotherBusinessOrPos_Neni31_5()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        foreach (var subject in new[] { "C=RKS, O=999999999, OU=1, L=1, CN=X", "C=RKS, O=811234567, OU=2, L=1, CN=X", "C=RKS, O=811234567, OU=1, L=9, CN=X", "CN=X" })
        {
            using var key = FiscalPki.GenerateKey();
            var refused = Assert.IsType<BadRequestObjectResult>(await Upload(c, register.Id, SelfSigned(key, subject)));
            Assert.Equal(Msg("PosCertificateSubjectMismatch"), refused.Value);
        }
        Assert.Null((await c.Db.PosRegisters.AsNoTracking().SingleAsync()).CertificatePem);
    }

    [Fact]
    public async Task SaveCertificate_RequiresThePublicKeyOfTheKeyTheServerHolds_Neni31_5()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        using var held = FiscalPki.GenerateKey();
        var entity = await c.Db.PosRegisters.SingleAsync();
        entity.EncryptedPrivateKeyPem = Keys.Protect(held.ExportECPrivateKeyPem(), entity.Id);
        await c.Db.SaveChangesAsync();

        using var stranger = FiscalPki.GenerateKey();
        var refused = Assert.IsType<BadRequestObjectResult>(await Upload(c, register.Id, SelfSigned(stranger, "C=RKS, O=811234567, OU=1, L=1, CN=X")));
        Assert.Equal(Msg("PosCertificateKeyMismatch"), refused.Value);
        Assert.IsType<OkObjectResult>(await Upload(c, register.Id, SelfSigned(held, "C=RKS, O=811234567, OU=1, L=1, CN=X")));
    }

    [Fact]
    public async Task SaveCertificate_WithACaRoot_AcceptsOnlyCertificatesThatChainToIt_Neni26_8()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var (ca, caPem) = NewCa();
        var (_, otherCaPem) = NewCa("Other CA");
        var options = AtkOptions.From(Cfg(("ATK_CA_ROOT_PEM", caPem)), strict: false);
        using (ca)
        {
            const string subject = "C=RKS, O=811234567, OU=1, L=1, CN=X";
            using var rogue = FiscalPki.GenerateKey();
            Assert.Equal(Msg("PosCertificateNotTrusted"), Assert.IsType<BadRequestObjectResult>(await Upload(c, register.Id, SelfSigned(rogue, subject), options)).Value);
            using var good = FiscalPki.GenerateKey();
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, LeafSignedBy(ca, good, subject), options));
            var wrongRoot = AtkOptions.From(Cfg(("ATK_CA_ROOT_PEM", otherCaPem)), strict: false);
            using var again = FiscalPki.GenerateKey();
            Assert.IsType<BadRequestObjectResult>(await Upload(c, register.Id, LeafSignedBy(ca, again, subject), wrongRoot));
        }
    }

    [Fact]
    public void AtkOptions_RejectsAMalformedCaRoot_AndAcceptsAFilePath()
    {
        Assert.Throws<InvalidOperationException>(() => AtkOptions.From(Cfg(("ATK_CA_ROOT_PEM", "/nonexistent/ca.pem")), strict: false));
        var (ca, pem) = NewCa();
        ca.Dispose();
        var path = Path.Combine(Path.GetTempPath(), $"ca-{Guid.NewGuid():N}.pem");
        File.WriteAllText(path, pem);
        try { Assert.Single(AtkOptions.From(Cfg(("ATK_CA_ROOT_PEM", path)), strict: false).CaRoots); }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SaveCertificate_InProduction_WithoutCaRootOrServerKey_IsDisabled_Neni26_8()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var strict = AtkOptions.From(Cfg(("ATK_APPLICATION_ID", "123"), ("ATK_BASE_URL", "https://fiskalizimi.atk-ks.org")), strict: true);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.Equal(Msg("PosCertificateUploadDisabled"), Assert.IsType<BadRequestObjectResult>(await Upload(c, register.Id, certificate, strict)).Value);
        }
    }

    [Fact]
    public async Task SaveCertificate_RefusesReplacingAValidCertificateByAnUnrelatedOne_Neni31_5()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var (key1, cert1) = TillCertificate(811234567);
        var (key2, cert2) = TillCertificate(811234567);
        using (key1)
        using (key2)
        {
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, cert1));
            Assert.Equal(Msg("PosCertificateReplacementRefused"), Assert.IsType<BadRequestObjectResult>(await Upload(c, register.Id, cert2)).Value);
            Assert.Empty(c.Db.PosRegisterCertificateHistory);
        }
    }

    private sealed class CountingAtk : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            throw new HttpRequestException("ATK is offline in tests");
        }
    }

    [Fact]
    public async Task AtkOnboard_WithoutAFiscalKey_IsRefusedBeforeATKIsCalled_Neni31_5()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var counting = new CountingAtk();
        var noKey = FiscalKeyProtector.From(Cfg(), allowDevFallback: false);
        var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"),
            new AtkFiscalClient(new HttpClient(counting) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) }), new AtkOptions(), noKey);
        Assert.Equal(503, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        Assert.Equal(0, counting.Calls);
    }

    [Fact]
    public async Task AtkOnboard_IsNotBlockedByRejectedCoupons_OnlyPendingOnes()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, certificate));
            Assert.IsAssignableFrom<ObjectResult>(await Submit(c, Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) },
                fiscal: SignedCoupon(key, PosService.CouponIdFor(1, 1, 1), 1m, 236m))));
            await c.Db.Database.ExecuteSqlRawAsync("UPDATE fiscal_documents SET \"AtkStatus\" = 'Rejected'");
            var counting = new CountingAtk();
            var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"),
                new AtkFiscalClient(new HttpClient(counting) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) }), new AtkOptions(), Keys);
            Assert.Equal(502, Assert.IsType<ObjectResult>(result.Result).StatusCode);
            Assert.Equal(1, counting.Calls);
        }
    }

    [Fact]
    public async Task TillSignedCoupon_OlderThanTheOfflineWindow_IsAcceptedAsLate_AndAudited_Neni26_5()
    {
        var c = await SeedAsync();
        c.Clock = new FixedClock(TillNow.AddDays(5));
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, certificate));
            var sale = (PosOrderResponse)Assert.IsAssignableFrom<ObjectResult>(await Submit(c, Sale(c, session.Id, 1m,
                new List<PosPaymentRequest> { new(c.Cash, 236m) }, fiscal: SignedCoupon(key, PosService.CouponIdFor(1, 1, 1), 1m, 236m)))!).Value!;
            Assert.Equal(AtkStatus.Pending, sale.Fiscal!.AtkStatus);
            Assert.True(sale.Fiscal.SendBy < c.Clock!.GetUtcNow().UtcDateTime);
            Assert.Equal(1, await c.Db.AuditEntries.CountAsync(a => a.EntityType == "FiscalDocument" && a.Action == "LateOfflineCoupon"));
        }
    }

    [Fact]
    public void ToUtc_ConvertsLocal_TreatsUnspecifiedAsUtc_AndKeepsUtc()
    {
        var utc = new DateTime(2026, 10, 31, 10, 0, 0, DateTimeKind.Utc);
        Assert.Equal(utc, PosService.ToUtc(utc));
        Assert.Equal(utc, PosService.ToUtc(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified)));
        var local = utc.ToLocalTime();
        Assert.Equal(utc, PosService.ToUtc(local));
        Assert.Equal(DateTimeKind.Utc, PosService.ToUtc(local).Kind);
    }

    [Fact]
    public async Task TillSignedCoupon_OutsideTheRegistersCouponIdRange_IsRefused_Neni26_8()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, certificate));
            foreach (var bad in new[] { 5L, PosService.CouponIdFor(2, 1, 1), PosService.CouponIdFor(1, 2, 1), PosService.CouponIdFor(1, 1, 1) - 1, PosService.CouponIdFor(1, 1, 9_999_999_999L) + 1 })
            {
                var refused = Assert.IsType<BadRequestObjectResult>(await Submit(c, Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) },
                    fiscal: SignedCoupon(key, bad, 1m, 236m))));
                Assert.Equal(Msg("PosFiscalCouponIdOutOfRange"), refused.Value);
            }
        }
    }

    [Fact]
    public async Task FiscalTables_RejectTruncate_Neni25_5()
    {
        var (c, _, _, _) = await TrainingSaleAsync();
        foreach (var table in new[] { "fiscal_documents", "audit_entries", "pos_register_certificate_history" })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => c.Db.Database.ExecuteSqlRawAsync($"TRUNCATE TABLE {table} CASCADE"));
            Assert.Contains("TRUNCATE is not allowed", ex.MessageText);
        }
    }

    [Fact]
    public async Task CertificateHistory_IsWriteOnce_Neni25_5()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var (key1, cert1) = TillCertificate(811234567);
        var (key2, cert2) = TillCertificate(811234567);
        using (key1)
        using (key2)
        {
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, cert1));
            var entity = await c.Db.PosRegisters.SingleAsync();
            entity.EncryptedPrivateKeyPem = Keys.Protect(key2.ExportECPrivateKeyPem(), entity.Id);
            await c.Db.SaveChangesAsync();
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, cert2));
        }
        Assert.Contains("write-once", (await Assert.ThrowsAsync<PostgresException>(() => c.Db.Database.ExecuteSqlRawAsync("UPDATE pos_register_certificate_history SET \"CertificatePem\" = 'x'"))).MessageText);
        Assert.Contains("write-once", (await Assert.ThrowsAsync<PostgresException>(() => c.Db.Database.ExecuteSqlRawAsync("DELETE FROM pos_register_certificate_history"))).MessageText);
        Assert.Contains("violates foreign key", (await Assert.ThrowsAsync<PostgresException>(() => c.Db.Database.ExecuteSqlRawAsync("DELETE FROM pos_registers"))).MessageText);
    }

    [Fact]
    public async Task FiscalResponse_PendingPastSendBy_IsOverdue_Neni44_5()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, certificate));
            Assert.IsAssignableFrom<ObjectResult>(await Submit(c, Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) },
                fiscal: SignedCoupon(key, PosService.CouponIdFor(1, 1, 1), 1m, 236m))));
            var order = await c.Db.PosOrders.AsNoTracking().Include(o => o.Lines).Include(o => o.Payments).SingleAsync();
            var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
            var pos = new PosService(c.Db, new StockService(c.Db, new NullStringLocalizer<Pako.Api.ErrorMessages>()), new NullStringLocalizer<Pako.Api.ErrorMessages>(),
                new AtkFiscalClient(new HttpClient { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) }),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PosService>.Instance, new AtkOptions { ApplicationId = 77 }, Keys,
                new Pako.Api.Services.Sef.InProcessSefGateway(new Sef.Fiscal.Xk.Issuing.CouponIssuer(new EfFiscalNumbering(c.Db), SignatureEncoding.Der)), new FixedClock(TillNow));

            doc.AtkStatus = AtkStatus.Pending;
            doc.SendBy = TillNow.AddHours(-1);
            Assert.True((await pos.ToResponseAsync(order, doc)).Fiscal!.Overdue);

            doc.SendBy = TillNow.AddHours(1);
            Assert.False((await pos.ToResponseAsync(order, doc)).Fiscal!.Overdue);

            doc.AtkStatus = AtkStatus.Accepted;
            doc.SendBy = TillNow.AddHours(-1);
            Assert.False((await pos.ToResponseAsync(order, doc)).Fiscal!.Overdue);
        }
    }

    [Fact]
    public async Task AtkError_IsTruncatedToTheColumnMax()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, certificate));
            var handler = new LongErrorAtk();
            var pos = new PosService(c.Db, new StockService(c.Db, new NullStringLocalizer<Pako.Api.ErrorMessages>()), new NullStringLocalizer<Pako.Api.ErrorMessages>(),
                new AtkFiscalClient(new HttpClient(handler) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) }),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PosService>.Instance, new AtkOptions { ApplicationId = 77 }, Keys,
                new Pako.Api.Services.Sef.InProcessSefGateway(new Sef.Fiscal.Xk.Issuing.CouponIssuer(new EfFiscalNumbering(c.Db), SignatureEncoding.Der)), new FixedClock(TillNow));
            var controller = As(new PosController(c.Db, pos, null!, new NullStringLocalizer<Pako.Api.ErrorMessages>(), Pako.Api.Authorization.CompanyAccessContext.Unrestricted(), Operators(c)), c.UserId);
            var result = await controller.SubmitOrder(c.Id, Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) },
                fiscal: SignedCoupon(key, PosService.CouponIdFor(1, 1, 1), 1m, 236m)));
            Assert.IsAssignableFrom<ObjectResult>(result.Result);
            var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
            Assert.Equal((AtkStatus.Rejected, 1000), (doc.AtkStatus, doc.AtkError!.Length));
        }
    }

    private sealed class SlowAcceptingAtk : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var n = Interlocked.Increment(ref _calls);
            await Task.Delay(300, cancellationToken);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"message\":\"ok\",\"transaction_id\":" + (1000 + n) + "}", System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }

    private IServiceProvider RetryScope(Pako.Infrastructure.PakoDbContext db, HttpMessageHandler handler)
    {
        var pos = new PosService(db, new StockService(db, new NullStringLocalizer<Pako.Api.ErrorMessages>()), new NullStringLocalizer<Pako.Api.ErrorMessages>(),
            new AtkFiscalClient(new HttpClient(handler) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PosService>.Instance, new AtkOptions { ApplicationId = 77 }, Keys,
            new Pako.Api.Services.Sef.InProcessSefGateway(new Sef.Fiscal.Xk.Issuing.CouponIssuer(new EfFiscalNumbering(db), SignatureEncoding.Der)), new FixedClock(TillNow));
        return new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton(db)
            .AddSingleton(pos)
            .AddSingleton<Microsoft.Extensions.Logging.ILogger<PosService>>(Microsoft.Extensions.Logging.Abstractions.NullLogger<PosService>.Instance)
            .BuildServiceProvider();
    }

    [Fact]
    public async Task RetryJob_TwoOverlappingRuns_SendEachPendingCouponOnce_Neni44()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, certificate));
            for (var n = 1; n <= 3; n++)
            {
                var r = Assert.IsAssignableFrom<ObjectResult>(await Submit(c, Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) },
                    fiscal: SignedCoupon(key, PosService.CouponIdFor(1, 1, n), 1m, 236m))));
                Assert.True(r.Value is PosOrderResponse, r.StatusCode + " " + r.Value);
            }
        }
        await c.Db.Database.ExecuteSqlRawAsync("UPDATE fiscal_documents SET \"NextRetryAt\" = NULL");
        Assert.Equal(3, await c.Db.FiscalDocuments.CountAsync(d => d.AtkStatus == AtkStatus.Pending));

        var handler = new SlowAcceptingAtk();
        await using var other = PostgresTestDatabase.CreateAdditionalContext(c.Db);
        await Task.WhenAll(
            AtkCouponRetryJob.RunAsync(RetryScope(c.Db, handler), CancellationToken.None),
            AtkCouponRetryJob.RunAsync(RetryScope(other, handler), CancellationToken.None));

        Assert.Equal(3, handler.Calls);
        Assert.Equal(3, await c.Db.FiscalDocuments.AsNoTracking().CountAsync(d => d.AtkStatus == AtkStatus.Accepted));
    }

    private sealed class AcceptingAtk : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var n = Interlocked.Increment(ref _calls);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"message\":\"ok\",\"transaction_id\":" + (2000 + n) + "}", System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class LeaseObservingAtk(Pako.Infrastructure.PakoDbContext observer) : HttpMessageHandler
    {
        public List<DateTime?> Leases { get; } = [];
        public Exception? LockError { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                var rows = await observer.FiscalDocuments.FromSqlRaw("SELECT * FROM fiscal_documents FOR UPDATE NOWAIT").AsNoTracking().ToListAsync(cancellationToken);
                Leases.AddRange(rows.Select(r => r.NextRetryAt));
            }
            catch (Exception ex)
            {
                LockError = ex;
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"message\":\"ok\",\"transaction_id\":3001}", System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }

    private async Task<FiscalDocument> PendingCouponAsync(Co c)
    {
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, certificate));
            var r = Assert.IsAssignableFrom<ObjectResult>(await Submit(c, Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) },
                fiscal: SignedCoupon(key, PosService.CouponIdFor(1, 1, 1), 1m, 236m))));
            Assert.True(r.Value is PosOrderResponse, r.StatusCode + " " + r.Value);
        }
        return await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
    }

    [Fact]
    public async Task RetryJob_SkipsACouponInsideTheGraceWindow_Neni44()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        await using var other = PostgresTestDatabase.CreateAdditionalContext(c.Db);
        using (key)
        {
            Assert.IsType<OkObjectResult>(await Upload(c, register.Id, certificate));
            var issuedAt = DateTime.UtcNow;
            var request = Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) }, fiscal: SignedCoupon(key, PosService.CouponIdFor(1, 1, 1), 1m, 236m));
            var company = await c.Db.Companies.FirstAsync(x => x.Id == c.Id);
            var registerRow = await c.Db.PosRegisters.AsNoTracking().FirstAsync(r => r.Id == register.Id);
            var store = await c.Db.PosStores.AsNoTracking().FirstAsync(s => s.Id == registerRow.StoreId);
            var sessionRow = await c.Db.PosSessions.FirstAsync(s => s.Id == session.Id);
            var pos = RetryScope(c.Db, new AcceptingAtk()).GetRequiredService<PosService>();
            await pos.SubmitOrderAsync(company, registerRow, store, sessionRow, request, c.UserId, "Tester", null);
            await c.Db.SaveChangesAsync();
            var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
            Assert.Equal(AtkStatus.Pending, doc.AtkStatus);
            Assert.InRange(doc.NextRetryAt!.Value, issuedAt + PosService.SendGrace - TimeSpan.FromSeconds(5), DateTime.UtcNow + PosService.SendGrace);
        }

        var handler = new AcceptingAtk();
        await AtkCouponRetryJob.RunAsync(RetryScope(other, handler), CancellationToken.None);
        Assert.Equal(0, handler.Calls);

        await c.Db.Database.ExecuteSqlRawAsync("UPDATE fiscal_documents SET \"NextRetryAt\" = now() - interval '1 second'");
        await AtkCouponRetryJob.RunAsync(RetryScope(other, handler), CancellationToken.None);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(AtkStatus.Accepted, (await c.Db.FiscalDocuments.AsNoTracking().SingleAsync()).AtkStatus);
    }

    [Fact]
    public async Task RetryJob_ClaimLeaseIsCommittedBeforeTheSend_Neni44()
    {
        var c = await SeedAsync();
        await PendingCouponAsync(c);
        await c.Db.Database.ExecuteSqlRawAsync("UPDATE fiscal_documents SET \"NextRetryAt\" = NULL");

        await using var observer = PostgresTestDatabase.CreateAdditionalContext(c.Db);
        var handler = new LeaseObservingAtk(observer);
        var start = DateTime.UtcNow;
        await AtkCouponRetryJob.RunAsync(RetryScope(c.Db, handler), CancellationToken.None);

        Assert.Null(handler.LockError);
        var lease = Assert.Single(handler.Leases);
        Assert.True(lease >= start + AtkCouponRetryJob.ClaimLease - TimeSpan.FromSeconds(5), $"lease {lease:O}, start {start:O}");
        Assert.Equal(AtkStatus.Accepted, (await c.Db.FiscalDocuments.AsNoTracking().SingleAsync()).AtkStatus);
    }

    [Fact]
    public async Task AtkRetry_ReturnsConflict_WhenTheCouponIsBeingSent()
    {
        var c = await SeedAsync();
        var doc = await PendingCouponAsync(c);
        var attempts = doc.Attempts;

        await using var other = PostgresTestDatabase.CreateAdditionalContext(c.Db);
        var sender = RetryScope(other, new AcceptingAtk()).GetRequiredService<PosService>();
        Assert.True(await sender.TryBeginSendAsync(doc.Id));
        try
        {
            var refused = await Pos(c).AtkRetry(c.Id, doc.OrderId);
            var conflict = Assert.IsType<ConflictObjectResult>(refused.Result);
            Assert.Equal(Msg("PosCouponBeingSent"), conflict.Value);
            Assert.Equal(attempts, (await c.Db.FiscalDocuments.AsNoTracking().SingleAsync()).Attempts);
        }
        finally
        {
            await sender.EndSendAsync(doc.Id);
        }

        var retried = await Pos(c).AtkRetry(c.Id, doc.OrderId);
        Assert.IsType<OkObjectResult>(retried.Result);
        Assert.Equal(attempts + 1, (await c.Db.FiscalDocuments.AsNoTracking().SingleAsync()).Attempts);
    }

    [Fact]
    public async Task ServerSignedCoupon_WithAMalformedStoredCertificate_IsRefusedNot500_Neni26_5()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        using var key = FiscalPki.GenerateKey();
        var entity = await c.Db.PosRegisters.SingleAsync();
        entity.CertificatePem = "-----BEGIN CERTIFICATE-----\nbm90IGEgY2VydGlmaWNhdGU=\n-----END CERTIFICATE-----";
        entity.EncryptedPrivateKeyPem = Keys.Protect(key.ExportECPrivateKeyPem(), entity.Id);
        await c.Db.SaveChangesAsync();

        var refused = Assert.IsAssignableFrom<ObjectResult>(await Submit(c, Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) }))!);
        Assert.Equal(400, refused.StatusCode);
        Assert.Equal(Msg("PosCertificateInvalid"), refused.Value);
        Assert.Empty(await c.Db.FiscalDocuments.AsNoTracking().ToListAsync());
    }

    private sealed class LongErrorAtk : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{\"error\":\"" + new string('e', 3000) + "\"}", System.Text.Encoding.UTF8, "application/json"),
            });
    }
}
