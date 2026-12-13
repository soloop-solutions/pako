using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Domain.Companies;
using Pako.Domain.Hr;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Tests;

public sealed class SyncNetworkStockTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private string _connectionString = null!;
    private WebApplicationFactory<Program> _host = null!;
    private HttpClient _owner = null!;
    private Guid _company;
    private Guid _homeA;
    private Guid _homeB;
    private Guid _whA;
    private Guid _whB;
    private Guid _whCloud;
    private Guid _item1;
    private Guid _item2;
    private readonly DateTimeOffset _appliedA = new(2026, 12, 9, 7, 0, 0, TimeSpan.Zero);
    private readonly DateTimeOffset _appliedB = new(2026, 12, 9, 6, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync()
    {
        await using (var db = await PostgresTestDatabase.CreateAsync())
        {
            _connectionString = db.Database.GetConnectionString()!;
        }

        _host = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", _connectionString);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("Platform:AllowSelfRegistration", "true");
            b.UseSetting("BackgroundJobs:Enabled", "false");
        });

        (_owner, _company) = await OwnerCompanyAsync();
        _homeA = await HomeAsync(_company, "A", _appliedA);
        _homeB = await HomeAsync(_company, "B", _appliedB);
        _whA = await WarehouseAsync(_company, "WA", _homeA);
        _whB = await WarehouseAsync(_company, "WB", _homeB);
        _whCloud = await WarehouseAsync(_company, "WC", null);
        _item1 = await ItemAsync(_company, 1001, "Coffee");
        _item2 = await ItemAsync(_company, 1002, "Sugar");
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private PakoDbContext Db() => new(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_connectionString).Options);

    private async Task<(HttpClient Client, Guid CompanyId)> OwnerCompanyAsync()
    {
        var client = _host.CreateClient();
        var registered = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest($"owner-{Guid.NewGuid():N}@example.com", "Passw0rd!x"));
        registered.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await registered.Content.ReadFromJsonAsync<AuthResponse>())!.Token);
        var created = await client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Stock Co"));
        created.EnsureSuccessStatusCode();
        return (client, (await created.Content.ReadFromJsonAsync<CompanyResponse>(Web))!.Id);
    }

    private async Task<Guid> HomeAsync(Guid companyId, string name, DateTimeOffset? appliedAt)
    {
        await using var db = Db();
        var home = new SyncHome { Id = Guid.NewGuid(), CompanyId = companyId, Name = name, CreatedAt = DateTimeOffset.UtcNow, LastAppliedAt = appliedAt };
        db.SyncHomes.Add(home);
        await db.SaveChangesAsync();
        return home.Id;
    }

    private async Task<Guid> WarehouseAsync(Guid companyId, string code, Guid? homeId)
    {
        await using var db = Db();
        var warehouse = new Warehouse { Id = Guid.NewGuid(), CompanyId = companyId, Code = code, Name = code + " store" };
        db.Warehouses.Add(warehouse);
        db.StockLocations.Add(new StockLocation { Id = Guid.NewGuid(), CompanyId = companyId, WarehouseId = warehouse.Id, Name = code, Usage = LocationUsage.Internal });
        await db.SaveChangesAsync();
        if (homeId is { } home)
        {
            db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = warehouse.Id, CompanyId = companyId, HomeId = home, AssignedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        return warehouse.Id;
    }

    private async Task<Guid> ItemAsync(Guid companyId, int code, string name)
    {
        await using var db = Db();
        var item = new Item { Id = Guid.NewGuid(), CompanyId = companyId, Code = code, Name = name, Unit = "pc", TrackInventory = true };
        db.Items.Add(item);
        await db.SaveChangesAsync();
        return item.Id;
    }

    private async Task CloudBalanceAsync(Guid companyId, Guid warehouseId, Guid itemId, decimal quantity)
    {
        await using var db = Db();
        var location = await db.StockLocations.SingleAsync(l => l.WarehouseId == warehouseId);
        db.StockBalances.Add(new StockBalance { CompanyId = companyId, ItemId = itemId, LocationId = location.Id, Quantity = quantity });
        await db.SaveChangesAsync();
    }

    private async Task MirrorAsync(Guid companyId, Guid homeId, Guid warehouseId, Guid itemId, string lotKey, decimal quantity)
    {
        await using var db = Db();
        db.MirrorStockBalances.Add(new MirrorStockBalance
        {
            CompanyId = companyId, HomeId = homeId, WarehouseId = warehouseId, ItemId = itemId, LotKey = lotKey, Quantity = quantity, UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private async Task ShippedTransferAsync(Guid source, Guid destination, params (Guid Item, decimal Shipped, decimal Received)[] lines)
    {
        await using var db = Db();
        db.HomeTransfers.Add(new HomeTransfer
        {
            Id = Guid.NewGuid(), CompanyId = _company, SourceWarehouseId = source, DestinationWarehouseId = destination,
            SourceHomeId = _homeA, DestinationHomeId = _homeB, State = HomeTransferState.Shipped, RequestedAt = DateTimeOffset.UtcNow,
            Lines = lines.Select(l => new HomeTransferLine { Id = Guid.NewGuid(), ItemId = l.Item, Quantity = l.Shipped, ShippedQuantity = l.Shipped, ReceivedQuantity = l.Received }).ToList()
        });
        await db.SaveChangesAsync();
    }

    private string Url(string query = "") => $"/api/companies/{_company}/sync/network-stock{query}";

    private async Task<PaginatedResponse<NetworkStockRow>> ListAsync(string query = "", HttpClient? client = null)
    {
        var response = await (client ?? _owner).GetAsync(Url(query));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PaginatedResponse<NetworkStockRow>>(Web))!;
    }

    private async Task SeedMixedAsync()
    {
        await CloudBalanceAsync(_company, _whCloud, _item1, 240m);
        await MirrorAsync(_company, _homeA, _whA, _item1, "", 7m);
        await MirrorAsync(_company, _homeA, _whA, _item1, "LOT1", 5m);
        await MirrorAsync(_company, _homeB, _whB, _item2, "", 3m);
    }

    [Fact]
    public async Task NetworkStock_UnionsCloudAndMirror()
    {
        await SeedMixedAsync();

        var page = await ListAsync();

        Assert.Equal(3, page.Total);
        var cloud = Assert.Single(page.Items, r => r.WarehouseId == _whCloud);
        Assert.Equal(240m, cloud.Quantity);
        Assert.Null(cloud.HomeId);
        var home = Assert.Single(page.Items, r => r.WarehouseId == _whA);
        Assert.Equal(12m, home.Quantity);
        Assert.Equal(_homeA, home.HomeId);
        Assert.Equal("1001", home.ItemCode);
        Assert.Equal("Coffee", home.ItemName);
        Assert.Equal(0m, home.InTransit);
        Assert.Contains(page.Items, r => r.WarehouseId == _whB && r.ItemId == _item2 && r.Quantity == 3m);
    }

    [Fact]
    public async Task NetworkStock_NegativeOnly()
    {
        await SeedMixedAsync();
        await MirrorAsync(_company, _homeB, _whB, _item1, "", -2m);

        var page = await ListAsync("?negativeOnly=true");

        var row = Assert.Single(page.Items);
        Assert.Equal(_whB, row.WarehouseId);
        Assert.Equal(_item1, row.ItemId);
        Assert.Equal(-2m, row.Quantity);
    }

    [Fact]
    public async Task NetworkStock_AsOfPerHome()
    {
        await SeedMixedAsync();
        var before = DateTimeOffset.UtcNow.AddMinutes(-1);

        var page = await ListAsync();

        Assert.Equal(_appliedA, page.Items.Single(r => r.WarehouseId == _whA).AsOf);
        Assert.Equal(_appliedB, page.Items.Single(r => r.WarehouseId == _whB).AsOf);
        Assert.True(page.Items.Single(r => r.WarehouseId == _whCloud).AsOf > before);
    }

    [Fact]
    public async Task NetworkStock_SearchAndWarehouseFilter()
    {
        await SeedMixedAsync();

        Assert.Equal(_item2, Assert.Single((await ListAsync("?search=sug")).Items).ItemId);
        Assert.Equal(2, (await ListAsync("?search=1001")).Total);
        Assert.Equal(_whB, Assert.Single((await ListAsync("?search=WB")).Items).WarehouseId);
        Assert.Equal(_whA, Assert.Single((await ListAsync("?search=A%20store")).Items).WarehouseId);
        Assert.Equal(_whCloud, Assert.Single((await ListAsync($"?warehouseId={_whCloud}")).Items).WarehouseId);
        Assert.Empty((await ListAsync("?search=zzz")).Items);
    }

    [Fact]
    public async Task NetworkStock_PagingClampedAndStable()
    {
        await SeedMixedAsync();

        var first = await ListAsync("?page=1&pageSize=2");
        var second = await ListAsync("?page=2&pageSize=2");
        Assert.Equal(2, first.Items.Count);
        Assert.Single(second.Items);
        Assert.Equal(3, first.Total);
        Assert.Equal(3, first.Items.Concat(second.Items).Select(r => (r.WarehouseId, r.ItemId)).Distinct().Count());

        var clamped = await ListAsync("?page=0&pageSize=9999");
        Assert.Equal(1, clamped.Page);
        Assert.Equal(200, clamped.PageSize);
        var tiny = await ListAsync("?pageSize=0");
        Assert.Equal(1, tiny.PageSize);
        Assert.Equal(first.Items.First(), (await ListAsync("?page=1&pageSize=2")).Items.First());
    }

    [Fact]
    public async Task NetworkStock_IsolatesCompanies()
    {
        await SeedMixedAsync();
        var (otherClient, otherCompany) = await OwnerCompanyAsync();
        var otherHome = await HomeAsync(otherCompany, "X", DateTimeOffset.UtcNow);
        var otherWarehouse = await WarehouseAsync(otherCompany, "XW", otherHome);
        var otherCloud = await WarehouseAsync(otherCompany, "XC", null);
        var otherItem = await ItemAsync(otherCompany, 1001, "Other coffee");
        await MirrorAsync(otherCompany, otherHome, otherWarehouse, otherItem, "", 99m);
        await CloudBalanceAsync(otherCompany, otherCloud, otherItem, 77m);

        var mine = await ListAsync();
        Assert.Equal(3, mine.Total);
        Assert.DoesNotContain(mine.Items, r => r.ItemId == otherItem);

        var theirs = await (await otherClient.GetAsync($"/api/companies/{otherCompany}/sync/network-stock")).Content.ReadFromJsonAsync<PaginatedResponse<NetworkStockRow>>(Web);
        Assert.Equal(2, theirs!.Total);
        Assert.All(theirs.Items, r => Assert.Equal(otherItem, r.ItemId));
    }

    [Fact]
    public async Task NetworkStock_MovedWarehouse_NotDoubleCounted()
    {
        await MirrorAsync(_company, _homeA, _whA, _item1, "", 7m);
        await using (var db = Db())
        {
            var link = await db.WarehouseHomes.SingleAsync(w => w.WarehouseId == _whA);
            db.WarehouseHomes.Remove(link);
            await db.SaveChangesAsync();
            db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = _whA, CompanyId = _company, HomeId = _homeB, AssignedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await MirrorAsync(_company, _homeB, _whA, _item1, "", 4m);

        var page = await ListAsync();

        var row = Assert.Single(page.Items);
        Assert.Equal(4m, row.Quantity);
        Assert.Equal(_homeB, row.HomeId);
    }

    [Fact]
    public async Task NetworkStock_InTransit_ShippedMinusReceived()
    {
        await MirrorAsync(_company, _homeA, _whA, _item1, "", 7m);
        await ShippedTransferAsync(_whA, _whB, (_item1, 10m, 4m));
        await ShippedTransferAsync(_whA, _whB, (_item1, 5m, 0m));
        await using (var db = Db())
        {
            db.HomeTransfers.Add(new HomeTransfer
            {
                Id = Guid.NewGuid(), CompanyId = _company, SourceWarehouseId = _whA, DestinationWarehouseId = _whB, State = HomeTransferState.Received,
                RequestedAt = DateTimeOffset.UtcNow,
                Lines = [new HomeTransferLine { Id = Guid.NewGuid(), ItemId = _item1, Quantity = 9m, ShippedQuantity = 9m, ReceivedQuantity = 9m }]
            });
            await db.SaveChangesAsync();
        }

        var page = await ListAsync();

        Assert.Equal(11m, Assert.Single(page.Items, r => r.WarehouseId == _whA && r.ItemId == _item1).InTransit);
    }

    [Fact]
    public async Task NetworkStock_Export_LabelsInSq()
    {
        await SeedMixedAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, Url("/export"));
        request.Headers.AcceptLanguage.ParseAdd("sq");

        var response = await _owner.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", response.Content.Headers.ContentType!.MediaType);
        using var workbook = new XLWorkbook(await response.Content.ReadAsStreamAsync());
        var sheet = workbook.Worksheet(1);
        var headers = sheet.Row(1).CellsUsed().Select(c => c.GetString()).ToList();
        Assert.Equal(new[] { "Magazina", "Shifra", "Emërtimi", "Sasia", "Në tranzit", "Kompjuteri", "Më datë" }, headers);
        Assert.Equal(3, sheet.RowsUsed().Count() - 1);
        Assert.Equal((await ListAsync()).Total, sheet.RowsUsed().Count() - 1);
    }

    [Fact]
    public async Task NetworkStock_Export_RespectsFilters()
    {
        await SeedMixedAsync();

        var response = await _owner.GetAsync(Url($"/export?search=sug"));

        using var workbook = new XLWorkbook(await response.Content.ReadAsStreamAsync());
        Assert.Equal(1, workbook.Worksheet(1).RowsUsed().Count() - 1);
    }

    [Fact]
    public async Task NetworkStock_Export_InvalidParamsAnswer400Json()
    {
        var unknown = await _owner.GetAsync(Url($"/export?warehouseId={Guid.NewGuid()}"));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("application/problem+json", unknown.Content.Headers.ContentType!.MediaType);

        var malformed = await _owner.GetAsync(Url("/export?warehouseId=nope"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Contains("json", malformed.Content.Headers.ContentType!.MediaType);
    }

    private async Task<HttpClient> StaffWithoutInventoryAsync()
    {
        var email = $"staff-{Guid.NewGuid():N}@example.com";
        var client = _host.CreateClient();
        var registered = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(email, "Passw0rd!x"));
        registered.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await registered.Content.ReadFromJsonAsync<AuthResponse>())!.Token);
        await using var db = Db();
        var user = await db.Users.SingleAsync(u => u.Email == email);
        var role = new CompanyRole { Id = Guid.NewGuid(), CompanyId = _company, Name = "Sales only", SalesAccess = AccessLevel.Write };
        db.CompanyRoles.Add(role);
        var membership = Membership.ForCompany(user.Id, _company, MembershipRole.ClientStaff);
        membership.CompanyRoleId = role.Id;
        db.Memberships.Add(membership);
        await db.SaveChangesAsync();
        return client;
    }

    [Fact]
    public async Task NetworkStock_RefusesMemberWithoutInventoryAccess()
    {
        await SeedMixedAsync();
        var staff = await StaffWithoutInventoryAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync(Url())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync(Url("/export"))).StatusCode);
    }

    [Fact]
    public async Task NetworkStock_RefusesOtherCompanysToken()
    {
        await SeedMixedAsync();
        var (otherClient, _) = await OwnerCompanyAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await otherClient.GetAsync(Url())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await otherClient.GetAsync(Url("/export"))).StatusCode);
    }

    [Fact]
    public async Task NetworkStock_InTransit_SynthesizesRowWithoutBalance()
    {
        await ShippedTransferAsync(_whA, _whB, (_item2, 6m, 1m));

        var row = Assert.Single((await ListAsync()).Items);

        Assert.Equal((_whA, _item2, 0m, 5m, _homeA), (row.WarehouseId, row.ItemId, row.Quantity, row.InTransit, row.HomeId));
        Assert.Equal(_appliedA, row.AsOf);
    }
}
