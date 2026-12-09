using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Pako.Api;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Desktop;
using Pako.Api.Services;
using Pako.Api.Services.Sync;
using Pako.Api.Sync;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Ledger;
using Pako.Domain.Sync;
using Pako.Infrastructure;
using Pako.Infrastructure.Sync;
using static Pako.Tests.StockReportTestSupport;

namespace Pako.Tests;

[Collection(SyncXminCollection.Name)]
public sealed class SyncMasterTests : IAsyncLifetime
{
    private static readonly DateTimeOffset PairedAt = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly List<PakoDbContext> _contexts = new();
    private readonly Guid _home = Guid.NewGuid();
    private readonly Guid _otherHome = Guid.NewGuid();
    private string _homeCs = null!;
    private string _cloudCs = null!;
    private string _token = null!;
    private WebApplicationFactory<Program> _cloud = null!;
    private SyncOptions _options = null!;
    private StockCo _h = null!;
    private StockCo _c = null!;
    private string[] _accountCodes = null!;

    public async Task InitializeAsync()
    {
        var home = await PostgresTestDatabase.CreateAsync();
        _contexts.Add(home);
        _homeCs = home.Database.GetConnectionString()!;
        _h = await SeedAsync(home);

        var cloudSeed = await PostgresTestDatabase.CreateAsync();
        _cloudCs = cloudSeed.Database.GetConnectionString()!;
        await cloudSeed.DisposeAsync();
        _c = await SeedAsync(CloudDb());

        _cloud = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", _cloudCs);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("BackgroundJobs:Enabled", "false");
            b.UseSetting("Sync:CloudEnabled", "true");
        });

        var (token, hash) = HomeTokens.Generate();
        _token = token;
        var cloud = CloudDb();
        cloud.SyncHomes.Add(new SyncHome { Id = _home, CompanyId = _c.Id, Name = "Prizren", CreatedAt = DateTimeOffset.UtcNow });
        cloud.SyncHomes.Add(new SyncHome { Id = _otherHome, CompanyId = _c.Id, Name = "Peja", CreatedAt = DateTimeOffset.UtcNow });
        cloud.SyncHomeCredentials.Add(new SyncHomeCredential
        {
            Id = HomeTokens.CredentialId(token), CompanyId = _c.Id, HomeId = _home, TokenHash = hash, CreatedAt = DateTimeOffset.UtcNow
        });
        await cloud.SaveChangesAsync();

        _accountCodes = await cloud.Accounts.AsNoTracking().Where(a => a.CompanyId == _c.Id).OrderBy(a => a.Code).Select(a => a.Code).Take(3).ToArrayAsync();

        var link = HomeDb();
        link.SyncLinks.Add(new SyncLink
        {
            HomeId = _home, LocalCompanyId = _h.Id, CloudCompanyId = _c.Id, CloudUrl = "http://localhost/", PairedAt = PairedAt,
        });
        await link.SaveChangesAsync();
        _options = SyncOptions.From(PairedConfig(), new DesktopOptions { Enabled = true });
    }

    public async Task DisposeAsync()
    {
        foreach (var db in _contexts) await db.DisposeAsync();
        await _cloud.DisposeAsync();
    }

    private IConfiguration PairedConfig() => new ConfigurationBuilder().AddInMemoryCollection(PairedSettings(_h.Id)).Build();

    private Dictionary<string, string?> PairedSettings(Guid localCompanyId) => new()
    {
        ["Sync:CloudUrl"] = "http://localhost/",
        ["Sync:HomeId"] = _home.ToString(),
        ["Sync:HomeToken"] = _token,
        ["Sync:LocalCompanyId"] = localCompanyId.ToString(),
        ["Sync:CloudCompanyId"] = _c.Id.ToString(),
        ["Sync:PairedAt"] = PairedAt.ToString("O"),
    };

    private PakoDbContext HomeDb()
    {
        var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_homeCs).Options, null, ISyncSide.Home(_home));
        _contexts.Add(db);
        return db;
    }

    private PakoDbContext CloudDb(ISyncSide? side = null)
    {
        var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_cloudCs).Options, null, side ?? ISyncSide.Cloud);
        _contexts.Add(db);
        return db;
    }

    private StockCo CloudCo() => new()
    {
        Db = CloudDb(), Id = _c.Id, UserId = _c.UserId, Customer = _c.Customer, Vendor = _c.Vendor, S18 = _c.S18, B18 = _c.B18,
        Laptop = _c.Laptop, MainWarehouse = _c.MainWarehouse, ShopWarehouse = _c.ShopWarehouse,
    };

    private MasterPuller Puller(HttpMessageHandler? handler = null)
    {
        var db = HomeDb();
        var http = new HttpClient(handler ?? _cloud.Server.CreateHandler()) { BaseAddress = new Uri("http://localhost/") };
        return new MasterPuller(db, new SyncCloudClient(http, _options), new MasterApplier(db, Stock(new StockCo
        {
            Db = db, Id = _h.Id, UserId = _h.UserId, Customer = _h.Customer, Vendor = _h.Vendor, S18 = _h.S18, B18 = _h.B18, Laptop = _h.Laptop,
            MainWarehouse = _h.MainWarehouse,
        })), NullLogger<MasterPuller>.Instance);
    }

    private async Task PullUntilAsync(Func<Task<bool>> done)
    {
        for (var i = 0; i < 100; i++)
        {
            var result = await Puller().RunOnceAsync();
            Assert.True(result.Error is null, result.Error);
            if (await done()) return;
            await Task.Delay(100);
        }
        Assert.Fail("The pull did not reach the expected state.");
    }

    private Task<MasterDataResponse> FeedAsync(long cursor, Guid? homeId = null, Guid? companyId = null) =>
        new MasterFeed(CloudDb(ISyncSide.Off)).ReadAsync(companyId ?? _c.Id, homeId ?? _home, cursor);

    private async Task<MasterDataResponse> FeedUntilAsync(long cursor, Func<MasterDataResponse, bool> done, Guid? companyId = null)
    {
        for (var i = 0; i < 100; i++)
        {
            var page = await FeedAsync(cursor, companyId: companyId);
            if (done(page)) return page;
            await Task.Delay(100);
        }
        Assert.Fail("The feed did not serve the expected rows.");
        return null!;
    }

    private async Task<long> DrainFeedAsync()
    {
        var cursor = 0L;
        for (var i = 0; i < 50; i++)
        {
            var page = await FeedAsync(cursor);
            cursor = page.Cursor;
            if (!page.HasMore) return cursor;
        }
        return cursor;
    }

    private Task<SyncLink> LinkAsync() => HomeDb().SyncLinks.AsNoTracking().SingleAsync();

    private async Task<Item> CloudItemAsync(int code, string name, string? revenue = null, string? expense = null, string? inventory = null)
    {
        var db = CloudDb();
        var accounts = await db.Accounts.AsNoTracking().Where(a => a.CompanyId == _c.Id).ToDictionaryAsync(a => a.Code, a => a.Id);
        var item = new Item
        {
            Id = Guid.NewGuid(), CompanyId = _c.Id, Code = code, Name = name, Unit = "pc", Type = ItemType.Goods, TrackInventory = true,
            DefaultUnitPrice = 4.5m, DefaultTaxDefinitionId = _c.S18,
            DefaultRevenueAccountId = revenue is null ? null : accounts[revenue],
            DefaultExpenseAccountId = expense is null ? null : accounts[expense],
            DefaultInventoryAccountId = inventory is null ? null : accounts[inventory],
        };
        db.Items.Add(item);
        await db.SaveChangesAsync();
        return item;
    }

    private async Task<Guid> AddAccountAsync(PakoDbContext db, Guid companyId, string code)
    {
        var account = new Account { Id = Guid.NewGuid(), CompanyId = companyId, Code = code, Name = "Sync revenue " + code, AccountType = AccountType.Income };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return account.Id;
    }

    private async Task HomeWarehouseAsync(Guid cloudWarehouseId, Guid? homeId)
    {
        var db = CloudDb();
        var existing = await db.WarehouseHomes.SingleOrDefaultAsync(h => h.WarehouseId == cloudWarehouseId);
        if (existing is not null) db.WarehouseHomes.Remove(existing);
        if (homeId is { } id)
        {
            if (existing is not null) await db.SaveChangesAsync();
            db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = cloudWarehouseId, CompanyId = _c.Id, HomeId = id, AssignedAt = DateTimeOffset.UtcNow });
        }
        await db.SaveChangesAsync();
    }

    private static async Task ExecAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params (string Name, object Value)[] args)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private const string InsertChange =
        "INSERT INTO sync_master_changes (\"CompanyId\", \"EntityType\", \"EntityId\", \"ChangedAt\") VALUES (@c, 'Item', @e, now())";

    [Fact]
    public async Task Feed_InFlightTransaction_NotServedUntilCommitted_NoSkip()
    {
        var early = await CloudItemAsync(201, "Early xid");
        var late = await CloudItemAsync(202, "Late xid");
        var cursor = await DrainFeedAsync();

        await using var a = new NpgsqlConnection(_cloudCs);
        await a.OpenAsync();
        await using var ta = await a.BeginTransactionAsync();
        await ExecAsync(a, ta, "SELECT pg_current_xact_id()");

        await using var b = new NpgsqlConnection(_cloudCs);
        await b.OpenAsync();
        await using var tb = await b.BeginTransactionAsync();
        await ExecAsync(b, tb, InsertChange, ("c", _c.Id), ("e", late.Id));

        await ExecAsync(a, ta, InsertChange, ("c", _c.Id), ("e", early.Id));
        await ta.CommitAsync();

        var first = await FeedUntilAsync(cursor, p => p.Items.Any(i => i.Id == early.Id));
        Assert.DoesNotContain(first.Items, i => i.Id == late.Id);
        Assert.False(first.HasMore);

        await tb.CommitAsync();

        var second = await FeedUntilAsync(first.Cursor, p => p.Items.Any(i => i.Id == late.Id));
        Assert.DoesNotContain(second.Items, i => i.Id == early.Id);
        Assert.True(second.Cursor > first.Cursor);
    }

    [Fact]
    public async Task Feed_LatestVersionOnly()
    {
        var item = await CloudItemAsync(301, "First name");
        var db = CloudDb();
        var tracked = await db.Items.SingleAsync(i => i.Id == item.Id);
        tracked.Name = "Second name";
        await db.SaveChangesAsync();
        tracked.Name = "Third name";
        await db.SaveChangesAsync();
        var latest = await CloudDb(ISyncSide.Off).SyncMasterChanges.Where(c => c.EntityId == item.Id).MaxAsync(c => c.Id);

        var page = await FeedUntilAsync(0, p => p.Items.Any(i => i.Id == item.Id && i.Version == latest));

        var served = Assert.Single(page.Items, i => i.Id == item.Id);
        Assert.Equal("Third name", served.Name);
        Assert.Equal(301, served.Code);
        Assert.Equal("S18", served.TaxCode);
        var again = await FeedAsync(page.Cursor);
        Assert.DoesNotContain(again.Items, i => i.Id == item.Id);
        Assert.Equal(page.Cursor, again.Cursor);
    }

    [Fact]
    public async Task Feed_OtherCompany_NotServed()
    {
        var other = await SeedAsync(CloudDb());

        var page = await FeedUntilAsync(0, p => p.Items.Any(i => i.Id == _c.Laptop));

        Assert.DoesNotContain(page.Items, i => i.Id == other.Laptop);
        Assert.DoesNotContain(page.Warehouses, w => w.Id == other.MainWarehouse);
        var theirs = await FeedUntilAsync(0, p => p.Items.Any(i => i.Id == other.Laptop), other.Id);
        Assert.DoesNotContain(theirs.Items, i => i.Id == _c.Laptop);
    }

    [Fact]
    public async Task Feed_MoreThanAPage_HasMoreThenRest()
    {
        var cursor = await DrainFeedAsync();
        await using (var connection = new NpgsqlConnection(_cloudCs))
        {
            await connection.OpenAsync();
            for (var i = 0; i < MasterFeed.PageSize + 5; i++)
            {
                await using var tx = await connection.BeginTransactionAsync();
                await ExecAsync(connection, tx, InsertChange, ("c", _c.Id), ("e", Guid.NewGuid()));
                await tx.CommitAsync();
            }
        }

        var first = await FeedUntilAsync(cursor, p => p.HasMore);
        var rest = await FeedUntilAsync(first.Cursor, p => p.Cursor > first.Cursor);
        Assert.False(rest.HasMore);
        Assert.Empty(rest.Items);
    }

    [Fact]
    public async Task SyncMasterCapture_CloudOnly_SameSaveChanges()
    {
        var before = await CloudDb(ISyncSide.Off).SyncMasterChanges.CountAsync();

        foreach (var side in new ISyncSide[] { ISyncSide.Off, ISyncSide.Home(_home) })
        {
            var db = CloudDb(side);
            db.Items.Add(new Item { Id = Guid.NewGuid(), CompanyId = _c.Id, Code = 400 + db.GetHashCode() % 50, Name = "No capture", Unit = "pc" });
            await db.SaveChangesAsync();
        }
        Assert.Equal(before, await CloudDb(ISyncSide.Off).SyncMasterChanges.CountAsync());

        var cloud = CloudDb();
        var item = new Item { Id = Guid.NewGuid(), CompanyId = _c.Id, Code = 499, Name = "Captured", Unit = "pc" };
        var warehouse = new Warehouse { Id = Guid.NewGuid(), CompanyId = _c.Id, Code = "CAP", Name = "Captured" };
        var list = new PriceList { Id = Guid.NewGuid(), CompanyId = _c.Id, Name = "Captured", IsCustomerList = true };
        cloud.AddRange(item, warehouse, list);
        await cloud.SaveChangesAsync();
        var change = new PriceChange { Id = Guid.NewGuid(), CompanyId = _c.Id, PriceListId = list.Id, State = PriceChangeState.Posted, Date = Mar1 };
        cloud.PriceChanges.Add(change);
        await cloud.SaveChangesAsync();

        var afterEntities = await CloudDb(ISyncSide.Off).SyncMasterChanges.AsNoTracking().Where(c => c.Id > 0).ToListAsync();
        var mark = afterEntities.Max(c => c.Id);
        var priceDb = CloudDb();
        priceDb.PriceListPrices.Add(new PriceListPrice
        {
            Id = Guid.NewGuid(), PriceListId = list.Id, ItemId = item.Id, Price = 2m, ValidFrom = Mar1, PriceChangeId = change.Id,
        });
        await priceDb.SaveChangesAsync();
        await HomeWarehouseAsync(warehouse.Id, _home);
        var tax = await priceDb.TaxDefinitions.SingleAsync(t => t.Id == _c.S18);
        tax.Name = "VAT 18 renamed";
        await priceDb.SaveChangesAsync();

        var changes = await CloudDb(ISyncSide.Off).SyncMasterChanges.AsNoTracking().ToListAsync();
        Assert.Contains(changes, c => c.EntityType == MasterChangeCapture.Item && c.EntityId == item.Id && c.CompanyId == _c.Id);
        Assert.Contains(changes, c => c.EntityType == MasterChangeCapture.Warehouse && c.EntityId == warehouse.Id);
        Assert.Contains(changes, c => c.EntityType == MasterChangeCapture.PriceList && c.EntityId == list.Id);
        Assert.Contains(changes, c => c.Id > mark && c.EntityType == MasterChangeCapture.PriceList && c.EntityId == list.Id);
        Assert.Contains(changes, c => c.Id > mark && c.EntityType == MasterChangeCapture.Warehouse && c.EntityId == warehouse.Id);
        Assert.Contains(changes, c => c.Id > mark && c.EntityType == MasterChangeCapture.Tax && c.EntityId == _c.S18);
    }

    [Fact]
    public async Task SyncMasterCapture_FailedSave_WritesNothing()
    {
        var before = await CloudDb(ISyncSide.Off).SyncMasterChanges.CountAsync();
        var db = CloudDb();
        db.Items.Add(new Item { Id = Guid.NewGuid(), CompanyId = _c.Id, Code = 1, Name = "Duplicate code", Unit = "pc" });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        Assert.Equal(before, await CloudDb(ISyncSide.Off).SyncMasterChanges.CountAsync());
        Assert.Empty(db.ChangeTracker.Entries<SyncMasterChange>());
    }

    [Fact]
    public async Task Pull_NewItem_SameCloudId_AccountsByCode()
    {
        var item = await CloudItemAsync(50, "Kafe", _accountCodes[0], _accountCodes[1], _accountCodes[2]);

        await PullUntilAsync(async () => await HomeDb().Items.AnyAsync(i => i.Id == item.Id));

        var local = await HomeDb().Items.AsNoTracking().SingleAsync(i => i.Id == item.Id);
        Assert.Equal(_h.Id, local.CompanyId);
        Assert.Equal(50, local.Code);
        Assert.Equal("Kafe", local.Name);
        Assert.Equal(_h.Account(_accountCodes[0]), local.DefaultRevenueAccountId);
        Assert.Equal(_h.Account(_accountCodes[1]), local.DefaultExpenseAccountId);
        Assert.Equal(_h.Account(_accountCodes[2]), local.DefaultInventoryAccountId);
        Assert.Equal(_h.S18, local.DefaultTaxDefinitionId);
        Assert.Equal(4.5m, local.DefaultUnitPrice);
        var map = await HomeDb().SyncIdMaps.AsNoTracking().SingleAsync(m => m.EntityType == IdTranslator.ItemEntity && m.CloudId == item.Id);
        Assert.Equal(item.Id, map.LocalId);
    }

    [Fact]
    public async Task Pull_ExistingLocalItem_MatchedByCode_Mapped()
    {
        var cloud = CloudDb();
        var laptop = await cloud.Items.SingleAsync(i => i.Id == _c.Laptop);
        laptop.Name = "Laptop from the cloud";
        await cloud.SaveChangesAsync();
        var localItems = await HomeDb().Items.CountAsync(i => i.CompanyId == _h.Id);

        await PullUntilAsync(async () => await HomeDb().SyncIdMaps.AnyAsync(m => m.CloudId == _c.Laptop)
            && await HomeDb().Items.AnyAsync(i => i.Id == _h.Laptop && i.Name == "Laptop from the cloud"));

        var maps = await HomeDb().SyncIdMaps.AsNoTracking().ToListAsync();
        Assert.Contains(maps, m => m.EntityType == IdTranslator.ItemEntity && m.LocalId == _h.Laptop && m.CloudId == _c.Laptop);
        Assert.Contains(maps, m => m.EntityType == IdTranslator.WarehouseEntity && m.LocalId == _h.MainWarehouse && m.CloudId == _c.MainWarehouse);
        Assert.Contains(maps, m => m.EntityType == IdTranslator.WarehouseEntity && m.LocalId == _h.ShopWarehouse && m.CloudId == _c.ShopWarehouse);
        Assert.Equal(localItems, await HomeDb().Items.CountAsync(i => i.CompanyId == _h.Id));
        Assert.False(await HomeDb().Items.AnyAsync(i => i.Id == _c.Laptop));
    }

    [Fact]
    public async Task Pull_MissingAccountCode_Held()
    {
        await AddAccountAsync(CloudDb(), _c.Id, "709999");
        var item = await CloudItemAsync(60, "Held item", "709999", _accountCodes[1], _accountCodes[2]);

        await PullUntilAsync(async () => MasterApplier.HeldRows((await LinkAsync()).HeldMasterItems) == 1);

        Assert.False(await HomeDb().Items.AnyAsync(i => i.Id == item.Id || (i.CompanyId == _h.Id && i.Code == 60)));
        var link = await LinkAsync();
        Assert.Equal(new[] { "60" }, MasterApplier.UnmappedItemCodes(link.HeldMasterItems));
        var status = (DesktopSyncStatusResponse)Assert.IsType<OkObjectResult>((await new DesktopSyncController().Status(HomeDb(), _options)).Result).Value!;
        Assert.Equal(1, status.HeldMasterRows);
    }

    [Fact]
    public async Task Pull_HeldItem_AppliedOnLaterPullOnceAccountExists()
    {
        await AddAccountAsync(CloudDb(), _c.Id, "709998");
        var item = await CloudItemAsync(61, "Held then applied", "709998", _accountCodes[1], _accountCodes[2]);
        await PullUntilAsync(async () => MasterApplier.HeldRows((await LinkAsync()).HeldMasterItems) == 1);

        var account = await AddAccountAsync(HomeDb(), _h.Id, "709998");
        var result = await Puller().RunOnceAsync();

        Assert.Null(result.Error);
        var local = await HomeDb().Items.AsNoTracking().SingleAsync(i => i.Id == item.Id);
        Assert.Equal(account, local.DefaultRevenueAccountId);
        var link = await LinkAsync();
        Assert.Equal(0, MasterApplier.HeldRows(link.HeldMasterItems));
        Assert.Empty(MasterApplier.UnmappedItemCodes(link.HeldMasterItems));
    }

    [Fact]
    public async Task Pull_PriceList_LinesAppliedThroughCloudPriceChange()
    {
        var item = await CloudItemAsync(70, "Priced", _accountCodes[0], _accountCodes[1], _accountCodes[2]);
        var cloud = CloudDb();
        var list = new PriceList { Id = Guid.NewGuid(), CompanyId = _c.Id, Name = "Shop prices", WarehouseId = _c.ShopWarehouse };
        cloud.PriceLists.Add(list);
        await cloud.SaveChangesAsync();
        var change = new PriceChange { Id = Guid.NewGuid(), CompanyId = _c.Id, PriceListId = list.Id, State = PriceChangeState.Posted, Date = Mar1 };
        cloud.PriceChanges.Add(change);
        cloud.PriceListPrices.Add(new PriceListPrice { Id = Guid.NewGuid(), PriceListId = list.Id, ItemId = item.Id, Price = 3.2m, ValidFrom = Mar1, PriceChangeId = change.Id });
        cloud.PriceListPrices.Add(new PriceListPrice
        {
            Id = Guid.NewGuid(), PriceListId = list.Id, ItemId = _c.Laptop, Price = 900m, MinQuantity = 5m, ValidFrom = Mar5, PriceChangeId = change.Id
        });
        await cloud.SaveChangesAsync();

        await PullUntilAsync(async () => await HomeDb().PriceListPrices.CountAsync(p => p.PriceListId == list.Id) == 2);

        var local = await HomeDb().PriceLists.AsNoTracking().SingleAsync(p => p.Id == list.Id);
        Assert.Equal(_h.Id, local.CompanyId);
        Assert.Equal(_h.ShopWarehouse, local.WarehouseId);
        var prices = await HomeDb().PriceListPrices.AsNoTracking().Where(p => p.PriceListId == list.Id).ToListAsync();
        Assert.Contains(prices, p => p.ItemId == item.Id && p.Price == 3.2m && p.ValidFrom == Mar1);
        Assert.Contains(prices, p => p.ItemId == _h.Laptop && p.Price == 900m && p.MinQuantity == 5m);
        Assert.Equal(PriceChangeState.Posted, (await HomeDb().PriceChanges.AsNoTracking().SingleAsync(c => c.Id == prices[0].PriceChangeId)).State);
    }

    [Fact]
    public async Task Pull_Twice_Idempotent()
    {
        var item = await CloudItemAsync(80, "Twice", _accountCodes[0], _accountCodes[1], _accountCodes[2]);
        var cloud = CloudDb();
        var list = new PriceList { Id = Guid.NewGuid(), CompanyId = _c.Id, Name = "Twice prices", IsCustomerList = true };
        cloud.PriceLists.Add(list);
        await cloud.SaveChangesAsync();
        var change = new PriceChange { Id = Guid.NewGuid(), CompanyId = _c.Id, PriceListId = list.Id, State = PriceChangeState.Posted, Date = Mar1 };
        cloud.PriceChanges.Add(change);
        cloud.PriceListPrices.Add(new PriceListPrice { Id = Guid.NewGuid(), PriceListId = list.Id, ItemId = item.Id, Price = 1.5m, ValidFrom = Mar1, PriceChangeId = change.Id });
        await cloud.SaveChangesAsync();
        await HomeWarehouseAsync(_c.MainWarehouse, _home);

        await PullUntilAsync(async () => await HomeDb().PriceListPrices.AnyAsync(p => p.PriceListId == list.Id)
            && await HomeDb().WarehouseHomes.AnyAsync(h => h.WarehouseId == _h.MainWarehouse));
        var before = await CountsAsync();

        await Puller().RunOnceAsync();
        await HomeDb().SyncLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.MasterCursor, 0L));
        var again = await Puller().RunOnceAsync();

        Assert.Null(again.Error);
        Assert.Equal(before, await CountsAsync());
    }

    private async Task<string> CountsAsync()
    {
        var db = HomeDb();
        return string.Join(",",
            await db.Items.CountAsync(), await db.Warehouses.CountAsync(), await db.StockLocations.CountAsync(), await db.PriceLists.CountAsync(),
            await db.PriceListPrices.CountAsync(), await db.PriceChanges.CountAsync(), await db.SyncIdMaps.CountAsync(), await db.WarehouseHomes.CountAsync());
    }

    [Fact]
    public async Task Pull_InboxCarriesTransferRequests()
    {
        var cloud = CloudDb();
        var mine = new HomeTransfer
        {
            Id = Guid.NewGuid(), CompanyId = _c.Id, SourceWarehouseId = _c.MainWarehouse, DestinationWarehouseId = _c.ShopWarehouse,
            SourceHomeId = _home, DestinationHomeId = _otherHome, RequestedAt = DateTimeOffset.UtcNow, Note = "Send five",
            Lines = { new HomeTransferLine { Id = Guid.NewGuid(), ItemId = _c.Laptop, Quantity = 5m } },
        };
        var inbound = new HomeTransfer
        {
            Id = Guid.NewGuid(), CompanyId = _c.Id, SourceWarehouseId = _c.ShopWarehouse, DestinationWarehouseId = _c.MainWarehouse,
            SourceHomeId = _otherHome, DestinationHomeId = _home, State = HomeTransferState.Shipped, RequestedAt = DateTimeOffset.UtcNow,
        };
        var theirs = new HomeTransfer
        {
            Id = Guid.NewGuid(), CompanyId = _c.Id, SourceWarehouseId = _c.ShopWarehouse, DestinationWarehouseId = _c.MainWarehouse,
            SourceHomeId = _otherHome, DestinationHomeId = null, RequestedAt = DateTimeOffset.UtcNow,
        };
        var done = new HomeTransfer
        {
            Id = Guid.NewGuid(), CompanyId = _c.Id, SourceWarehouseId = _c.MainWarehouse, DestinationWarehouseId = _c.ShopWarehouse,
            SourceHomeId = _home, State = HomeTransferState.Received, RequestedAt = DateTimeOffset.UtcNow,
        };
        cloud.HomeTransfers.AddRange(mine, inbound, theirs, done);
        await cloud.SaveChangesAsync();

        var client = new SyncCloudClient(new HttpClient(_cloud.Server.CreateHandler()) { BaseAddress = new Uri("http://localhost/") }, _options);
        var reply = await client.GetMasterAsync(long.MaxValue / 2, CancellationToken.None);

        Assert.True(reply.Ok);
        var inbox = reply.Body!.Inbox;
        Assert.Equal(new[] { mine.Id, inbound.Id }.Order(), inbox.Select(t => t.Id).Order());
        var request = inbox.Single(t => t.Id == mine.Id);
        Assert.Equal("Requested", request.State);
        Assert.Equal("Send five", request.Note);
        Assert.Equal(5m, Assert.Single(request.Lines).Quantity);
    }

    [Fact]
    public async Task Pull_WarehouseHomes_WrittenByLocalId()
    {
        await HomeWarehouseAsync(_c.MainWarehouse, _home);
        await HomeWarehouseAsync(_c.ShopWarehouse, _otherHome);

        await PullUntilAsync(async () => await HomeDb().WarehouseHomes.CountAsync() == 2);

        var homes = await HomeDb().WarehouseHomes.AsNoTracking().ToListAsync();
        Assert.Contains(homes, h => h.WarehouseId == _h.MainWarehouse && h.HomeId == _home && h.CompanyId == _h.Id);
        Assert.Contains(homes, h => h.WarehouseId == _h.ShopWarehouse && h.HomeId == _otherHome);
        Assert.DoesNotContain(homes, h => h.WarehouseId == _c.MainWarehouse || h.WarehouseId == _c.ShopWarehouse);

        await HomeWarehouseAsync(_c.ShopWarehouse, null);
        await PullUntilAsync(async () => await HomeDb().WarehouseHomes.CountAsync() == 1);
    }

    [Fact]
    public async Task Pull_NewCloudWarehouse_CreatedWithStockLocation()
    {
        var co = CloudCo();
        var warehouse = await Stock(co).CreateWarehouseAsync(_c.Id, "VAN", "Van", null);
        await co.Db.SaveChangesAsync();
        await HomeWarehouseAsync(warehouse.Id, _otherHome);

        await PullUntilAsync(async () => await HomeDb().WarehouseHomes.AnyAsync(h => h.WarehouseId == warehouse.Id));

        var local = await HomeDb().Warehouses.AsNoTracking().SingleAsync(w => w.Id == warehouse.Id);
        Assert.Equal(_h.Id, local.CompanyId);
        Assert.True(await HomeDb().StockLocations.AnyAsync(l => l.WarehouseId == warehouse.Id && l.Usage == LocationUsage.Internal));
        Assert.True(await HomeDb().SyncIdMaps.AnyAsync(m => m.EntityType == IdTranslator.WarehouseEntity && m.LocalId == warehouse.Id && m.CloudId == warehouse.Id));
    }

    [Fact]
    public async Task Pull_WarehousesHomedHereChange_MarksNewEpochNeeded()
    {
        await HomeWarehouseAsync(_c.MainWarehouse, _home);
        await PullUntilAsync(async () => await HomeDb().WarehouseHomes.AnyAsync(h => h.WarehouseId == _h.MainWarehouse));
        Assert.Equal(MasterApplier.HomesChanged, (await LinkAsync()).NewEpochReason);

        await HomeDb().SyncLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.NewEpochReason, (string?)null));
        await HomeWarehouseAsync(_c.ShopWarehouse, _otherHome);
        await PullUntilAsync(async () => await HomeDb().WarehouseHomes.AnyAsync(h => h.WarehouseId == _h.ShopWarehouse));
        Assert.Null((await LinkAsync()).NewEpochReason);

        await HomeWarehouseAsync(_c.ShopWarehouse, _home);
        await PullUntilAsync(async () => await HomeDb().WarehouseHomes.AnyAsync(h => h.WarehouseId == _h.ShopWarehouse && h.HomeId == _home));
        Assert.Equal(MasterApplier.HomesChanged, (await LinkAsync()).NewEpochReason);
    }

    [Fact]
    public async Task Pull_CloudUnreachable_ErrorNothingChanged()
    {
        await CloudItemAsync(90, "Never arrives", _accountCodes[0], _accountCodes[1], _accountCodes[2]);
        var before = await LinkAsync();

        var result = await Puller(new Unreachable()).RunOnceAsync();

        Assert.Equal(SyncUploader.Unreachable, result.Error);
        var after = await LinkAsync();
        Assert.Equal(before.MasterCursor, after.MasterCursor);
        Assert.Null(after.LastError);
        Assert.False(await HomeDb().Items.AnyAsync(i => i.Code == 90));
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("offline");
    }

    [Fact]
    public async Task SyncMasterPullSignal_WakesTheJobOnce()
    {
        var wake = new SyncCaptureSignal();
        var signal = new MasterPullSignal(wake);

        Assert.False(signal.TryConsume());
        signal.Notify();

        Assert.True(await wake.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.True(signal.TryConsume());
        Assert.False(signal.TryConsume());
    }

    private static ResourceExecutingContext FilterContext(Type controller, string method, string? routeName, string httpMethod, Guid companyId)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = httpMethod;
        http.RequestServices = new ServiceCollection().AddLocalization().BuildServiceProvider();
        var descriptor = new ControllerActionDescriptor
        {
            ControllerTypeInfo = controller.GetTypeInfo(),
            ActionName = method,
            AttributeRouteInfo = routeName is null ? null : new Microsoft.AspNetCore.Mvc.Routing.AttributeRouteInfo { Name = routeName },
        };
        var route = new RouteData();
        route.Values["companyId"] = companyId.ToString();
        return new ResourceExecutingContext(new ActionContext(http, route, descriptor), new List<IFilterMetadata>(), new List<IValueProviderFactory>());
    }

    private async Task<int?> FilterStatusAsync(Type controller, string method, string? routeName, string httpMethod, Guid? companyId = null)
    {
        var filter = new CloudOwnedMasterDataFilter(new NullStringLocalizer<ErrorMessages>(), _options);
        var context = FilterContext(controller, method, routeName, httpMethod, companyId ?? _h.Id);
        var ran = false;
        await filter.OnResourceExecutionAsync(context, () =>
        {
            ran = true;
            return Task.FromResult(new ResourceExecutedContext(context, new List<IFilterMetadata>()));
        });
        return ran ? null : ((ObjectResult)context.Result!).StatusCode;
    }

    [Theory]
    [InlineData(typeof(ItemsController), "Create", null, "POST", 409)]
    [InlineData(typeof(ItemsController), "Update", null, "PUT", 409)]
    [InlineData(typeof(ItemsController), "Delete", null, "DELETE", 409)]
    [InlineData(typeof(ItemsController), "List", null, "GET", null)]
    [InlineData(typeof(ItemVariantsController), "GenerateVariants", "GenerateItemVariants", "POST", 409)]
    [InlineData(typeof(ItemVariantsController), "Variants", "ListItemVariants", "GET", null)]
    [InlineData(typeof(PriceListsController), "Create", "CreatePriceList", "POST", 409)]
    [InlineData(typeof(PriceListsController), "Update", "UpdatePriceList", "PUT", 409)]
    [InlineData(typeof(PriceListsController), "CreateChange", "CreatePriceChange", "POST", null)]
    [InlineData(typeof(PriceListsController), "PostChange", "PostPriceChange", "POST", null)]
    [InlineData(typeof(InventoryController), "CreateWarehouse", "CreateWarehouse", "POST", 409)]
    [InlineData(typeof(InventoryController), "UpdateWarehouse", "UpdateWarehouse", "PUT", 409)]
    [InlineData(typeof(InventoryController), "Warehouses", "ListWarehouses", "GET", null)]
    [InlineData(typeof(StockDocumentsController), "Create", "CreateStockDocument", "POST", null)]
    [InlineData(typeof(PosController), "SubmitOrder", "SubmitPosOrder", "POST", null)]
    public async Task SyncMasterFilter_Coverage(Type controller, string method, string? routeName, string httpMethod, int? expected)
    {
        Assert.Equal(expected, await FilterStatusAsync(controller, method, routeName, httpMethod));
        Assert.Null(await FilterStatusAsync(controller, method, routeName, httpMethod, Guid.NewGuid()));
    }

    private WebApplicationFactory<Program> DesktopHost(bool paired, string dataDir, Guid? localCompanyId = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", _homeCs);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("BackgroundJobs:Enabled", "false");
            b.UseSetting("Desktop:Enabled", "true");
            b.UseSetting("Desktop:LaunchSecret", "s3cret");
            b.UseSetting("Desktop:DataDirectory", dataDir);
            b.UseSetting("Platform:AllowSelfRegistration", "true");
            if (paired)
            {
                foreach (var (key, value) in PairedSettings(localCompanyId ?? _h.Id)) b.UseSetting(key, value);
            }
        });

    private static async Task<(HttpClient Client, Guid CompanyId)> SignedInAsync(WebApplicationFactory<Program> host, bool desktop = true)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (desktop) client.DefaultRequestHeaders.Add("Cookie", $"{LaunchSecretMiddleware.CookieName}=s3cret");
        var register = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest($"owner-{Guid.NewGuid():N}@x.test", "Passw0rd!123"));
        register.EnsureSuccessStatusCode();
        var auth = (await register.Content.ReadFromJsonAsync<AuthResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        var company = await client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Filter Co"));
        company.EnsureSuccessStatusCode();
        return (client, (await company.Content.ReadFromJsonAsync<CompanyResponse>())!.Id);
    }

    private static Task<HttpResponseMessage> CreateItemAsync(HttpClient client, Guid companyId) =>
        client.PostAsJsonAsync($"/api/companies/{companyId}/items", new { name = "Local item", unit = "pc" });

    [Fact]
    public async Task Paired_ItemCreate_409_MasterDataOwnedByCloud_OnlyForLinkedCompany()
    {
        var dataDir = Directory.CreateTempSubdirectory("pako-master-").FullName;
        Guid companyId;
        System.Net.Http.Headers.AuthenticationHeaderValue bearer;
        await using (var unpaired = DesktopHost(false, dataDir))
        {
            var (signedIn, id) = await SignedInAsync(unpaired);
            (companyId, bearer) = (id, signedIn.DefaultRequestHeaders.Authorization!);
            signedIn.Dispose();
        }
        await using var host = DesktopHost(true, dataDir, companyId);
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Cookie", $"{LaunchSecretMiddleware.CookieName}=s3cret");
        client.DefaultRequestHeaders.Authorization = bearer;
        var other = await client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Other Co"));
        other.EnsureSuccessStatusCode();
        var otherId = (await other.Content.ReadFromJsonAsync<CompanyResponse>())!.Id;

        var created = await CreateItemAsync(client, companyId);
        var otherItem = await CreateItemAsync(client, otherId);
        var otherWarehouse = await client.PostAsJsonAsync($"/api/companies/{otherId}/inventory/warehouses", new { code = "LOC", name = "Local" });
        var warehouse = await client.PostAsJsonAsync($"/api/companies/{companyId}/inventory/warehouses", new { code = "LOC", name = "Local" });
        var list = await client.GetAsync($"/api/companies/{companyId}/items");
        var changes = await client.GetAsync($"/api/companies/{companyId}/price-changes");

        Assert.Equal(HttpStatusCode.Conflict, created.StatusCode);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        Assert.Equal(CloudOwnedMasterDataFilter.Code, body.RootElement.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Conflict, warehouse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(HttpStatusCode.OK, changes.StatusCode);
        Assert.DoesNotContain(CloudOwnedMasterDataFilter.Code, await otherItem.Content.ReadAsStringAsync());
        Assert.NotEqual(HttpStatusCode.Conflict, otherWarehouse.StatusCode);
        client.Dispose();
        Directory.Delete(dataDir, true);
    }

    [Fact]
    public async Task Unpaired_ItemCreate_Allowed()
    {
        var dataDir = Directory.CreateTempSubdirectory("pako-master-").FullName;
        await using var host = DesktopHost(false, dataDir);
        var (client, companyId) = await SignedInAsync(host);

        var created = await CreateItemAsync(client, companyId);

        Assert.Equal(HttpStatusCode.BadRequest, created.StatusCode);
        Assert.DoesNotContain(CloudOwnedMasterDataFilter.Code, await created.Content.ReadAsStringAsync());
        client.Dispose();
        Directory.Delete(dataDir, true);
    }

    [Fact]
    public async Task Cloud_ItemCreate_Allowed()
    {
        var (client, companyId) = await SignedInAsync(_cloud.WithWebHostBuilder(b => b.UseSetting("Platform:AllowSelfRegistration", "true")), false);

        var created = await CreateItemAsync(client, companyId);

        Assert.Equal(HttpStatusCode.BadRequest, created.StatusCode);
        Assert.DoesNotContain(CloudOwnedMasterDataFilter.Code, await created.Content.ReadAsStringAsync());
        client.Dispose();
    }
}
