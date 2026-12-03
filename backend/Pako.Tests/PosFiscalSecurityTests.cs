using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pako.Api.Contracts;
using Pako.Api.Services;
using Pako.Api.Services.Fiscal;
using Pako.Domain.Pos;
using Pako.Fiscal.Xk;

namespace Pako.Tests;

public partial class PosTests
{
    private static string Msg(string key) => new NullStringLocalizer<Pako.Api.ErrorMessages>()[key].Value;

    private async Task<(Co C, RegisterResponse Register, SessionSummaryResponse Session, PosOrderResponse Sale)> TrainingSaleAsync()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c);
        var session = await OpenAsync(c, register.Id);
        var sale = (PosOrderResponse)Assert.IsAssignableFrom<ObjectResult>(await Submit(c, Sale(c, session.Id, 1m,
            new List<PosPaymentRequest> { new(c.Cash, 236m) }))!).Value!;
        return (c, register, session, sale);
    }

    [Fact]
    public async Task FiscalDocument_Delete_IsRejectedByTheDatabase_Neni25_5()
    {
        var (c, _, _, _) = await TrainingSaleAsync();
        var docId = (await c.Db.FiscalDocuments.AsNoTracking().SingleAsync()).Id;
        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            c.Db.Database.ExecuteSqlRawAsync("DELETE FROM fiscal_documents WHERE \"Id\" = {0}", docId));
        Assert.Contains("write-once", ex.MessageText);
        Assert.Equal(1, await c.Db.FiscalDocuments.CountAsync());
    }

    [Theory]
    [InlineData("\"Signature\" = 'tampered'")]
    [InlineData("\"IssuedAt\" = \"IssuedAt\" + interval '1 hour'")]
    [InlineData("\"PosCouponDetails\" = 'tampered'")]
    [InlineData("\"QrCode\" = 'tampered'")]
    [InlineData("\"CouponId\" = \"CouponId\" + 1")]
    [InlineData("\"DailyNumber\" = \"DailyNumber\" + 1")]
    [InlineData("\"VerificationNo\" = 'TAMPERED'")]
    [InlineData("\"Type\" = 'Sale'")]
    [InlineData("\"CreatedAt\" = \"CreatedAt\" + interval '1 day'")]
    public async Task FiscalDocument_UpdateOfSignedField_IsRejectedByTheDatabase_Neni25_5(string assignment)
    {
        var (c, _, _, _) = await TrainingSaleAsync();
        var docId = (await c.Db.FiscalDocuments.AsNoTracking().SingleAsync()).Id;
        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            c.Db.Database.ExecuteSqlRawAsync($"UPDATE fiscal_documents SET {assignment} WHERE \"Id\" = {{0}}", docId));
        Assert.Contains("write-once", ex.MessageText);
    }

    [Fact]
    public async Task FiscalDocument_UpdateOfAtkStatusFields_IsAllowed_Neni25_5()
    {
        var (c, _, _, _) = await TrainingSaleAsync();
        var docId = (await c.Db.FiscalDocuments.AsNoTracking().SingleAsync()).Id;
        var changed = await c.Db.Database.ExecuteSqlRawAsync(
            "UPDATE fiscal_documents SET \"AtkStatus\" = 'Accepted', \"AtkTransactionNo\" = 42, \"AtkError\" = NULL, \"SentAt\" = now(), \"Attempts\" = 1, \"SendBy\" = NULL WHERE \"Id\" = {0}",
            docId);
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task FiscalDocument_Creation_IsAudited_WithoutTheSignedPayload_Neni25_5()
    {
        var (c, _, _, _) = await TrainingSaleAsync();
        var docId = (await c.Db.FiscalDocuments.AsNoTracking().SingleAsync()).Id;
        var row = await c.Db.AuditEntries.AsNoTracking().SingleAsync(a => a.CompanyId == c.Id && a.EntityType == "FiscalDocument" && a.Action == "Created");
        Assert.Equal(docId.ToString(), row.EntityId);
        Assert.NotNull(row.EntryHash);
        Assert.Contains("CouponId", row.Changes);
        Assert.DoesNotContain("PosCouponDetails", row.Changes);
        var stored = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.DoesNotContain(stored.Signature, row.Changes);
    }

    [Fact]
    public async Task FiscalDocument_StatusTransition_IsAudited_Neni25_5()
    {
        var (c, _, _, _) = await TrainingSaleAsync();
        var doc = await c.Db.FiscalDocuments.SingleAsync();
        doc.AtkStatus = AtkStatus.Pending;
        await c.Db.SaveChangesAsync();
        var row = await c.Db.AuditEntries.AsNoTracking().SingleAsync(a => a.EntityType == "FiscalDocument" && a.Action == "Updated");
        Assert.Contains("AtkStatus", row.Changes);
    }

    [Fact]
    public async Task RegisterFiscalConfigChange_IsAudited_AndNeverCarriesKeyMaterial_Neni26_8()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c);
        var entity = await c.Db.PosRegisters.SingleAsync(r => r.Id == register.Id);
        entity.EncryptedPrivateKeyPem = Keys.Protect("-----BEGIN EC PRIVATE KEY-----\nAAAA\n-----END EC PRIVATE KEY-----", entity.Id);
        entity.FiscalizationNumber = "694539400125";
        entity.FiscalMode = FiscalMode.Sef;
        await c.Db.SaveChangesAsync();

        var rows = await c.Db.AuditEntries.AsNoTracking().Where(a => a.EntityType == "PosRegister").ToListAsync();
        Assert.Contains(rows, r => r.Action == "Created");
        var update = Assert.Single(rows, r => r.Action == "Updated");
        Assert.Contains("FiscalMode", update.Changes);
        Assert.Contains("FiscalizationNumber", update.Changes);
        Assert.All(rows, r =>
        {
            Assert.DoesNotContain("EncryptedPrivateKeyPem", r.Changes);
            Assert.DoesNotContain("PRIVATE KEY", r.Changes);
            Assert.DoesNotContain("fk1.", r.Changes);
        });
    }

    [Fact]
    public async Task SaveCertificate_ReplacingACertificate_ArchivesTheOldOne_AndAuditsIt_Neni25_5()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var (key1, cert1) = TillCertificate(811234567);
        var (key2, cert2) = TillCertificate(811234567);
        using (key1)
        using (key2)
        {
            Assert.IsType<OkObjectResult>((await Pos(c).SaveCertificate(c.Id, register.Id, new SaveRegisterCertificateRequest(cert1), new Pako.Api.Services.Fiscal.AtkOptions(), Keys)).Result);
            Assert.Empty(c.Db.PosRegisterCertificateHistory);
            var first = (await c.Db.PosRegisters.AsNoTracking().SingleAsync()).CertificateThumbprint;

            var held = await c.Db.PosRegisters.SingleAsync();
            held.EncryptedPrivateKeyPem = Keys.Protect(key2.ExportECPrivateKeyPem(), held.Id);
            await c.Db.SaveChangesAsync();

            Assert.IsType<OkObjectResult>((await Pos(c).SaveCertificate(c.Id, register.Id, new SaveRegisterCertificateRequest(cert2), new Pako.Api.Services.Fiscal.AtkOptions(), Keys)).Result);
            var archived = await c.Db.PosRegisterCertificateHistory.AsNoTracking().SingleAsync();
            Assert.Equal((register.Id, first, cert1.Trim()), (archived.RegisterId, archived.CertificateThumbprint, archived.CertificatePem));
            Assert.NotNull(archived.CertificateNotAfter);
            Assert.Equal(c.UserId, archived.ReplacedByUserId);
            Assert.Equal(2, await c.Db.AuditEntries.CountAsync(a => a.EntityType == "PosRegister" && a.Action == "CertificateSaved"));
            Assert.DoesNotContain(await c.Db.AuditEntries.Select(a => a.Changes).ToListAsync(), ch => ch != null && ch.Contains("PRIVATE KEY"));
        }
    }

    [Fact]
    public async Task AtkOnboard_IsRefused_WhileTheRegisterHasUnacceptedCoupons_Neni31_5()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>((await Pos(c).SaveCertificate(c.Id, register.Id, new SaveRegisterCertificateRequest(certificate), new Pako.Api.Services.Fiscal.AtkOptions(), Keys)).Result);
            var couponId = PosService.CouponIdFor(1, 1, 1);
            Assert.IsAssignableFrom<ObjectResult>(await Submit(c, Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) },
                fiscal: SignedCoupon(key, couponId, 1m, 236m))));
            Assert.Equal(AtkStatus.Pending, (await c.Db.FiscalDocuments.AsNoTracking().SingleAsync()).AtkStatus);

            var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"),
                new AtkFiscalClient(new HttpClient(new OfflineAtk()) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) }), new AtkOptions(), Keys);
            var refused = Assert.IsType<BadRequestObjectResult>(result.Result);
            Assert.Equal(Msg("PosReonboardPendingCoupons"), refused.Value);
            Assert.Empty(c.Db.PosRegisterCertificateHistory);
        }
    }

    [Fact]
    public async Task ServerSigning_UsesTheEncryptedKey_AndBindsItToItsRegister_Neni25_5()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>((await Pos(c).SaveCertificate(c.Id, register.Id, new SaveRegisterCertificateRequest(certificate), new Pako.Api.Services.Fiscal.AtkOptions(), Keys)).Result);
            var entity = await c.Db.PosRegisters.SingleAsync();
            var pem = key.ExportECPrivateKeyPem();
            entity.EncryptedPrivateKeyPem = Keys.Protect(pem, entity.Id);
            await c.Db.SaveChangesAsync();
            Assert.StartsWith("fk1.", entity.EncryptedPrivateKeyPem);
            Assert.DoesNotContain("PRIVATE KEY", entity.EncryptedPrivateKeyPem);

            var sale = (PosOrderResponse)Assert.IsAssignableFrom<ObjectResult>(await Submit(c, Sale(c, session.Id, 1m,
                new List<PosPaymentRequest> { new(c.Cash, 236m) }))!).Value!;
            Assert.Equal((FiscalDocumentType.Sale, AtkStatus.Pending), (sale.Fiscal!.Type, sale.Fiscal.AtkStatus));

            entity.EncryptedPrivateKeyPem = Keys.Protect(pem, Guid.NewGuid());
            await c.Db.SaveChangesAsync();
            var refused = Assert.IsType<ObjectResult>(await Submit(c, Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) })));
            Assert.Equal(503, refused.StatusCode);
            Assert.Equal(Msg("PosFiscalKeyUnavailable"), refused.Value);
        }
    }

    [Fact]
    public async Task FiscalKeyMigration_EncryptsLegacyPlaintextKeys_Atomically_AndIsIdempotent_Neni25_5()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        using var key = FiscalPki.GenerateKey();
        var pem = key.ExportECPrivateKeyPem();
        var entity = await c.Db.PosRegisters.SingleAsync();
        entity.EncryptedPrivateKeyPem = pem;
        await c.Db.SaveChangesAsync();

        Assert.Equal(1, await FiscalKeyMigration.RunAsync(c.Db, Keys, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
        var stored = (await c.Db.PosRegisters.AsNoTracking().SingleAsync()).EncryptedPrivateKeyPem!;
        Assert.StartsWith("fk1.", stored);
        Assert.Equal(pem, Keys.Unprotect(stored, register.Id));
        Assert.Equal(0, await FiscalKeyMigration.RunAsync(c.Db, Keys, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
        Assert.Equal(stored, (await c.Db.PosRegisters.AsNoTracking().SingleAsync()).EncryptedPrivateKeyPem);
    }

    [Fact]
    public void RegisterResponse_NeverExposesKeyMaterial_Neni26_8()
    {
        Assert.DoesNotContain(typeof(RegisterResponse).GetProperties(), p => p.Name.Contains("PrivateKey", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(-49, false)]
    [InlineData(-47, true)]
    [InlineData(10, false)]
    public async Task Sale_OrderedAtOutsideServerTimeBounds_IsRefused_Neni26_5(int hoursOffset, bool accepted)
    {
        var (c, _, session, _) = await TrainingSaleAsync();
        var request = Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) }) with { OrderedAt = TillNow.AddHours(hoursOffset) };
        var result = await Submit(c, request);
        if (accepted) Assert.IsAssignableFrom<ObjectResult>(result);
        else Assert.Equal(Msg("PosOrderTimeInvalid"), Assert.IsType<BadRequestObjectResult>(result).Value);
    }

    [Fact]
    public async Task Sale_OrderedAtWithinFiveMinutesAhead_IsAccepted_Neni26_5()
    {
        var (c, _, session, _) = await TrainingSaleAsync();
        var request = Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) }) with { OrderedAt = TillNow.AddMinutes(4) };
        Assert.IsAssignableFrom<ObjectResult>(await Submit(c, request));
        var tooFar = Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) }) with { OrderedAt = TillNow.AddMinutes(6) };
        Assert.IsType<BadRequestObjectResult>(await Submit(c, tooFar));
    }

    [Fact]
    public async Task TillSignedCoupon_IssuedInTheFuture_IsRefused_Neni26_5()
    {
        var c = await SeedAsync();
        c.Clock = new FixedClock(TillNow.AddDays(-1));
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>((await Pos(c).SaveCertificate(c.Id, register.Id, new SaveRegisterCertificateRequest(certificate), new Pako.Api.Services.Fiscal.AtkOptions(), Keys)).Result);
            var couponId = PosService.CouponIdFor(1, 1, 1);
            var order = Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) }, fiscal: SignedCoupon(key, couponId, 1m, 236m)) with { OrderedAt = TillNow.AddDays(-1) };
            var refused = Assert.IsType<BadRequestObjectResult>(await Submit(c, order));
            Assert.Equal(Msg("PosFiscalIssuedAtInvalid"), refused.Value);
        }
    }
}
