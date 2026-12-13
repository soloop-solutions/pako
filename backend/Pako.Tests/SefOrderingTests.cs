using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pako.Api;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Services;
using Pako.Api.Services.Fiscal;
using Pako.Api.Services.Sef;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Pos;
using Sef.Contracts;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Atk;

namespace Pako.Tests;

public partial class PosTests
{
    private static PosController OrderingController(Co c, ISefGateway gateway, ILogger<PosController> logger, DateTime now) =>
        As(new PosController(c.Db, new PosService(c.Db, new StockService(c.Db, new NullStringLocalizer<ErrorMessages>()), new NullStringLocalizer<ErrorMessages>(),
                new AtkFiscalClient(new HttpClient(new OfflineAtk()) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) }),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PosService>.Instance, new AtkOptions { ApplicationId = 77 }, new ThrowingKeys(), gateway,
                new FixedClock(now)),
            new PriceListService(c.Db, new StockService(c.Db, new NullStringLocalizer<ErrorMessages>()), new NumberSeriesService(c.Db), new NullStringLocalizer<ErrorMessages>()),
            new NullStringLocalizer<ErrorMessages>(), CompanyAccessContext.Unrestricted(), Operators(c), logger), c.UserId);

    private static async Task AssertRefusedBeforeSef(Co c, FakeSef fake, PosOrderRequest request, string expected)
    {
        var result = await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, request);

        Assert.Equal(expected, Assert.IsType<BadRequestObjectResult>(result.Result).Value);
        Assert.Empty(fake.Issued);
        Assert.DoesNotContain(fake.Paths, p => p.StartsWith("POST", StringComparison.Ordinal));
        Assert.Empty(await c.Db.PosOrders.AsNoTracking().Where(o => o.ClientUuid == request.ClientUuid).ToListAsync());
        Assert.Empty(await c.Db.FiscalDocuments.AsNoTracking().ToListAsync());
    }

    private static PosOrderRequest RemoteSale(Guid sessionId, List<PosOrderLineRequest> lines, List<PosPaymentRequest> payments, string? loyaltyCard = null,
        decimal redeemPoints = 0m) =>
        new(Guid.NewGuid(), sessionId, PosOrderKind.Sale, TillNow, lines, payments, LoyaltyCardNumber: loyaltyCard, RedeemPoints: redeemPoints);

    private static string Text(string key, params object[] args) => string.Format(Text(key), args);

    [Fact]
    public async Task Remote_GiftCardRefusal_NoSefCall()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var tender = new PaymentMethod { Id = Guid.NewGuid(), CompanyId = c.Id, Name = "Kartelë dhuratë", Kind = PaymentMethodKind.GiftCard, LedgerAccountId = c.Account("240300") };
        c.Db.PaymentMethods.Add(tender);
        c.Db.GiftCards.Add(new GiftCard { Id = Guid.NewGuid(), CompanyId = c.Id, Number = "GC-1", Kind = GiftCardKind.GiftCard, Balance = 10m });
        await c.Db.SaveChangesAsync();

        var balance = (await c.Db.GiftCards.AsNoTracking().SingleAsync()).Balance;

        await AssertRefusedBeforeSef(c, new FakeSef(), RemoteSale(session.Id, [new(c.Laptop, "Laptop", 1m, 236m, null)], [new(tender.Id, 236m, Reference: "GC-1")]),
            Text("PosGiftCardBalance", "GC-1", balance));
    }

    [Fact]
    public async Task Remote_SerialRefusal_NoSefCall()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var laptop = await c.Db.Items.SingleAsync(i => i.Id == c.Laptop);
        laptop.TrackSerials = true;
        c.Db.ItemSerials.Add(new ItemSerial { Id = Guid.NewGuid(), CompanyId = c.Id, ItemId = c.Laptop, Serial = "IMEI-1", Status = ItemSerialStatus.Sold });
        await c.Db.SaveChangesAsync();

        await AssertRefusedBeforeSef(c, new FakeSef(),
            RemoteSale(session.Id, [new(c.Laptop, "Laptop", 1m, 236m, null, SerialNumber: "IMEI-1")], [new(c.Cash, 236m)]), Text("PosSerialSold", "IMEI-1"));
    }

    [Fact]
    public async Task Remote_LoyaltyRefusal_NoSefCall()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        Assert.IsAssignableFrom<ObjectResult>((await Programs(c).CreateProgram(c.Id, new SaveProgramRequest("Pikë", ProgramKind.Loyalty,
            ProgramRewardKind.BasketDiscount, PointsPerEuro: 1m, PointValue: 0.01m))).Result);
        Assert.IsAssignableFrom<ObjectResult>((await Programs(c).CreateLoyaltyCard(c.Id, new SaveLoyaltyCardRequest("L-1", "Arben"))).Result);
        var points = (await c.Db.LoyaltyCards.AsNoTracking().SingleAsync()).Points;

        await AssertRefusedBeforeSef(c, new FakeSef(), RemoteSale(session.Id, [new(c.Laptop, "Laptop", 1m, 236m, null)], [new(c.Cash, 235m)], "L-1", 100m),
            Text("PosLoyaltyPointsShort", points));
    }

    [Fact]
    public async Task Remote_TicketRefusal_NoSefCall()
    {
        var (c, register, session) = await RemoteRegisterAsync();
        var ticketItem = new Item { Id = Guid.NewGuid(), CompanyId = c.Id, Code = 720, Name = "Biletë", Unit = "copë", Type = ItemType.Service, DefaultUnitPrice = 15m, DefaultTaxDefinitionId = c.S18 };
        c.Db.Items.Add(ticketItem);
        await c.Db.SaveChangesAsync();
        Ok(await HotelApi(c).CreateTicketedEvent(c.Id, new SaveTicketedEventRequest(register.StoreId, "Koncert", DateTime.UtcNow.AddDays(10), 1,
            [new SaveEventTicketTypeRequest(ticketItem.Id)])));

        await AssertRefusedBeforeSef(c, new FakeSef(), RemoteSale(session.Id, [new(ticketItem.Id, "Biletë", 2m, 15m, null)], [new(c.Cash, 30m)]),
            Text("PosTicketsSoldOut", "Koncert"));
    }

    [Fact]
    public async Task Remote_MembershipRefusal_NoSefCall()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var gym = new Item { Id = Guid.NewGuid(), CompanyId = c.Id, Code = 612, Name = "Palestër", Unit = "muaj", Type = ItemType.Service, DefaultUnitPrice = 25m,
            DefaultTaxDefinitionId = c.S18, MembershipDays = 30 };
        c.Db.Items.Add(gym);
        await c.Db.SaveChangesAsync();

        await AssertRefusedBeforeSef(c, new FakeSef(),
            RemoteSale(session.Id, [new(gym.Id, "Palestër", 1m, 25m, null, MembershipNumber: "MB-99999")], [new(c.Cash, 25m)]), Text("PosMembershipNotFound", "MB-99999"));
    }

    [Fact]
    public async Task Remote_LockDateRefusal_PostedSession_NoSefCall()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var service = new Item { Id = Guid.NewGuid(), CompanyId = c.Id, Code = 730, Name = "Servis", Unit = "copë", Type = ItemType.Service, DefaultUnitPrice = 20m, DefaultTaxDefinitionId = c.S18 };
        c.Db.Items.Add(service);
        await c.Db.SaveChangesAsync();
        var closed = (await Pos(c).CloseSession(c.Id, session.Id, new CloseSessionRequest(new List<CountedTenderRequest> { new(c.Cash, 50m) }))).Result;
        Assert.True(closed is OkObjectResult, (closed as ObjectResult)?.Value?.ToString());
        var company = await c.Db.Companies.SingleAsync(x => x.Id == c.Id);
        company.AccountingLockDate = new DateOnly(2026, 10, 31);
        await c.Db.SaveChangesAsync();
        c.Db.ChangeTracker.Clear();

        var late = new PosOrderRequest(Guid.NewGuid(), session.Id, PosOrderKind.Sale, new DateTime(2026, 10, 31, 10, 0, 0, DateTimeKind.Utc),
            [new(service.Id, "Servis", 1m, 20m, null)], [new(c.Cash, 20m)], CreatedOffline: true);
        await AssertRefusedBeforeSef(c, new FakeSef(), late,
            new Pako.Domain.Ledger.AccountingLockDateViolationException(Guid.Empty, new DateOnly(2026, 10, 31), new DateOnly(2026, 10, 31)).Message);
    }

    [Fact]
    public async Task CommitFails_ResendSameClientUuid_AdoptsSameCoupon()
    {
        var (c, register, session) = await RemoteRegisterAsync();
        var fake = new FakeSef();
        var logger = new ListLogger<PosController>();
        var uuid = Guid.NewGuid();
        await c.Db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION test_commit_fails() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'the commit fails in this test'; END $$;
            CREATE TRIGGER trg_test_commit_fails BEFORE INSERT ON fiscal_documents FOR EACH ROW EXECUTE FUNCTION test_commit_fails();
            """);

        await Assert.ThrowsAsync<DbUpdateException>(() => OrderingController(c, Remote(c, fake), logger, TillNow).SubmitOrder(c.Id, OneLaptop(c, session.Id, uuid)));

        var key = PosService.SefIdempotencyKey(register.Id, uuid, "Sale");
        var issued = Assert.Single(fake.Stored).Value.Coupon;
        var error = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("SefCouponUncommitted", error.Message);
        Assert.Contains(key, error.Message);
        Assert.Contains(issued.CouponId.ToString(System.Globalization.CultureInfo.InvariantCulture), error.Message);
        Assert.DoesNotContain("the commit fails", error.Message);
        c.Db.ChangeTracker.Clear();
        await AssertNothingPersisted(c);

        await c.Db.Database.ExecuteSqlRawAsync("DROP TRIGGER trg_test_commit_fails ON fiscal_documents; DROP FUNCTION test_commit_fails();");
        var resent = await OrderingController(c, Remote(c, fake), new ListLogger<PosController>(), TillNow.AddMinutes(1)).SubmitOrder(c.Id, OneLaptop(c, session.Id, uuid));

        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(resent.Result).StatusCode);
        Assert.Equal(2, fake.Issued.Count);
        Assert.Equal([key, key], fake.Issued.Select(i => i.IdempotencyKey).ToList());
        Assert.Equal([key], ByKeyLookups(fake));
        Assert.Single(fake.Stored);
        var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((issued.CouponId, issued.Details, AtkStatus.SefManaged), (doc.CouponId, doc.PosCouponDetails, doc.AtkStatus));
    }

    [Fact]
    public async Task OrphanReport_ListsSefCouponWithoutPakoRow()
    {
        var (c, register, session) = await RemoteRegisterAsync();
        var fake = new FakeSef();
        var sold = await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.NewGuid()));
        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(sold.Result).StatusCode);
        var at = SefNow;
        var lostKey = PosService.SefIdempotencyKey(register.Id, Guid.NewGuid(), "Sale");
        var lost = fake.Store(fake.Issued[0] with { IdempotencyKey = lostKey }, at.AddMinutes(1));
        fake.Store(fake.Issued[0] with { IdempotencyKey = "outside-the-window" }, at.AddDays(-3));

        var attribute = typeof(PosController).GetMethod(nameof(PosController.SefOrphans))!
            .GetCustomAttributes(typeof(RequireCompanyAccessAttribute), false).Cast<RequireCompanyAccessAttribute>().Single();
        Assert.Equal(new object[] { false, true, Pako.Domain.Hr.AccessModule.Pos, false }, attribute.Arguments);
        Assert.Equal("sef/orphans", typeof(PosController).GetMethod(nameof(PosController.SefOrphans))!
            .GetCustomAttributes(typeof(HttpGetAttribute), false).Cast<HttpGetAttribute>().Single().Template);

        var day = new DateOnly(2026, 10, 31);
        var orphans = Ok(await Pos(c).SefOrphans(c.Id, day, day, SefOver(c, fake)));

        var orphan = Assert.Single(orphans);
        Assert.Equal(new SefOrphanCouponResponse(lostKey, lost.CouponId, lost.IssuedAt.UtcDateTime, "Pending", "Sale"), orphan);

        var wide = Ok(await Pos(c).SefOrphans(c.Id, day.AddDays(-40), day, SefOver(c, fake)));
        Assert.Equal([lostKey, "outside-the-window"], wide.Select(o => o.IdempotencyKey).Order(StringComparer.Ordinal).ToList());
        Assert.All(fake.ListWindows, w => Assert.True(w.To - w.From <= TimeSpan.FromDays(31)));

        var none = Assert.IsAssignableFrom<ObjectResult>((await Pos(c).SefOrphans(c.Id, day, day)).Result);
        Assert.Equal((503, (object?)Text("PosSefOnboardingUnavailable")), (none.StatusCode, none.Value));
        await c.Db.SefCredentials.ExecuteDeleteAsync();
        var missing = Assert.IsAssignableFrom<ObjectResult>((await Pos(c).SefOrphans(c.Id, day, day, SefOver(c, fake, credential: false))).Result);
        Assert.Equal((502, (object?)Text("PosSefCredentialMissing")), (missing.StatusCode, missing.Value));
    }

    [Fact]
    public async Task OrphanReport_IgnoresTraining()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Training);
        var session = await OpenAsync(c, register.Id);
        var fake = new FakeSef();
        var trained = await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.NewGuid()));
        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(trained.Result).StatusCode);
        var training = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal(FiscalDocumentType.Training, training.Type);

        var at = SefNow;
        var template = new IssueCouponRequest("x", LinkedSefRegister, CouponKind.Sale, at, "op",
            [new IssueLine("Laptop", 1m, 236m, 236m, "E", "TT", null)], [new IssuePayment(PaymentKind.Cash, 236m)], null, 0m);
        var sale = fake.Store(template with { IdempotencyKey = "sef-sale" }, at);
        Assert.Equal(training.CouponId, sale.CouponId);
        fake.Store(template with { IdempotencyKey = "sef-training", Kind = CouponKind.Training }, at);

        var day = new DateOnly(2026, 10, 31);
        var orphans = Ok(await Pos(c).SefOrphans(c.Id, day, day, SefOver(c, fake)));

        Assert.Equal(["sef-sale"], orphans.Select(o => o.IdempotencyKey).ToList());
    }

    [Fact]
    public async Task OrphanReport_ListsSefCouponCollidingWithPakoCouponId()
    {
        var (c, register, session) = await RemoteRegisterAsync();
        var fake = new FakeSef();
        await AddFiscalDocumentAsync(c, register.Id, session.Id, PosService.CouponIdFor(1, 1, 1), 1, TillNow, FiscalDocumentType.Sale);
        var at = SefNow;
        var template = new IssueCouponRequest("x", LinkedSefRegister, CouponKind.Sale, at, "op",
            [new IssueLine("Laptop", 1m, 236m, 236m, "E", "TT", null)], [new IssuePayment(PaymentKind.Cash, 236m)], null, 0m);
        var collided = fake.Store(template with { IdempotencyKey = PosService.SefIdempotencyKey(register.Id, Guid.NewGuid(), "Sale") }, at);
        Assert.Equal(PosService.CouponIdFor(1, 1, 1), collided.CouponId);
        var sold = await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.NewGuid()));
        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(sold.Result).StatusCode);

        var day = new DateOnly(2026, 10, 31);
        var orphans = Ok(await Pos(c).SefOrphans(c.Id, day, day, SefOver(c, fake)));

        Assert.Equal([collided.CouponId], orphans.Select(o => o.CouponId).ToList());
    }

    [Fact]
    public async Task Sync_CancelAndReturn_KeysAgreeWithTheRemoteGateway()
    {
        var c = await SeedAsync();
        var (register, session) = await LinkedRemoteRegisterAsync(c);
        var fake = new FakeSef();
        var controller = SendingController(c, Remote(c, fake), new ThrowingKeys(), new SendCountingAtk());
        async Task<PosOrderResponse> Submit(PosOrderRequest request)
        {
            var created = Assert.IsAssignableFrom<ObjectResult>((await controller.SubmitOrder(c.Id, request)).Result);
            Assert.True(created.StatusCode == 201, $"{created.StatusCode} {created.Value}");
            c.Db.ChangeTracker.Clear();
            return (PosOrderResponse)created.Value!;
        }
        var first = await Submit(OneLaptop(c, session.Id, Guid.NewGuid()));
        var second = await Submit(OneLaptop(c, session.Id, Guid.NewGuid()));
        await Submit(new PosOrderRequest(Guid.NewGuid(), session.Id, PosOrderKind.Return, TillNow,
            [new(c.Laptop, "Laptop", 1m, 236m, null, OriginalLineId: first.Lines[0].Id)], [new(c.Cash, 236m)], OriginalOrderId: first.Id, Reason: "Defekt"));
        await Submit(new PosOrderRequest(Guid.NewGuid(), session.Id, PosOrderKind.Cancel, TillNow, [], [new(c.Cash, 236m)],
            OriginalOrderId: second.Id, Reason: "Gabim"));
        Assert.Equal([CouponKind.Sale, CouponKind.Sale, CouponKind.Return, CouponKind.Cancel], fake.Issued.Select(i => i.Kind).ToList());
        foreach (var key in fake.Stored.Keys.ToList()) SetSefState(fake, key, Sef.Contracts.CouponState.Accepted, 11);

        var result = await Sync(c.Db, fake).RunAsync(c.Id, SefCouponSync.BatchSize, CancellationToken.None);

        Assert.Equal((4, 4, 0), result);
        Assert.Equal(fake.Issued.Select(i => i.IdempotencyKey).Order(StringComparer.Ordinal), ByKeyLookups(fake).Order(StringComparer.Ordinal));
        Assert.Contains(ByKeyLookups(fake), k => k.EndsWith(":Return", StringComparison.Ordinal));
        Assert.Contains(ByKeyLookups(fake), k => k.EndsWith(":Cancel", StringComparison.Ordinal));
        Assert.All(await c.Db.FiscalDocuments.AsNoTracking().ToListAsync(), d => Assert.Equal(AtkStatus.Accepted, d.AtkStatus));
    }

    [Fact]
    public async Task SyncAction_OnlyLooksUpItsOwnCompany()
    {
        var a = await SeedAsync();
        var b = await SeedAsync(a.Db, "811234568");
        StoreCredential(a, a.Id, NewSefToken());
        StoreCredential(a, b.Id, NewSefToken());
        var fake = new FakeSef();
        var (registerA, sessionA) = await LinkedRemoteRegisterAsync(a);
        var (registerB, sessionB) = await LinkedRemoteRegisterAsync(b);
        var keyA = await SefManagedSaleAsync(a, fake, registerA.Id, sessionA.Id);
        var keyB = await SefManagedSaleAsync(b, fake, registerB.Id, sessionB.Id);
        SetSefState(fake, keyA, Sef.Contracts.CouponState.Accepted, 7);
        SetSefState(fake, keyB, Sef.Contracts.CouponState.Accepted, 8);

        var ok = Assert.IsType<OkObjectResult>((await Pos(a).SyncSefCoupons(a.Id, new SefCredentialStore(a.Db, Keys), Sync(a.Db, fake))).Result);

        Assert.Equal(new SefCouponSyncResponse(1, 1, 0), ok.Value);
        Assert.Equal([keyA], ByKeyLookups(fake));
        var docB = await a.Db.FiscalDocuments.AsNoTracking().SingleAsync(d => d.CompanyId == b.Id);
        Assert.Equal((AtkStatus.SefManaged, (DateTime?)null, (ulong?)null), (docB.AtkStatus, docB.NextRetryAt, docB.AtkTransactionNo));
        Assert.Equal(AtkStatus.Accepted, (await a.Db.FiscalDocuments.AsNoTracking().SingleAsync(d => d.CompanyId == a.Id)).AtkStatus);
    }

    private static PosOrderRequest TooLongReturn(Co c, Guid sessionId, PosOrderResponse sale) =>
        new(Guid.NewGuid(), sessionId, PosOrderKind.Return, TillNow, [new(c.Laptop, "Laptop", 1m, 236m, null, OriginalLineId: sale.Lines[0].Id)],
            [new(c.Cash, 236m)], OriginalOrderId: sale.Id, Reason: new string('r', 300));

    private static PosOrderRequest TooLongSale(Co c, Guid sessionId) =>
        new(Guid.NewGuid(), sessionId, PosOrderKind.Sale, TillNow, [new(c.Laptop, new string('d', 300), 1m, 236m, null)], [new(c.Cash, 236m)]);

    [Fact]
    public async Task Remote_FieldTooLong_NoSefCall()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var fake = new FakeSef();
        var created = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id))).Result);
        var sale = (PosOrderResponse)created.Value!;
        c.Db.ChangeTracker.Clear();

        var reason = await Assert.ThrowsAsync<Pako.Infrastructure.FieldTooLongException>(() =>
            PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, TooLongReturn(c, session.Id, sale)));
        c.Db.ChangeTracker.Clear();
        var description = await Assert.ThrowsAsync<Pako.Infrastructure.FieldTooLongException>(() =>
            PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, TooLongSale(c, session.Id)));
        c.Db.ChangeTracker.Clear();

        Assert.Equal(("Reason", 256), (reason.Field, reason.MaxLength));
        Assert.Equal(("Description", 256), (description.Field, description.MaxLength));
        Assert.Single(fake.Issued);
        Assert.Single(await c.Db.PosOrders.AsNoTracking().ToListAsync());
        Assert.Single(await c.Db.FiscalDocuments.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task InProcess_FieldTooLong_SameErrorAsBefore()
    {
        var (c, _, session) = await SignedRegisterAsync();
        var created = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, InProcess(c), Keys).SubmitOrder(c.Id, OneLaptop(c, session.Id))).Result);
        var sale = (PosOrderResponse)created.Value!;
        c.Db.ChangeTracker.Clear();

        var reason = await Assert.ThrowsAsync<Pako.Infrastructure.FieldTooLongException>(() =>
            PosWith(c, InProcess(c), Keys).SubmitOrder(c.Id, TooLongReturn(c, session.Id, sale)));
        c.Db.ChangeTracker.Clear();
        var description = await Assert.ThrowsAsync<Pako.Infrastructure.FieldTooLongException>(() =>
            PosWith(c, InProcess(c), Keys).SubmitOrder(c.Id, TooLongSale(c, session.Id)));
        c.Db.ChangeTracker.Clear();

        Assert.Equal(("Reason", 256), (reason.Field, reason.MaxLength));
        Assert.Equal(("Description", 256), (description.Field, description.MaxLength));
        Assert.Single(await c.Db.FiscalDocuments.AsNoTracking().ToListAsync());
        var next = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, InProcess(c), Keys).SubmitOrder(c.Id, OneLaptop(c, session.Id))).Result);
        Assert.Equal(PosService.CouponIdFor(1, 1, 2), ((PosOrderResponse)next.Value!).Fiscal!.CouponId);
    }

    [Fact]
    public async Task OrphanReport_RefusesBadPeriod_AndWalksEveryPage()
    {
        var (c, register, _) = await RemoteRegisterAsync();
        var fake = new FakeSef { ListPageSize = 2 };
        var template = new IssueCouponRequest("x", LinkedSefRegister, CouponKind.Sale, SefNow, "op",
            [new IssueLine("Laptop", 1m, 236m, 236m, "E", "TT", null)], [new IssuePayment(PaymentKind.Cash, 236m)], null, 0m);
        var keys = Enumerable.Range(0, 5).Select(i => PosService.SefIdempotencyKey(register.Id, Guid.NewGuid(), "Sale")).ToList();
        foreach (var key in keys) fake.Store(template with { IdempotencyKey = key }, SefNow);
        var day = new DateOnly(2026, 10, 31);

        var orphans = Ok(await Pos(c).SefOrphans(c.Id, day, day, SefOver(c, fake)));

        Assert.Equal(keys, orphans.Select(o => o.IdempotencyKey).ToList());
        Assert.Equal(3, fake.ListWindows.Count);

        foreach (var (from, to) in new[] { (day, day.AddDays(-1)), (day.AddDays(-401), day) })
        {
            var refused = Assert.IsType<BadRequestObjectResult>((await Pos(c).SefOrphans(c.Id, from, to, SefOver(c, fake))).Result);
            Assert.Equal(Text("PosReportPeriodInvalid"), refused.Value);
        }
        Assert.Equal(3, fake.ListWindows.Count);
        Assert.IsType<OkObjectResult>((await Pos(c).SefOrphans(c.Id, day.AddDays(-400), day, SefOver(c, fake))).Result);
    }
}
