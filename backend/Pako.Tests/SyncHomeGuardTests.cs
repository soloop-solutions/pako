using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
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

public sealed class SyncHomeGuardTests : IAsyncLifetime
{
    private readonly List<PakoDbContext> _contexts = new();
    private string _connectionString = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var db in _contexts) await db.DisposeAsync();
    }

    private PakoDbContext Db(ISyncSide? side = null)
    {
        var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_connectionString).Options, null, side);
        _contexts.Add(db);
        return db;
    }

    private async Task<(StockCo C, Guid Main, Guid Other)> SeedAsync()
    {
        var db = await PostgresTestDatabase.CreateAsync();
        _contexts.Add(db);
        _connectionString = db.Database.GetConnectionString()!;
        var c = await StockReportTestSupport.SeedAsync(db);
        var main = (await Stock(c).DefaultWarehouseAsync(c.Id)).Id;
        await db.SaveChangesAsync();
        var other = main == c.MainWarehouse ? c.ShopWarehouse : c.MainWarehouse;
        await BillAsync(c, c.Laptop, Mar1, 10, 118m);
        return (c, main, other);
    }

    private StockCo On(StockCo c, ISyncSide side) => new()
    {
        Db = Db(side), Id = c.Id, UserId = c.UserId, Customer = c.Customer, Vendor = c.Vendor, S18 = c.S18, B18 = c.B18,
        Laptop = c.Laptop, MainWarehouse = c.MainWarehouse, ShopWarehouse = c.ShopWarehouse,
    };

    private static async Task HomeAsync(StockCo c, Guid warehouseId, Guid homeId)
    {
        c.Db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = warehouseId, CompanyId = c.Id, HomeId = homeId, AssignedAt = DateTimeOffset.UtcNow });
        await c.Db.SaveChangesAsync();
    }

    private async Task<(int Moves, int Entries, int Documents, int Orders, int Invoices, int Bills)> CountsAsync(Guid companyId)
    {
        var db = Db();
        return (
            await db.StockMoves.CountAsync(m => m.CompanyId == companyId),
            await db.JournalEntries.CountAsync(e => e.CompanyId == companyId),
            await db.StockDocuments.CountAsync(d => d.CompanyId == companyId && d.State == StockDocumentState.Posted),
            await db.PosOrders.CountAsync(o => o.CompanyId == companyId),
            await db.Invoices.CountAsync(i => i.CompanyId == companyId && i.State != Pako.Domain.Invoicing.InvoiceState.Draft),
            await db.Bills.CountAsync(b => b.CompanyId == companyId && b.State != Pako.Domain.Bills.BillState.Draft));
    }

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

    private static PosController Pos(StockCo c)
    {
        var l = new NullStringLocalizer<ErrorMessages>();
        return As(new PosController(c.Db, new PosService(c.Db, new StockService(c.Db, l), l,
                new AtkFiscalClient(new HttpClient(new OfflineAtk()) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) }), NullLogger<PosService>.Instance,
                new Pako.Api.Services.Fiscal.AtkOptions { ApplicationId = 77 }, Keys,
                new Pako.Api.Services.Sef.InProcessSefGateway(new Sef.Fiscal.Xk.Issuing.CouponIssuer(new Pako.Api.Services.Fiscal.EfFiscalNumbering(c.Db), SignatureEncoding.Der)),
                new FixedClock(new DateTime(2026, 10, 31, 12, 0, 0, DateTimeKind.Utc))),
            new PriceListService(c.Db, new StockService(c.Db, l), new NumberSeriesService(c.Db), l),
            l, CompanyAccessContext.Unrestricted(), new PosOperatorService(c.Db, Protection, l)), c.UserId);
    }

    private static async Task PosSaleAsync(StockCo c, Guid warehouseId)
    {
        var store = (StoreResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).CreateStore(c.Id,
            new SaveStoreRequest("PR1", "Prishtina 1", "Rr. Agim Ramadani", 1, "Prishtinë", warehouseId))).Result).Value!;
        var register = (RegisterResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).CreateRegister(c.Id,
            new SaveRegisterRequest(store.Id, "K1", "Arka 1", RegisterProfile.Retail, FiscalMode.Training, 1, c.Account("100100")))).Result).Value!;
        var session = (SessionSummaryResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).OpenSession(c.Id, register.Id, new OpenSessionRequest(50m))).Result).Value!;
        var cash = (await c.Db.PaymentMethods.AsNoTracking().FirstAsync(m => m.CompanyId == c.Id && m.Kind == PaymentMethodKind.Cash)).Id;
        await Pos(c).SubmitOrder(c.Id, new PosOrderRequest(Guid.NewGuid(), session.Id, PosOrderKind.Sale, new DateTime(2026, 10, 31, 10, 0, 0, DateTimeKind.Utc),
            new List<PosOrderLineRequest> { new(c.Laptop, "Laptop", 1m, 236m, null) }, new List<PosPaymentRequest> { new(cash, 236m) }));
    }

    private static async Task SiteIssueAsync(StockCo c, Guid warehouseId)
    {
        var works = new Item
        {
            Id = Guid.NewGuid(), CompanyId = c.Id, Code = 50, Name = "Punë", Unit = "copë", Type = ItemType.Service, DefaultTaxDefinitionId = c.S18,
        };
        c.Db.Items.Add(works);
        await c.Db.SaveChangesAsync();
        var site = (SiteResponse)Assert.IsAssignableFrom<ObjectResult>((await As(new ConstructionController(c.Db, new NullStringLocalizer<ErrorMessages>(), Tax), c.UserId)
            .CreateSite(c.Id, new SaveSiteRequest("Kantieri", c.Customer, 1000m, 0m, works.Id,
                new List<CostCodeRequest> { new("MAT", "Materiale", 1000m) }, new List<BoqLineRequest>(), "KANT-1"))).Result).Value!;
        await PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.SiteIssue, Mar5, warehouseId,
            new List<StockDocumentLineRequest> { new(c.Laptop, 1m, CostCodeId: site.CostCodes[0].Id) }, SiteId: site.Id));
    }

    private static Task PostAsync(string source, StockCo c, Guid main, Guid other) => source switch
    {
        "Invoice" => InvoiceAsync(c, c.Laptop, Mar5, 1, 236m),
        "Bill" => BillAsync(c, c.Laptop, Mar5, 1, 118m),
        "Opening" => PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Opening, Mar5, main,
            new List<StockDocumentLineRequest> { new(c.Laptop, 1m, 100m) })),
        "Transfer" => PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Transfer, Mar5, main,
            new List<StockDocumentLineRequest> { new(c.Laptop, 1m) }, DestinationWarehouseId: other)),
        "Count" => PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Count, Mar5, main,
            new List<StockDocumentLineRequest> { new(c.Laptop, 15m) })),
        "WriteOff" => PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.WriteOff, Mar20, main,
            new List<StockDocumentLineRequest> { new(c.Laptop, 1m) }, Reason: WriteOffReason.Expired, AtkNoticeDate: Mar1)),
        "Receipt" => PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Receipt, Mar5, main,
            new List<StockDocumentLineRequest> { new(c.Laptop, 1m, 100m) }, PartnerId: c.Vendor)),
        "Delivery" => PostDocumentAsync(c, new SaveStockDocumentRequest(StockDocumentType.Delivery, Mar5, main,
            new List<StockDocumentLineRequest> { new(c.Laptop, 1m) }, PartnerId: c.Customer)),
        "SiteIssue" => SiteIssueAsync(c, main),
        "Pos" => PosSaleAsync(c, main),
        _ => throw new ArgumentOutOfRangeException(nameof(source)),
    };

    [Theory]
    [InlineData("Invoice")]
    [InlineData("Bill")]
    [InlineData("Opening")]
    [InlineData("Transfer")]
    [InlineData("Count")]
    [InlineData("WriteOff")]
    [InlineData("Receipt")]
    [InlineData("Delivery")]
    [InlineData("SiteIssue")]
    [InlineData("Pos")]
    public async Task Guard_CloudPostingIntoHomedWarehouse_Refused_NothingSaved(string source)
    {
        var (c, main, other) = await SeedAsync();
        if (source != "Transfer") await HomeAsync(c, main, Guid.NewGuid());
        await HomeAsync(c, other, Guid.NewGuid());
        var before = await CountsAsync(c.Id);

        await Assert.ThrowsAsync<HomeGuardException>(() => PostAsync(source, On(c, ISyncSide.Cloud), main, other));

        Assert.Equal(before, await CountsAsync(c.Id));
    }

    [Fact]
    public async Task Guard_CloudHomedWarehouse_PostsAsToday()
    {
        var (c, main, other) = await SeedAsync();
        await HomeAsync(c, other, Guid.NewGuid());
        var before = await CountsAsync(c.Id);
        var cloud = On(c, ISyncSide.Cloud);

        await PostAsync("Opening", cloud, main, other);
        await PostAsync("Invoice", cloud, main, other);

        Assert.Equal(before.Moves + 2, (await CountsAsync(c.Id)).Moves);
    }

    [Fact]
    public async Task Guard_DesktopPostingIntoOtherHome_Refused()
    {
        var (c, main, other) = await SeedAsync();
        var own = Guid.NewGuid();
        await HomeAsync(c, main, Guid.NewGuid());
        await HomeAsync(c, other, own);
        var before = await CountsAsync(c.Id);

        await PostAsync("Opening", On(c, ISyncSide.Home(own)), other, main);
        await Assert.ThrowsAsync<HomeGuardException>(() => PostAsync("Opening", On(c, ISyncSide.Home(own)), main, other));

        Assert.Equal(before.Moves + 1, (await CountsAsync(c.Id)).Moves);
    }

    private sealed class RecordingGateway(Pako.Api.Services.Sef.ISefGateway inner) : Pako.Api.Services.Sef.ISefGateway
    {
        public int Calls;
        public bool HoldsKeysLocally => inner.HoldsKeysLocally;

        public Task<Sef.Fiscal.Xk.Issuing.IssuedCoupon> IssueAsync(Pako.Api.Services.Sef.SefIssue issue, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return inner.IssueAsync(issue, ct);
        }
    }

    private static PosController Pos(StockCo c, Pako.Api.Services.Sef.ISefGateway gateway)
    {
        var l = new NullStringLocalizer<ErrorMessages>();
        return As(new PosController(c.Db, new PosService(c.Db, new StockService(c.Db, l), l,
                new AtkFiscalClient(new HttpClient(new OfflineAtk()) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) }), NullLogger<PosService>.Instance,
                new Pako.Api.Services.Fiscal.AtkOptions { ApplicationId = 77 }, Keys, gateway,
                new FixedClock(new DateTime(2026, 10, 31, 12, 0, 0, DateTimeKind.Utc))),
            new PriceListService(c.Db, new StockService(c.Db, l), new NumberSeriesService(c.Db), l),
            l, CompanyAccessContext.Unrestricted(), new PosOperatorService(c.Db, Protection, l)), c.UserId);
    }

    private static RecordingGateway Recording(StockCo c) =>
        new(new Pako.Api.Services.Sef.InProcessSefGateway(new Sef.Fiscal.Xk.Issuing.CouponIssuer(new Pako.Api.Services.Fiscal.EfFiscalNumbering(c.Db), SignatureEncoding.Der)));

    private async Task<(Guid SessionId, Guid Cash)> TillAsync(StockCo c, Guid warehouseId)
    {
        var store = (StoreResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).CreateStore(c.Id,
            new SaveStoreRequest("PR1", "Prishtina 1", "Rr. Agim Ramadani", 1, "Prishtinë", warehouseId))).Result).Value!;
        var register = (RegisterResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).CreateRegister(c.Id,
            new SaveRegisterRequest(store.Id, "K1", "Arka 1", RegisterProfile.Retail, FiscalMode.Training, 1, c.Account("100100")))).Result).Value!;
        var session = (SessionSummaryResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).OpenSession(c.Id, register.Id, new OpenSessionRequest(50m))).Result).Value!;
        var cash = (await c.Db.PaymentMethods.AsNoTracking().FirstAsync(m => m.CompanyId == c.Id && m.Kind == PaymentMethodKind.Cash)).Id;
        return (session.Id, cash);
    }

    private static PosOrderRequest Sale(Guid sessionId, Guid cash, Guid itemId) =>
        new(Guid.NewGuid(), sessionId, PosOrderKind.Sale, new DateTime(2026, 10, 31, 10, 0, 0, DateTimeKind.Utc),
            new List<PosOrderLineRequest> { new(itemId, "Laptop", 1m, 236m, null) }, new List<PosPaymentRequest> { new(cash, 236m) });

    [Fact]
    public async Task PosSale_WarehouseHomedElsewhere_RefusedBeforeSigning()
    {
        var (c, main, _) = await SeedAsync();
        var own = Guid.NewGuid();
        var till = await TillAsync(c, main);
        await HomeAsync(c, main, Guid.NewGuid());
        var before = await CountsAsync(c.Id);
        var home = On(c, ISyncSide.Home(own));
        var gateway = Recording(home);

        await Assert.ThrowsAsync<HomeGuardException>(() => Pos(home, gateway).SubmitOrder(c.Id, Sale(till.SessionId, till.Cash, c.Laptop)));

        Assert.Equal(0, gateway.Calls);
        Assert.Equal(before, await CountsAsync(c.Id));
        Assert.Equal(0, await Db().FiscalDocuments.CountAsync(d => d.CompanyId == c.Id));
    }

    [Fact]
    public async Task PosSale_WarehouseHomedHere_SignsAndSaves()
    {
        var (c, main, _) = await SeedAsync();
        var own = Guid.NewGuid();
        var till = await TillAsync(c, main);
        await HomeAsync(c, main, own);
        var home = On(c, ISyncSide.Home(own));
        var gateway = Recording(home);

        var result = await Pos(home, gateway).SubmitOrder(c.Id, Sale(till.SessionId, till.Cash, c.Laptop));

        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        Assert.Equal(1, gateway.Calls);
        Assert.Equal(1, await Db().PosOrders.CountAsync(o => o.CompanyId == c.Id));
        Assert.Equal(1, await Db().FiscalDocuments.CountAsync(d => d.CompanyId == c.Id));
    }

    [Fact]
    public async Task Guard_Off_NoChange()
    {
        var (c, main, other) = await SeedAsync();
        await HomeAsync(c, main, Guid.NewGuid());
        await HomeAsync(c, other, Guid.NewGuid());
        var before = await CountsAsync(c.Id);
        var off = On(c, ISyncSide.Off);

        await PostAsync("Opening", off, main, other);
        await PostAsync("Transfer", off, main, other);
        await PostAsync("Invoice", off, main, other);

        Assert.Equal(before.Moves + 3, (await CountsAsync(c.Id)).Moves);
    }

    private WebApplicationFactory<Program> Host(bool cloud) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", _connectionString);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("Platform:AllowSelfRegistration", "true");
            b.UseSetting("BackgroundJobs:Enabled", "false");
            b.UseSetting("Sync:CloudEnabled", cloud ? "true" : "false");
        });

    private async Task<WebApplicationFactory<Program>> HostAsync(bool cloud)
    {
        var db = await PostgresTestDatabase.CreateAsync();
        _connectionString = db.Database.GetConnectionString()!;
        await db.DisposeAsync();
        return Host(cloud);
    }

    private static async Task<(HttpClient Client, Guid CompanyId)> OwnerWithCompanyAsync(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        var registered = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest($"owner-{Guid.NewGuid():N}@example.com", "Passw0rd!x"));
        registered.EnsureSuccessStatusCode();
        var auth = (await registered.Content.ReadFromJsonAsync<AuthResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        var created = await client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Sync Co"));
        created.EnsureSuccessStatusCode();
        return (client, (await created.Content.ReadFromJsonAsync<CompanyResponse>())!.Id);
    }

    private static async Task<Guid> HomeIdAsync(HttpClient owner, Guid companyId)
    {
        var response = await owner.PostAsJsonAsync($"/api/companies/{companyId}/sync/homes", new CreateHomeRequest("Prizren store"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<HomeResponse>())!.Id;
    }

    private static async Task<Guid> WarehouseAsync(HttpClient owner, Guid companyId, string code)
    {
        var response = await owner.PostAsJsonAsync($"/api/companies/{companyId}/inventory/warehouses", new SaveWarehouseRequest(code, code, null));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<WarehouseResponse>())!.Id;
    }

    private async Task<Guid> ItemAsync(Guid companyId)
    {
        var db = Db();
        var item = new Item { Id = Guid.NewGuid(), CompanyId = companyId, Code = 1, Name = "Laptop", Unit = "pc", Type = ItemType.Goods, TrackInventory = true };
        db.Items.Add(item);
        await db.SaveChangesAsync();
        return item.Id;
    }

    private static async Task<HttpResponseMessage> OpeningAsync(HttpClient owner, Guid companyId, Guid warehouseId, Guid itemId)
    {
        var created = await owner.PostAsJsonAsync($"/api/companies/{companyId}/stock-documents",
            new SaveStockDocumentRequest(StockDocumentType.Opening, new DateOnly(2026, 12, 1), warehouseId,
                new List<StockDocumentLineRequest> { new(itemId, 3m, 10m) }));
        created.EnsureSuccessStatusCode();
        var document = (await created.Content.ReadFromJsonAsync<StockDocumentResponse>())!;
        return await owner.PostAsync($"/api/companies/{companyId}/stock-documents/{document.Id}/post", null);
    }

    private static Task<HttpResponseMessage> AssignAsync(HttpClient owner, Guid companyId, Guid warehouseId, Guid? homeId) =>
        owner.PutAsJsonAsync($"/api/companies/{companyId}/sync/warehouse-homes/{warehouseId}", new WarehouseHomeRequest(homeId));

    private static async Task<string?> CodeOf(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    [Fact]
    public async Task AssignHome_WarehouseWithCloudMoves_409()
    {
        using var host = await HostAsync(cloud: true);
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var homeId = await HomeIdAsync(owner, companyId);
        var warehouse = await WarehouseAsync(owner, companyId, "W1");
        var item = await ItemAsync(companyId);
        Assert.Equal(HttpStatusCode.OK, (await OpeningAsync(owner, companyId, warehouse, item)).StatusCode);

        var response = await AssignAsync(owner, companyId, warehouse, homeId);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("WarehouseHasCloudStock", await CodeOf(response));
        Assert.False(await Db().WarehouseHomes.AnyAsync(w => w.WarehouseId == warehouse));
    }

    [Fact]
    public async Task AssignHome_EmptyWarehouse_PostingThere409_UnassignClears()
    {
        using var host = await HostAsync(cloud: true);
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var homeId = await HomeIdAsync(owner, companyId);
        var warehouse = await WarehouseAsync(owner, companyId, "W1");
        var item = await ItemAsync(companyId);

        Assert.Equal(HttpStatusCode.NoContent, (await AssignAsync(owner, companyId, warehouse, homeId)).StatusCode);
        Assert.Equal(homeId, (await Db().WarehouseHomes.SingleAsync(w => w.WarehouseId == warehouse)).HomeId);

        var refused = await OpeningAsync(owner, companyId, warehouse, item);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("WarehouseHomedElsewhere", await CodeOf(refused));
        Assert.False(await Db().StockMoves.AnyAsync(m => m.CompanyId == companyId));

        Assert.Equal(HttpStatusCode.NoContent, (await AssignAsync(owner, companyId, warehouse, null)).StatusCode);
        Assert.False(await Db().WarehouseHomes.AnyAsync(w => w.WarehouseId == warehouse));
    }

    [Fact]
    public async Task WarehouseHomes_ListsAssignments_CompanyScoped_InventoryApprove()
    {
        using var host = await HostAsync(cloud: true);
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var homeId = await HomeIdAsync(owner, companyId);
        var homed = await WarehouseAsync(owner, companyId, "W1");
        await WarehouseAsync(owner, companyId, "W2");
        Assert.Equal(HttpStatusCode.NoContent, (await AssignAsync(owner, companyId, homed, homeId)).StatusCode);
        var (other, otherCompanyId) = await OwnerWithCompanyAsync(host);

        var list = (await owner.GetFromJsonAsync<List<WarehouseHomeResponse>>($"/api/companies/{companyId}/sync/warehouse-homes"))!;
        var otherList = (await other.GetFromJsonAsync<List<WarehouseHomeResponse>>($"/api/companies/{otherCompanyId}/sync/warehouse-homes"))!;

        Assert.Equal(new WarehouseHomeResponse(homed, homeId), Assert.Single(list));
        Assert.Empty(otherList);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync($"/api/companies/{companyId}/sync/warehouse-homes")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AssignAsync(other, companyId, homed, null)).StatusCode);
    }

    [Fact]
    public void WarehouseHome_Routes_UseInventoryApprove()
    {
        foreach (var name in new[] { nameof(SyncAdminController.WarehouseHome), nameof(SyncAdminController.WarehouseHomes) })
        {
            var attribute = typeof(SyncAdminController).GetMethod(name)!
                .GetCustomAttributes(typeof(RequireCompanyAccessAttribute), false).Cast<RequireCompanyAccessAttribute>().Single();
            Assert.Equal(new object[] { false, false, Pako.Domain.Hr.AccessModule.Inventory, true }, attribute.Arguments);
        }
    }

    [Fact]
    public async Task AssignHome_SideNotCloud_409()
    {
        using var host = await HostAsync(cloud: false);
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var homeId = await HomeIdAsync(owner, companyId);
        var warehouse = await WarehouseAsync(owner, companyId, "W1");

        var response = await AssignAsync(owner, companyId, warehouse, homeId);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("SyncNotEnabledHere", await CodeOf(response));
        Assert.False(await Db().WarehouseHomes.AnyAsync(w => w.WarehouseId == warehouse));
    }

    [Fact]
    public async Task AssignHome_UnknownHome_400()
    {
        using var host = await HostAsync(cloud: true);
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var warehouse = await WarehouseAsync(owner, companyId, "W1");
        var (other, otherCompanyId) = await OwnerWithCompanyAsync(host);
        var foreignHome = await HomeIdAsync(other, otherCompanyId);

        var unknown = await AssignAsync(owner, companyId, warehouse, Guid.NewGuid());
        var foreign = await AssignAsync(owner, companyId, warehouse, foreignHome);

        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("SyncHomeUnknown", await CodeOf(unknown));
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
        Assert.False(await Db().WarehouseHomes.AnyAsync(w => w.WarehouseId == warehouse));
    }
}
