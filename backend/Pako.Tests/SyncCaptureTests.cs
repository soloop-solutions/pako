using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Pako.Api;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Services;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Pos;
using Pako.Domain.Sync;
using Pako.Infrastructure;
using Pako.Infrastructure.Sync;
using Sef.Fiscal.Xk;
using static Pako.Tests.StockReportTestSupport;

namespace Pako.Tests;

public sealed class SyncCaptureTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly List<PakoDbContext> _contexts = new();
    private string _connectionString = null!;
    private readonly Guid _home = Guid.NewGuid();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var db in _contexts) await db.DisposeAsync();
    }

    private sealed class CountingSignal : ISyncCaptureSignal
    {
        public int Count { get; private set; }
        public void Notify() => Count++;
    }

    private sealed class ThrowingSignal : ISyncCaptureSignal
    {
        public int Calls { get; private set; }
        public void Notify()
        {
            Calls++;
            throw new InvalidOperationException("signal down");
        }
    }

    private PakoDbContext Db(ISyncSide? side = null, ISyncCaptureSignal? signal = null)
    {
        var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_connectionString).Options, null, side, signal);
        _contexts.Add(db);
        return db;
    }

    private sealed record Seeded(StockCo C, Guid Main, Guid Other, Guid SeedBill);

    private async Task<Seeded> SeedAsync(bool homeOther = true)
    {
        var db = await PostgresTestDatabase.CreateAsync();
        _contexts.Add(db);
        _connectionString = db.Database.GetConnectionString()!;
        var c = await StockReportTestSupport.SeedAsync(db);
        var main = (await Stock(c).DefaultWarehouseAsync(c.Id)).Id;
        await db.SaveChangesAsync();
        var other = main == c.MainWarehouse ? c.ShopWarehouse : c.MainWarehouse;
        var bill = await BillAsync(c, c.Laptop, Mar1, 10, 118m);
        await HomeAsync(c, main);
        if (homeOther) await HomeAsync(c, other);
        return new Seeded(c, main, other, bill.Id);
    }

    private async Task HomeAsync(StockCo c, Guid warehouseId)
    {
        var db = Db();
        db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = warehouseId, CompanyId = c.Id, HomeId = _home, AssignedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
    }

    private StockCo On(StockCo c, ISyncSide side, ISyncCaptureSignal? signal = null) => new()
    {
        Db = Db(side, signal), Id = c.Id, UserId = c.UserId, Customer = c.Customer, Vendor = c.Vendor, S18 = c.S18, B18 = c.B18,
        Laptop = c.Laptop, MainWarehouse = c.MainWarehouse, ShopWarehouse = c.ShopWarehouse,
    };

    private StockCo Home(StockCo c, ISyncCaptureSignal? signal = null) => On(c, ISyncSide.Home(_home), signal);

    private static T As<T>(T controller, Guid userId) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(ClaimTypes.Email, "arta@pako.test"),
                }, "TestAuth"))
            }
        };
        return controller;
    }

    private sealed class OfflineAtk : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("ATK is offline in tests");
    }

    private sealed class FixedClock(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }

    private static readonly Pako.Api.Services.Fiscal.FiscalKeyProtector Keys = Pako.Api.Services.Fiscal.FiscalKeyProtector.From(
        new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), allowDevFallback: true);

    private static readonly Microsoft.AspNetCore.DataProtection.IDataProtectionProvider Protection =
        new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider();

    private static NullStringLocalizer<ErrorMessages> L => new();

    private static PosController Pos(StockCo c) =>
        As(new PosController(c.Db, new PosService(c.Db, new StockService(c.Db, L), L,
                new AtkFiscalClient(new HttpClient(new OfflineAtk()) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) }), NullLogger<PosService>.Instance,
                new Pako.Api.Services.Fiscal.AtkOptions { ApplicationId = 77 }, Keys,
                new Pako.Api.Services.Sef.InProcessSefGateway(new Sef.Fiscal.Xk.Issuing.CouponIssuer(new Pako.Api.Services.Fiscal.EfFiscalNumbering(c.Db), SignatureEncoding.Der)),
                new FixedClock(new DateTime(2026, 10, 31, 12, 0, 0, DateTimeKind.Utc))),
            new PriceListService(c.Db, new StockService(c.Db, L), new NumberSeriesService(c.Db), L),
            L, CompanyAccessContext.Unrestricted(), new PosOperatorService(c.Db, Protection, L)), c.UserId);

    private sealed record Till(Guid SessionId, Guid Cash, Guid RegisterId);

    private static async Task<Till> OpenTillAsync(StockCo c, Guid warehouseId)
    {
        var store = (StoreResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).CreateStore(c.Id,
            new SaveStoreRequest("PR1", "Prishtina 1", "Rr. Agim Ramadani", 1, "Prishtinë", warehouseId))).Result).Value!;
        var register = (RegisterResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).CreateRegister(c.Id,
            new SaveRegisterRequest(store.Id, "K1", "Arka 1", RegisterProfile.Retail, FiscalMode.Training, 1, c.Account("100100")))).Result).Value!;
        var session = (SessionSummaryResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).OpenSession(c.Id, register.Id, new OpenSessionRequest(50m))).Result).Value!;
        var cash = (await c.Db.PaymentMethods.AsNoTracking().FirstAsync(m => m.CompanyId == c.Id && m.Kind == PaymentMethodKind.Cash)).Id;
        return new Till(session.Id, cash, register.Id);
    }

    private static async Task<PosOrderResponse> SubmitAsync(StockCo c, PosOrderRequest request) =>
        (PosOrderResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).SubmitOrder(c.Id, request)).Result).Value!;

    private static Task<PosOrderResponse> SaleAsync(StockCo c, Till till) =>
        SubmitAsync(c, new PosOrderRequest(Guid.NewGuid(), till.SessionId, PosOrderKind.Sale, new DateTime(2026, 10, 31, 10, 0, 0, DateTimeKind.Utc),
            new List<PosOrderLineRequest> { new(c.Laptop, "Laptop", 1m, 236m, null) }, new List<PosPaymentRequest> { new(till.Cash, 236m) }));

    private static async Task SiteIssueAsync(StockCo c, Guid warehouseId)
    {
        var works = new Item
        {
            Id = Guid.NewGuid(), CompanyId = c.Id, Code = 50, Name = "Punë", Unit = "copë", Type = ItemType.Service, DefaultTaxDefinitionId = c.S18,
        };
        c.Db.Items.Add(works);
        await c.Db.SaveChangesAsync();
        var site = (SiteResponse)Assert.IsAssignableFrom<ObjectResult>((await As(new ConstructionController(c.Db, L, Tax), c.UserId)
            .CreateSite(c.Id, new SaveSiteRequest("Kantieri", c.Customer, 1000m, 0m, works.Id,
                new List<CostCodeRequest> { new("MAT", "Materiale", 1000m) }, new List<BoqLineRequest>(), "KANT-1"))).Result).Value!;
        await PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.SiteIssue, Mar5, warehouseId,
            new List<StockDocumentLineRequest> { new(c.Laptop, 1m, CostCodeId: site.CostCodes[0].Id) }, SiteId: site.Id));
    }

    private async Task<Guid> VanAsync(StockCo c)
    {
        var vehicle = (VehicleResponse)Assert.IsAssignableFrom<ObjectResult>((await As(new VehiclesController(c.Db, Stock(c), L), c.UserId).Create(c.Id,
            new SaveVehicleRequest("01-123-AB", "Fiat", "Doblo", VehicleType.Van, VehicleStatus.Active, c.UserId, null, null, null, true))).Result).Value!;
        await HomeAsync(c, vehicle.StockWarehouseId!.Value);
        return vehicle.StockWarehouseId.Value;
    }

    private static async Task VanInvoiceAsync(StockCo c, Guid van)
    {
        var invoices = As(new InvoicesController(c.Db, Tax, new Pako.Domain.Invoicing.DocumentNumberService(), new NumberSeriesService(c.Db), L, CompanyAccessContext.Unrestricted()), c.UserId);
        var created = (InvoiceResponse)Assert.IsAssignableFrom<ObjectResult>((await invoices.Create(c.Id, new CreateInvoiceRequest(c.Customer, Mar10, Mar10,
            new List<CreateInvoiceLineRequest> { new("Laptop", 2m, 236m, c.S18, null, null, c.Laptop) }, WarehouseId: van))).Result).Value!;
        Assert.IsType<OkObjectResult>((await invoices.Post(c.Id, created.Id)).Result);
    }

    private static async Task SalesReturnAsync(StockCo c, Guid invoiceId)
    {
        var invoices = As(new InvoicesController(c.Db, Tax, new Pako.Domain.Invoicing.DocumentNumberService(), new NumberSeriesService(c.Db), L, CompanyAccessContext.Unrestricted()), c.UserId);
        var created = (InvoiceResponse)Assert.IsAssignableFrom<ObjectResult>((await invoices.Create(c.Id, new CreateInvoiceRequest(c.Customer, Mar10, Mar10,
            new List<CreateInvoiceLineRequest> { new("Laptop", 1m, 236m, c.S18, null, null, c.Laptop) },
            Pako.Domain.Invoicing.DocumentType.SalesReturn, invoiceId))).Result).Value!;
        Assert.IsType<OkObjectResult>((await invoices.Post(c.Id, created.Id)).Result);
    }

    private async Task<Func<Task>> PrepareAsync(string source, Seeded s)
    {
        var (c, main, other) = (Home(s.C), s.Main, s.Other);
        switch (source)
        {
            case "Invoice": return () => InvoiceAsync(c, c.Laptop, Mar5, 1, 236m);
            case "Bill": return () => BillAsync(c, c.Laptop, Mar5, 1, 118m);
            case "SalesReturn":
                {
                    var invoice = await InvoiceAsync(c, c.Laptop, Mar5, 2, 236m);
                    return () => SalesReturnAsync(c, invoice.Id);
                }
            case "PurchaseReturn": return () => BillAsync(c, c.Laptop, Mar5, 2, 118m, Pako.Domain.Bills.DocumentType.PurchaseReturn, s.SeedBill);
            case "Opening": return () => PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Opening, Mar5, main,
                new List<StockDocumentLineRequest> { new(c.Laptop, 1m, 100m) }));
            case "Transfer": return () => PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Transfer, Mar5, main,
                new List<StockDocumentLineRequest> { new(c.Laptop, 1m) }, DestinationWarehouseId: other));
            case "Count": return () => PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Count, Mar5, main,
                new List<StockDocumentLineRequest> { new(c.Laptop, 15m) }));
            case "WriteOff": return () => PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.WriteOff, Mar20, main,
                new List<StockDocumentLineRequest> { new(c.Laptop, 1m) }, Reason: WriteOffReason.Expired, AtkNoticeDate: Mar1));
            case "Receipt": return () => PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Receipt, Mar5, main,
                new List<StockDocumentLineRequest> { new(c.Laptop, 1m, 100m) }, PartnerId: c.Vendor));
            case "Delivery": return () => PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Delivery, Mar5, main,
                new List<StockDocumentLineRequest> { new(c.Laptop, 1m) }, PartnerId: c.Customer));
            case "SiteIssue": return () => SiteIssueAsync(c, main);
            case "PosSale":
                {
                    var till = await OpenTillAsync(c, main);
                    return () => SaleAsync(c, till);
                }
            case "PosReturn":
                {
                    var till = await OpenTillAsync(c, main);
                    var sale = await SaleAsync(c, till);
                    return () => SubmitAsync(c, new PosOrderRequest(Guid.NewGuid(), till.SessionId, PosOrderKind.Return,
                        new DateTime(2026, 10, 31, 11, 0, 0, DateTimeKind.Utc),
                        new List<PosOrderLineRequest> { new(c.Laptop, "Laptop", 1m, 236m, null, OriginalLineId: sale.Lines[0].Id) },
                        new List<PosPaymentRequest> { new(till.Cash, 236m) }, OriginalOrderId: sale.Id, Reason: "Defekt"));
                }
            case "PosCancel":
                {
                    var till = await OpenTillAsync(c, main);
                    var sale = await SaleAsync(c, till);
                    return () => SubmitAsync(c, new PosOrderRequest(Guid.NewGuid(), till.SessionId, PosOrderKind.Cancel,
                        new DateTime(2026, 10, 31, 11, 0, 0, DateTimeKind.Utc), new List<PosOrderLineRequest>(),
                        new List<PosPaymentRequest> { new(till.Cash, 236m) }, OriginalOrderId: sale.Id, Reason: "Gabim"));
                }
            case "VanSale":
                {
                    var van = await VanAsync(c);
                    return async () =>
                    {
                        await PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Transfer, Mar5, main,
                            new List<StockDocumentLineRequest> { new(c.Laptop, 3m) }, DestinationWarehouseId: van));
                        await VanInvoiceAsync(c, van);
                    };
                }
            default: throw new ArgumentOutOfRangeException(nameof(source));
        }
    }

    private sealed record Line(Guid MoveId, Guid ItemId, Guid WarehouseId, string LotNumber, decimal QuantityDelta, string Kind);

    private sealed record Captured(long Id, SyncEventKind Kind, Guid? EpochId, long? Seq, JsonElement Payload)
    {
        public Guid SourceId => Payload.GetProperty("sourceId").GetGuid();
        public string SourceType => Payload.GetProperty("sourceType").GetString()!;
        public List<Line> Lines => Payload.GetProperty("lines").Deserialize<List<Line>>(Web)!;
    }

    private async Task<List<Captured>> OutboxAsync(Guid companyId, long after = 0) =>
        (await Db().SyncOutbox.AsNoTracking().Where(r => r.CompanyId == companyId && r.Id > after).OrderBy(r => r.Id).ToListAsync())
        .Select(r => new Captured(r.Id, r.Kind, r.EpochId, r.Seq, JsonDocument.Parse(r.Payload).RootElement.Clone()))
        .ToList();

    private async Task<long> LastOutboxIdAsync(Guid companyId) =>
        await Db().SyncOutbox.Where(r => r.CompanyId == companyId).MaxAsync(r => (long?)r.Id) ?? 0;

    private async Task<Dictionary<(Guid Move, Guid Warehouse), decimal>> ExpectedAsync(Guid companyId, HashSet<Guid> before)
    {
        var db = Db();
        var moves = await db.StockMoves.AsNoTracking().Where(m => m.CompanyId == companyId).ToListAsync();
        var locations = await db.StockLocations.AsNoTracking().Where(l => l.CompanyId == companyId).ToDictionaryAsync(l => l.Id);
        var expected = new Dictionary<(Guid, Guid), decimal>();
        foreach (var m in moves.Where(m => !before.Contains(m.Id) && m.Kind != StockMoveKind.Revaluation && m.Quantity != 0))
        {
            if (locations[m.FromLocationId] is { IsStock: true, WarehouseId: { } from }) expected[(m.Id, from)] = expected.GetValueOrDefault((m.Id, from)) - m.Quantity;
            if (locations[m.ToLocationId] is { IsStock: true, WarehouseId: { } to }) expected[(m.Id, to)] = expected.GetValueOrDefault((m.Id, to)) + m.Quantity;
        }
        return expected.Where(e => e.Value != 0).ToDictionary(e => e.Key, e => e.Value);
    }

    [Theory]
    [InlineData("Invoice")]
    [InlineData("Bill")]
    [InlineData("SalesReturn")]
    [InlineData("PurchaseReturn")]
    [InlineData("Opening")]
    [InlineData("Transfer")]
    [InlineData("Count")]
    [InlineData("WriteOff")]
    [InlineData("Receipt")]
    [InlineData("Delivery")]
    [InlineData("SiteIssue")]
    [InlineData("PosSale")]
    [InlineData("PosReturn")]
    [InlineData("PosCancel")]
    [InlineData("VanSale")]
    public async Task Capture_EveryMoveSourceProducesEvent(string source)
    {
        var s = await SeedAsync();
        var post = await PrepareAsync(source, s);
        var before = (await Db().StockMoves.AsNoTracking().Where(m => m.CompanyId == s.C.Id).Select(m => m.Id).ToListAsync()).ToHashSet();
        var lastOutbox = await LastOutboxIdAsync(s.C.Id);

        await post();

        var expected = await ExpectedAsync(s.C.Id, before);
        Assert.NotEmpty(expected);
        var events = (await OutboxAsync(s.C.Id, lastOutbox)).Where(e => e.Kind == SyncEventKind.StockPosted).ToList();
        Assert.NotEmpty(events);
        Assert.All(events, e => Assert.Equal((null, null), (e.EpochId, e.Seq)));
        var actual = events.SelectMany(e => e.Lines)
            .GroupBy(l => (l.MoveId, l.WarehouseId))
            .ToDictionary(g => g.Key, g => g.Sum(l => l.QuantityDelta));
        Assert.Equal(expected.OrderBy(e => e.Key.Move).ThenBy(e => e.Key.Warehouse), actual.OrderBy(e => e.Key.MoveId).ThenBy(e => e.Key.WarehouseId));
    }

    [Fact]
    public async Task Capture_TransferWithinHome_TwoLinesNetZero()
    {
        var s = await SeedAsync();
        var last = await LastOutboxIdAsync(s.C.Id);

        var document = await PostDocumentAsync(Home(s.C), new SaveStockDocumentRequest(StockDocumentType.Transfer, Mar5, s.Main,
            new List<StockDocumentLineRequest> { new(s.C.Laptop, 4m) }, DestinationWarehouseId: s.Other));

        var e = Assert.Single(await OutboxAsync(s.C.Id, last));
        Assert.Equal(SyncEventKind.StockPosted, e.Kind);
        Assert.Equal((nameof(StockMoveSource.StockDocument), document.Id), (e.SourceType, e.SourceId));
        Assert.Equal(1, e.Payload.GetProperty("v").GetInt32());
        Assert.Equal(document.Number, e.Payload.GetProperty("reference").GetString());
        Assert.Equal("2026-03-05", e.Payload.GetProperty("date").GetString());
        var lines = e.Lines.OrderBy(l => l.QuantityDelta).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal(lines[0].MoveId, lines[1].MoveId);
        Assert.Equal((s.Main, -4m, "Transfer", ""), (lines[0].WarehouseId, lines[0].QuantityDelta, lines[0].Kind, lines[0].LotNumber));
        Assert.Equal((s.Other, 4m, "Transfer", ""), (lines[1].WarehouseId, lines[1].QuantityDelta, lines[1].Kind, lines[1].LotNumber));
        Assert.Equal(0m, lines.Sum(l => l.QuantityDelta));
    }

    [Fact]
    public async Task Capture_LineInUnhomedWarehouse_Omitted_NoRowWhenNoneLeft()
    {
        var s = await SeedAsync(homeOther: false);
        var c = Home(s.C);
        var last = await LastOutboxIdAsync(s.C.Id);

        await PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Transfer, Mar5, s.Main,
            new List<StockDocumentLineRequest> { new(c.Laptop, 2m) }, DestinationWarehouseId: s.Other));
        var transfer = Assert.Single(await OutboxAsync(s.C.Id, last));
        var line = Assert.Single(transfer.Lines);
        Assert.Equal((s.Main, -2m), (line.WarehouseId, line.QuantityDelta));

        last = transfer.Id;
        await PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Opening, Mar5, s.Other,
            new List<StockDocumentLineRequest> { new(c.Laptop, 1m, 100m) }));
        Assert.Empty(await OutboxAsync(s.C.Id, last));
    }

    [Fact]
    public async Task Capture_OtherCompanyOnPairedPc_NoRowsNoGuard_LinkedCompanyCaptured()
    {
        var s = await SeedAsync();
        var b = await StockReportTestSupport.SeedAsync(Db());
        await BillAsync(b, b.Laptop, Mar1, 10, 118m);
        await HomeAsync(b, b.MainWarehouse);
        var db = Db();
        db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = b.ShopWarehouse, CompanyId = b.Id, HomeId = Guid.NewGuid(), AssignedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var side = ISyncSide.Home(_home, s.C.Id);

        var other = On(b, side);
        await PostDocumentAsync(other, new SaveStockDocumentRequest(StockDocumentType.Opening, Mar5, b.ShopWarehouse,
            new List<StockDocumentLineRequest> { new(b.Laptop, 1m, 100m) }));
        await SaleAsync(other, await OpenTillAsync(other, b.MainWarehouse));
        Assert.Empty(await OutboxAsync(b.Id));

        var linked = On(s.C, side);
        var last = await LastOutboxIdAsync(s.C.Id);
        await SaleAsync(linked, await OpenTillAsync(linked, s.Main));
        var events = await OutboxAsync(s.C.Id, last);
        Assert.Contains(events, e => e.Kind == SyncEventKind.StockPosted);
        Assert.Contains(events, e => e.Kind == SyncEventKind.CouponIssued);
    }

    private static async Task<(Guid Main, Guid Other, Guid Customer)> LocationsAsync(StockCo c, Guid main, Guid other)
    {
        var stock = Stock(c);
        return ((await stock.DocumentLocationAsync(c.Id, main)).Id, (await stock.DocumentLocationAsync(c.Id, other)).Id,
            (await stock.VirtualLocationAsync(c.Id, LocationUsage.Customer)).Id);
    }

    [Fact]
    public async Task Capture_RevaluationAndZeroQuantity_NoLine()
    {
        var s = await SeedAsync();
        var c = Home(s.C);
        var (main, other, _) = await LocationsAsync(c, s.Main, s.Other);
        await c.Db.SaveChangesAsync();
        var last = await LastOutboxIdAsync(c.Id);
        var revaluation = Guid.NewGuid();
        var zero = Guid.NewGuid();
        var mixed = Guid.NewGuid();

        await Stock(c).ApplyAsync(c.Id, Mar5, StockMoveSource.StockDocument, revaluation, "R",
            new[] { new StockService.MoveRequest(c.Laptop, StockMoveKind.Revaluation, main, main, 0m, 10m) });
        await Stock(c).ApplyAsync(c.Id, Mar5, StockMoveSource.StockDocument, zero, "Z",
            new[] { new StockService.MoveRequest(c.Laptop, StockMoveKind.Transfer, main, other, 0m) });
        await Stock(c).ApplyAsync(c.Id, Mar5, StockMoveSource.StockDocument, mixed, "M",
            new[]
            {
                new StockService.MoveRequest(c.Laptop, StockMoveKind.Revaluation, main, main, 0m, 5m),
                new StockService.MoveRequest(c.Laptop, StockMoveKind.Transfer, main, other, 1m),
            });
        await c.Db.SaveChangesAsync();

        var e = Assert.Single(await OutboxAsync(c.Id, last));
        Assert.Equal(mixed, e.SourceId);
        Assert.Equal(2, e.Lines.Count);
        Assert.All(e.Lines, l => Assert.Equal("Transfer", l.Kind));
    }

    [Fact]
    public async Task Capture_LotMove_OneLinePerLot_RemainderKeyedEmpty()
    {
        var s = await SeedAsync();
        var c = Home(s.C);
        var serum = await AddItemAsync(c, 7, "Serum");
        serum.TrackLots = true;
        await c.Db.SaveChangesAsync();
        var (main, other, customer) = await LocationsAsync(c, s.Main, s.Other);
        var receipt = Guid.NewGuid();
        var transfer = Guid.NewGuid();
        var sale = Guid.NewGuid();
        var last = await LastOutboxIdAsync(c.Id);

        await Stock(c).ApplyAsync(c.Id, Mar5, StockMoveSource.Pos, receipt, "IN", new[]
        {
            new StockService.MoveRequest(serum.Id, StockMoveKind.Receipt, customer, main, 3m, 30m, LotNumber: "A", ExpiryDate: new DateOnly(2027, 1, 1)),
            new StockService.MoveRequest(serum.Id, StockMoveKind.Receipt, customer, main, 3m, 30m, LotNumber: "B", ExpiryDate: new DateOnly(2027, 6, 1)),
        });
        await c.Db.SaveChangesAsync();
        await Stock(c).ApplyAsync(c.Id, Mar10, StockMoveSource.Pos, transfer, "TR", new[]
        {
            new StockService.MoveRequest(serum.Id, StockMoveKind.Transfer, main, other, 1m),
        });
        await c.Db.SaveChangesAsync();
        await Stock(c).ApplyAsync(c.Id, Mar15, StockMoveSource.Pos, sale, "OUT", new[]
        {
            new StockService.MoveRequest(serum.Id, StockMoveKind.Issue, main, customer, 7m),
        });
        await c.Db.SaveChangesAsync();

        var events = (await OutboxAsync(c.Id, last)).ToDictionary(e => e.SourceId);
        Assert.Equal(new[] { ("A", 3m), ("B", 3m) },
            events[receipt].Lines.Select(l => (l.LotNumber, l.QuantityDelta)).OrderBy(x => x.LotNumber));
        Assert.Equal(new[] { (s.Main, "A", -1m), (s.Other, "A", 1m) },
            events[transfer].Lines.Select(l => (l.WarehouseId, l.LotNumber, l.QuantityDelta)).OrderBy(x => x.QuantityDelta));
        var issue = events[sale].Lines;
        Assert.Single(issue.Select(l => l.MoveId).Distinct());
        Assert.Equal(new[] { ("", -2m), ("A", -2m), ("B", -3m) },
            issue.Select(l => (l.LotNumber, l.QuantityDelta)).OrderBy(x => x.LotNumber));
        Assert.All(issue, l => Assert.Equal(s.Main, l.WarehouseId));
    }

    [Fact]
    public async Task Capture_NoAuditedEntityInSave_RowStillWritten()
    {
        var s = await SeedAsync();
        var c = Home(s.C);
        var (main, _, customer) = await LocationsAsync(c, s.Main, s.Other);
        await c.Db.SaveChangesAsync();
        var audits = await Db().AuditEntries.CountAsync(a => a.CompanyId == c.Id);
        var last = await LastOutboxIdAsync(c.Id);
        var order = Guid.NewGuid();

        await Stock(c).ApplyAsync(c.Id, Mar5, StockMoveSource.Pos, order, "POS-1",
            new[] { new StockService.MoveRequest(c.Laptop, StockMoveKind.Issue, main, customer, 1m) });
        Assert.DoesNotContain(c.Db.ChangeTracker.Entries(), e => e.State != EntityState.Unchanged
            && Attribute.IsDefined(e.Entity.GetType(), typeof(Pako.Domain.Shared.AuditedAttribute)));
        await c.Db.SaveChangesAsync();

        Assert.Equal(audits, await Db().AuditEntries.CountAsync(a => a.CompanyId == c.Id));
        var e = Assert.Single(await OutboxAsync(c.Id, last));
        Assert.Equal((nameof(StockMoveSource.Pos), order), (e.SourceType, e.SourceId));
        Assert.Equal(-1m, Assert.Single(e.Lines).QuantityDelta);
    }

    [Fact]
    public async Task Capture_RolledBackPosting_NoOutboxRow()
    {
        var s = await SeedAsync();
        var c = Home(s.C);
        var (main, _, customer) = await LocationsAsync(c, s.Main, s.Other);
        await c.Db.SaveChangesAsync();
        var last = await LastOutboxIdAsync(c.Id);

        await using (var transaction = await c.Db.Database.BeginTransactionAsync())
        {
            await Stock(c).ApplyAsync(c.Id, Mar5, StockMoveSource.Pos, Guid.NewGuid(), "POS-1",
                new[] { new StockService.MoveRequest(c.Laptop, StockMoveKind.Issue, main, customer, 1m) });
            await c.Db.SaveChangesAsync();
            Assert.Equal(1, await c.Db.SyncOutbox.CountAsync(r => r.CompanyId == c.Id && r.Id > last));
            await transaction.RollbackAsync();
        }

        Assert.Empty(await OutboxAsync(c.Id, last));
    }

    [Fact]
    public async Task Capture_FailedSave_RowsDiscarded_RetryWritesOnce()
    {
        var s = await SeedAsync();
        var c = Home(s.C);
        var (main, _, customer) = await LocationsAsync(c, s.Main, s.Other);
        await c.Db.SaveChangesAsync();
        var last = await LastOutboxIdAsync(c.Id);

        await Stock(c).ApplyAsync(c.Id, Mar5, StockMoveSource.Pos, Guid.NewGuid(), "POS-1",
            new[] { new StockService.MoveRequest(c.Laptop, StockMoveKind.Issue, main, customer, 1m) });
        var duplicate = new WarehouseHome { WarehouseId = s.Main, CompanyId = c.Id, HomeId = _home, AssignedAt = DateTimeOffset.UtcNow };
        c.Db.WarehouseHomes.Add(duplicate);
        await Assert.ThrowsAsync<DbUpdateException>(() => c.Db.SaveChangesAsync());
        Assert.Empty(c.Db.ChangeTracker.Entries<SyncOutboxRow>());

        c.Db.Entry(duplicate).State = EntityState.Detached;
        await c.Db.SaveChangesAsync();

        Assert.Single(await OutboxAsync(c.Id, last));
    }

    [Theory]
    [InlineData("Sync")]
    [InlineData("Async")]
    [InlineData("AuditedSync")]
    [InlineData("AuditedAsync")]
    public async Task Capture_SignalThrows_SaveStillSucceeds_RowsPersisted_NoException(string mode)
    {
        var s = await SeedAsync();
        var signal = new ThrowingSignal();
        var c = Home(s.C, signal);
        var (main, _, customer) = await LocationsAsync(c, s.Main, s.Other);
        await c.Db.SaveChangesAsync();
        var last = await LastOutboxIdAsync(c.Id);
        var order = Guid.NewGuid();
        var partner = Guid.NewGuid();

        await Stock(c).ApplyAsync(c.Id, Mar5, StockMoveSource.Pos, order, "POS-1",
            new[] { new StockService.MoveRequest(c.Laptop, StockMoveKind.Issue, main, customer, 1m) });
        if (mode.StartsWith("Audited")) c.Db.Partners.Add(new Partner { Id = partner, CompanyId = c.Id, Name = "Audited", IsCustomer = true });
        if (mode.EndsWith("Async")) await c.Db.SaveChangesAsync();
        else c.Db.SaveChanges();

        Assert.Equal(1, signal.Calls);
        Assert.Empty(c.Db.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged));
        var e = Assert.Single(await OutboxAsync(c.Id, last));
        Assert.Equal(order, e.SourceId);
        Assert.Equal(1, await Db().StockMoves.CountAsync(m => m.SourceId == order));
        if (mode.StartsWith("Audited"))
        {
            Assert.True(await Db().Partners.AnyAsync(p => p.Id == partner));
            Assert.True(await Db().AuditEntries.AnyAsync(a => a.CompanyId == c.Id && a.EntityId == partner.ToString()));
        }
    }

    [Fact]
    public async Task Capture_BackdatedReplay_NoNewEvent_ForRewrittenMoves()
    {
        var s = await SeedAsync();
        var c = Home(s.C);
        var invoice = await InvoiceAsync(c, c.Laptop, Mar15, 1, 236m);
        var invoiceMove = await Db().StockMoves.AsNoTracking().SingleAsync(m => m.SourceId == invoice.Id);
        var last = await LastOutboxIdAsync(c.Id);

        var bill = await BillAsync(Home(s.C), c.Laptop, Mar5, 5, 236m);

        var replayed = await Db().StockMoves.AsNoTracking().SingleAsync(m => m.Id == invoiceMove.Id);
        Assert.NotEqual(invoiceMove.QtyAfter, replayed.QtyAfter);
        var billMoves = await Db().StockMoves.AsNoTracking().Where(m => m.SourceId == bill.Id).Select(m => m.Id).ToListAsync();
        var e = Assert.Single(await OutboxAsync(c.Id, last));
        Assert.Equal(bill.Id, e.SourceId);
        Assert.All(e.Lines, l => Assert.Contains(l.MoveId, billMoves));
        Assert.DoesNotContain(e.Lines, l => l.MoveId == invoiceMove.Id);
    }

    [Fact]
    public async Task Capture_CouponIssuedAndStatusChange()
    {
        var s = await SeedAsync();
        var c = Home(s.C);
        var till = await OpenTillAsync(c, s.Main);
        var last = await LastOutboxIdAsync(c.Id);

        var sale = await SaleAsync(c, till);

        var events = await OutboxAsync(c.Id, last);
        var issued = Assert.Single(events, e => e.Kind == SyncEventKind.CouponIssued).Payload;
        var document = await Db().FiscalDocuments.AsNoTracking().SingleAsync(d => d.OrderId == sale.Id);
        var register = await Db().PosRegisters.AsNoTracking().SingleAsync(r => r.Id == till.RegisterId);
        var store = await Db().PosStores.AsNoTracking().SingleAsync(st => st.Id == register.StoreId);
        Assert.Equal(1, issued.GetProperty("v").GetInt32());
        Assert.Equal(till.RegisterId, issued.GetProperty("registerId").GetGuid());
        Assert.Equal(store.FiscalBranchNumber, issued.GetProperty("branchNumber").GetInt32());
        Assert.Equal(register.FiscalPosNumber, issued.GetProperty("posNumber").GetInt32());
        Assert.Equal(document.CouponId, issued.GetProperty("couponId").GetInt64());
        Assert.Equal(document.DailyNumber, issued.GetProperty("dailyNumber").GetInt32());
        Assert.Equal(document.Type.ToString(), issued.GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, issued.GetProperty("referenceCouponId").ValueKind);
        Assert.Equal(document.VerificationNo, issued.GetProperty("verificationNo").GetString());
        Assert.Equal(new DateTimeOffset(DateTime.SpecifyKind(document.IssuedAt, DateTimeKind.Utc)), issued.GetProperty("issuedAt").GetDateTimeOffset());
        Assert.Equal(document.PosCouponDetails, issued.GetProperty("posCouponDetails").GetString());
        Assert.Equal(document.Signature, issued.GetProperty("signature").GetString());
        Assert.Equal(document.QrCode, issued.GetProperty("qrCode").GetString());
        Assert.Equal(document.AtkStatus.ToString(), issued.GetProperty("atkStatus").GetString());

        last = events.Max(e => e.Id);
        var db = Db(ISyncSide.Home(_home));
        var tracked = await db.FiscalDocuments.SingleAsync(d => d.Id == document.Id);
        tracked.NextRetryAt = DateTime.UtcNow.AddHours(1);
        await db.SaveChangesAsync();
        Assert.Empty(await OutboxAsync(c.Id, last));

        tracked.AtkStatus = AtkStatus.Accepted;
        tracked.AtkTransactionNo = 9001;
        tracked.AtkError = null;
        tracked.SentAt = new DateTime(2026, 10, 31, 10, 5, 0, DateTimeKind.Utc);
        await db.SaveChangesAsync();

        var status = Assert.Single(await OutboxAsync(c.Id, last));
        Assert.Equal(SyncEventKind.CouponStatus, status.Kind);
        Assert.Equal(till.RegisterId, status.Payload.GetProperty("registerId").GetGuid());
        Assert.Equal(document.CouponId, status.Payload.GetProperty("couponId").GetInt64());
        Assert.Equal("Accepted", status.Payload.GetProperty("atkStatus").GetString());
        Assert.Equal(9001UL, status.Payload.GetProperty("atkTransactionNo").GetUInt64());
        Assert.Equal(new DateTimeOffset(2026, 10, 31, 10, 5, 0, TimeSpan.Zero), status.Payload.GetProperty("sentAt").GetDateTimeOffset());
    }

    [Theory]
    [InlineData("Off")]
    [InlineData("Cloud")]
    public async Task Capture_SideOff_NoRows(string side)
    {
        var s = await SeedAsync(homeOther: false);
        var c = On(s.C, side == "Off" ? ISyncSide.Off : ISyncSide.Cloud);
        var target = side == "Off" ? s.Main : s.Other;

        await PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Opening, Mar5, target,
            new List<StockDocumentLineRequest> { new(c.Laptop, 1m, 100m) }));
        var till = await OpenTillAsync(c, target);
        await SaleAsync(c, till);

        Assert.Empty(await OutboxAsync(c.Id));
    }

    [Fact]
    public async Task Capture_PayloadHasNoCostFields()
    {
        var s = await SeedAsync();
        var c = Home(s.C);
        var till = await OpenTillAsync(c, s.Main);
        await BillAsync(c, c.Laptop, Mar5, 2, 118m);
        await SaleAsync(c, till);

        var events = await OutboxAsync(c.Id);
        Assert.Contains(events, e => e.Kind == SyncEventKind.StockPosted);
        foreach (var e in events.Where(e => e.Kind == SyncEventKind.StockPosted))
        {
            Assert.Equal(new[] { "date", "lines", "reference", "sourceId", "sourceType", "v" },
                e.Payload.EnumerateObject().Select(p => p.Name).Order());
            foreach (var line in e.Payload.GetProperty("lines").EnumerateArray())
            {
                Assert.Equal(new[] { "itemId", "kind", "lotNumber", "moveId", "quantityDelta", "warehouseId" },
                    line.EnumerateObject().Select(p => p.Name).Order());
            }
        }
        foreach (var e in events)
        {
            var text = e.Payload.GetRawText();
            Assert.DoesNotContain("cost", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\"value", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("PrivateKey", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Capture_Signal_NotifiedAfterSave()
    {
        var s = await SeedAsync();
        var signal = new CountingSignal();
        var c = Home(s.C, signal);

        c.Db.Partners.Add(new Partner { Id = Guid.NewGuid(), CompanyId = c.Id, Name = "Other", IsCustomer = true });
        await c.Db.SaveChangesAsync();
        Assert.Equal(0, signal.Count);

        await PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Opening, Mar5, s.Main,
            new List<StockDocumentLineRequest> { new(c.Laptop, 1m, 100m) }));

        Assert.True(signal.Count >= 1);
        Assert.NotEmpty(await OutboxAsync(c.Id));

        var off = new CountingSignal();
        await PostDocumentAsync(On(s.C, ISyncSide.Off, off), new SaveStockDocumentRequest(StockDocumentType.Opening, Mar5, s.Main,
            new List<StockDocumentLineRequest> { new(c.Laptop, 1m, 100m) }));
        Assert.Equal(0, off.Count);
    }
}
