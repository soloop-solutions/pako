using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Pako.Api;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Services;
using Pako.Api.Services.Fiscal;
using Pako.Api.Services.Sef;
using Pako.Domain.Pos;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Atk;
using Sef.Fiscal.Xk.Issuing;

namespace Pako.Tests;

public partial class PosTests
{
    private sealed class FixedNumbering(ulong couponId, int dailyNumber) : IFiscalNumbering
    {
        public Task<(ulong CouponId, int DailyNumber)> ReserveNextAsync(Guid companyId, Guid registerId, int branch, int pos,
            DateTimeOffset time, CancellationToken ct) => Task.FromResult((couponId, dailyNumber));
    }

    private sealed class ThrowingKeys : IFiscalKeyProtector
    {
        public string Protect(string privateKeyPem, Guid registerId) => throw new InvalidOperationException("key protector must not be used");
        public string Unprotect(string stored, Guid registerId) => throw new InvalidOperationException("key protector must not be used");
        public bool IsProtected(string stored) => throw new InvalidOperationException("key protector must not be used");
        public string Protect(string plaintext, string purpose, Guid id) => throw new InvalidOperationException("key protector must not be used");
        public string Unprotect(string stored, string purpose, Guid id) => throw new InvalidOperationException("key protector must not be used");
    }

    private sealed class RemoteGateway(IssuedCoupon coupon) : ISefGateway
    {
        public List<SefIssue> Calls { get; } = [];

        public bool HoldsKeysLocally => false;

        public Task<IssuedCoupon> IssueAsync(SefIssue issue, CancellationToken ct)
        {
            Calls.Add(issue);
            return Task.FromResult(coupon);
        }
    }

    [Fact]
    public async Task InProcessGateway_ProducesTheSameCouponAsTheDirectIssuer()
    {
        using var key = FiscalPki.GenerateKey();
        var request = new IssueRequest(Guid.NewGuid(), Guid.NewGuid(), 1, 1, new FiscalIssuer(811234567, 1, 1, 77, "Prishtinë"), FiscalCouponType.Sale,
            new DateTimeOffset(2026, 12, 7, 10, 30, 0, TimeSpan.Zero), "operator-1",
            [new FiscalCouponLine("Kafe", "cope", 2m, 1.50m, 3.00m, "E")], [new FiscalCouponPayment(FiscalPaymentType.Cash, 3.00m)]);

        var direct = await new CouponIssuer(new FixedNumbering(100001, 7), SignatureEncoding.Der).IssueAsync(request, key, CancellationToken.None);
        var gateway = new InProcessSefGateway(new CouponIssuer(new FixedNumbering(100001, 7), SignatureEncoding.Der));
        var viaGateway = await gateway.IssueAsync(new SefIssue(request, "order:Sale", false, key), CancellationToken.None);

        Assert.True(gateway.HoldsKeysLocally);
        Assert.Equal((direct.CouponId, direct.DailyNumber, direct.IssuedAt), (viaGateway.CouponId, viaGateway.DailyNumber, viaGateway.IssuedAt));
        Assert.True(CouponVerifier.Verify(key, viaGateway.Details, viaGateway.Signature, SignatureEncoding.Der));
        var a = PosCoupon.Parser.ParseFrom(Convert.FromBase64String(direct.Details));
        var b = PosCoupon.Parser.ParseFrom(Convert.FromBase64String(viaGateway.Details));
        b.VerificationNo = a.VerificationNo;
        Assert.Equal(a.ToByteArray(), b.ToByteArray());
    }

    [Fact]
    public async Task PosService_WithGatewayThatDoesNotHoldKeys_SkipsLocalKeyAccess()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        using var key = FiscalPki.GenerateKey();
        var request = new CertificateRequest("C=RKS, O=811234567, OU=1, L=1, CN=X", key, HashAlgorithmName.SHA256);
        using var expired = request.CreateSelfSigned(TillNow.AddYears(-2), TillNow.AddDays(-1));
        var entity = await c.Db.PosRegisters.SingleAsync();
        entity.CertificatePem = expired.ExportCertificatePem();
        entity.EncryptedPrivateKeyPem = "fk1.unreadable";
        await c.Db.SaveChangesAsync();

        var canned = new IssuedCoupon((ulong)PosService.CouponIdFor(1, 1, 42), 42, "ABCDEF0123456789", new DateTimeOffset(TillNow, TimeSpan.Zero),
            "ZGV0YWlscw==", "c2lnbmF0dXJl", "https://qr.example/1");
        var gateway = new RemoteGateway(canned);
        var service = new PosService(c.Db, new StockService(c.Db, new NullStringLocalizer<ErrorMessages>()), new NullStringLocalizer<ErrorMessages>(),
            new AtkFiscalClient(new HttpClient(new OfflineAtk()) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) }), NullLogger<PosService>.Instance,
            new AtkOptions { ApplicationId = 77 }, new ThrowingKeys(), gateway, new FixedClock(TillNow));
        var controller = As(new PosController(c.Db, service,
            new PriceListService(c.Db, new StockService(c.Db, new NullStringLocalizer<ErrorMessages>()), new NumberSeriesService(c.Db), new NullStringLocalizer<ErrorMessages>()),
            new NullStringLocalizer<ErrorMessages>(), CompanyAccessContext.Unrestricted(), Operators(c)), c.UserId);

        var result = await controller.SubmitOrder(c.Id, Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) }));

        Assert.IsAssignableFrom<ObjectResult>(result.Result);
        var order = await c.Db.PosOrders.AsNoTracking().SingleAsync();
        var call = Assert.Single(gateway.Calls);
        Assert.Null(call.Key);
        Assert.False(call.Training);
        Assert.Equal($"{register.Id:N}:{order.ClientUuid:N}:Sale", call.IdempotencyKey);
        Assert.Equal(new DateTimeOffset(TillNow, TimeSpan.Zero), call.Request.Time);
        var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((PosService.CouponIdFor(1, 1, 42), 42, "ABCDEF0123456789", "ZGV0YWlscw==", "c2lnbmF0dXJl", "https://qr.example/1", TillNow),
            (doc.CouponId, doc.DailyNumber, doc.VerificationNo, doc.PosCouponDetails, doc.Signature, doc.QrCode, doc.IssuedAt));
        Assert.Equal(FiscalDocumentType.Sale, doc.Type);
    }
}
