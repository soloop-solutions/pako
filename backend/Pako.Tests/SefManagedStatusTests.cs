using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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

namespace Pako.Tests;

public partial class PosTests
{
    private sealed class SendCountingAtk : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var n = Interlocked.Increment(ref _calls);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"message\":\"ok\",\"transaction_id\":" + (4000 + n) + "}", System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private static PosService SendingPos(Pako.Infrastructure.PakoDbContext db, ISefGateway gateway, IFiscalKeyProtector keys, HttpMessageHandler atk) =>
        new(db, new StockService(db, new NullStringLocalizer<ErrorMessages>()), new NullStringLocalizer<ErrorMessages>(),
            new AtkFiscalClient(new HttpClient(atk) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) }), NullLogger<PosService>.Instance,
            new AtkOptions { ApplicationId = 77 }, keys, gateway, new FixedClock(TillNow));

    private static PosController SendingController(Co c, ISefGateway gateway, IFiscalKeyProtector keys, HttpMessageHandler atk) =>
        As(new PosController(c.Db, SendingPos(c.Db, gateway, keys, atk),
            new PriceListService(c.Db, new StockService(c.Db, new NullStringLocalizer<ErrorMessages>()), new NumberSeriesService(c.Db), new NullStringLocalizer<ErrorMessages>()),
            new NullStringLocalizer<ErrorMessages>(), CompanyAccessContext.Unrestricted(), Operators(c)), c.UserId);

    private static IServiceProvider SendingScope(Pako.Infrastructure.PakoDbContext db, ISefGateway gateway, HttpMessageHandler atk) =>
        new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton(SendingPos(db, gateway, new ThrowingKeys(), atk))
            .AddSingleton<Microsoft.Extensions.Logging.ILogger<PosService>>(NullLogger<PosService>.Instance)
            .BuildServiceProvider();

    private async Task<(Co C, RegisterResponse Register, SessionSummaryResponse Session, FiscalDocument Doc)> SefManagedSaleAsync()
    {
        var (c, register, session) = await RemoteRegisterAsync();
        var atk = new SendCountingAtk();
        var result = await SendingController(c, Remote(c, new FakeSef()), new ThrowingKeys(), atk).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.NewGuid()));
        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
        Assert.Equal(0, atk.Calls);
        return (c, register, session, await c.Db.FiscalDocuments.AsNoTracking().SingleAsync());
    }

    [Fact]
    public async Task Remote_Sale_StoredAsSefManaged_NoNextRetry()
    {
        var (_, _, _, doc) = await SefManagedSaleAsync();

        Assert.Equal(AtkStatus.SefManaged, doc.AtkStatus);
        Assert.Null(doc.NextRetryAt);
        Assert.Equal(doc.IssuedAt + TimeSpan.FromHours(48), doc.SendBy);
        Assert.Equal(0, doc.Attempts);
    }

    [Fact]
    public async Task SubmitOrder_Remote_NoPostCommitAtkCall()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var atk = new SendCountingAtk();

        var result = await SendingController(c, Remote(c, new FakeSef()), new ThrowingKeys(), atk).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.NewGuid()));

        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
        Assert.Equal(0, atk.Calls);
        Assert.Empty(await c.Db.FiscalTransmissionLogs.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task RetryJob_NeverClaimsSefManaged()
    {
        var (c, _, _, doc) = await SefManagedSaleAsync();
        await c.Db.Database.ExecuteSqlRawAsync("UPDATE fiscal_documents SET \"NextRetryAt\" = now() - interval '1 hour'");
        var forced = (await c.Db.FiscalDocuments.AsNoTracking().SingleAsync()).NextRetryAt;

        var atk = new SendCountingAtk();
        await using var other = PostgresTestDatabase.CreateAdditionalContext(c.Db);
        await AtkCouponRetryJob.RunAsync(SendingScope(other, InProcess(c), atk), CancellationToken.None);

        Assert.Equal(0, atk.Calls);
        var after = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((AtkStatus.SefManaged, forced, 0), (after.AtkStatus, after.NextRetryAt, after.Attempts));
        Assert.Equal(doc.Id, after.Id);
    }

    [Fact]
    public async Task TrySendToAtk_SefManaged_IsNoOp()
    {
        var (c, _, _, _) = await SefManagedSaleAsync();
        var atk = new SendCountingAtk();
        var pos = SendingPos(c.Db, InProcess(c), new ThrowingKeys(), atk);
        var doc = await c.Db.FiscalDocuments.SingleAsync();

        await pos.TrySendToAtkAsync(doc);
        await c.Db.SaveChangesAsync();

        Assert.Equal(0, atk.Calls);
        var after = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((AtkStatus.SefManaged, 0, (DateTime?)null, (ulong?)null), (after.AtkStatus, after.Attempts, after.SentAt, after.AtkTransactionNo));
        Assert.Empty(await c.Db.FiscalTransmissionLogs.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task ManualRetry_SefManaged_Returns409()
    {
        var (c, _, _, doc) = await SefManagedSaleAsync();
        var atk = new SendCountingAtk();

        var result = await SendingController(c, InProcess(c), new ThrowingKeys(), atk).AtkRetry(c.Id, doc.OrderId);

        var conflict = Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Equal(Text("PosSefManagedCoupon"), conflict.Value);
        Assert.Equal(0, atk.Calls);
        var after = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((AtkStatus.SefManaged, 0), (after.AtkStatus, after.Attempts));
    }

    [Fact]
    public async Task ReonboardPendingCheck_CountsSefManaged()
    {
        var (c, register, _, _) = await SefManagedSaleAsync();
        var fake = new FakeSefRegisters();
        var atk = new CountingAtkHandler();

        var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(atk),
            new AtkOptions { ApplicationId = 77 }, new ThrowingKeys(), RemoteMode, SefOver(c, fake));

        Assert.Equal(Text("PosReonboardPendingCoupons"), Assert.IsType<BadRequestObjectResult>(result.Result).Value);
        Assert.Empty(fake.Paths);
        Assert.Equal(0, atk.Calls);
    }

    [Fact]
    public async Task SessionReport_CountsSefManagedAsPending()
    {
        var (c, _, session, _) = await SefManagedSaleAsync();

        var report = Assert.IsType<SessionReportResponse>(Assert.IsType<OkObjectResult>((await Pos(c).SessionReport(c.Id, session.Id)).Result).Value);

        Assert.Equal(1, report.PendingFiscal);
    }

    [Fact]
    public async Task Shadow_And_InProcess_StillPending()
    {
        var (shadowCo, _, shadowSession) = await SignedRegisterAsync();
        var shadow = new ShadowSefGateway(InProcess(shadowCo), SefOver(shadowCo, new FakeSef()), NullLogger<ShadowSefGateway>.Instance);
        var shadowResult = await SendingController(shadowCo, shadow, Keys, new OfflineAtk()).SubmitOrder(shadowCo.Id, OneLaptop(shadowCo, shadowSession.Id, Guid.NewGuid()));
        await shadow.LastShadow;
        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(shadowResult.Result).StatusCode);
        var shadowDoc = await shadowCo.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal(AtkStatus.Pending, shadowDoc.AtkStatus);
        Assert.NotNull(shadowDoc.NextRetryAt);

        var (inProcessCo, _, inProcessSession) = await SignedRegisterAsync();
        var inProcessResult = await SendingController(inProcessCo, InProcess(inProcessCo), Keys, new OfflineAtk())
            .SubmitOrder(inProcessCo.Id, OneLaptop(inProcessCo, inProcessSession.Id, Guid.NewGuid()));
        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(inProcessResult.Result).StatusCode);
        var inProcessDoc = await inProcessCo.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal(AtkStatus.Pending, inProcessDoc.AtkStatus);
        Assert.NotNull(inProcessDoc.NextRetryAt);
    }

    [Fact]
    public async Task Training_Remote_StillNotSent()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Training);
        var session = await OpenAsync(c, register.Id);
        var fake = new FakeSef { Down = true };
        var atk = new SendCountingAtk();

        var result = await SendingController(c, Remote(c, fake), new ThrowingKeys(), atk).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.NewGuid()));

        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
        Assert.Empty(fake.Paths);
        Assert.Equal(0, atk.Calls);
        var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((FiscalDocumentType.Training, AtkStatus.NotSent, (DateTime?)null), (doc.Type, doc.AtkStatus, doc.NextRetryAt));
    }

    [Fact]
    public void SefManaged_Message_InBothLanguages()
    {
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en");
            Assert.Equal("This coupon is sent by the fiscal service; retry it there.", Text("PosSefManagedCoupon"));
            System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("sq");
            Assert.Equal("Ky kupon dërgohet nga shërbimi fiskal; riprovojeni atje.", Text("PosSefManagedCoupon"));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = previous;
        }
    }
}
