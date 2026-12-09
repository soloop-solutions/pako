using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Pako.Api;
using Pako.Api.Desktop;
using Pako.Api.Services;
using Pako.Api.Services.Sync;
using Pako.Api.Sync;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Infrastructure;
using Pako.Infrastructure.Sync;

namespace Pako.Tests;

public sealed class SyncLinkTests : IAsyncLifetime
{
    private static readonly DesktopOptions Desktop = new() { Enabled = true };
    private readonly List<PakoDbContext> _contexts = new();
    private string _connectionString = null!;
    private Guid _companyId;

    public async Task InitializeAsync()
    {
        var db = await PostgresTestDatabase.CreateAsync();
        _contexts.Add(db);
        _connectionString = db.Database.GetConnectionString()!;
        _companyId = Guid.NewGuid();
        db.Companies.Add(new Company { Id = _companyId, Name = "Home Co" });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var db in _contexts) await db.DisposeAsync();
    }

    private PakoDbContext Db()
    {
        var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_connectionString).Options);
        _contexts.Add(db);
        return db;
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private (string Key, string? Value)[] Paired(Guid homeId, string token, DateTimeOffset pairedAt, string cloudUrl = "https://app.pako.example/",
        Guid? localCompanyId = null, string cloudCompanyId = "66660000-0000-4000-8000-000000000001") =>
    [
        ("Sync:CloudUrl", cloudUrl),
        ("Sync:HomeId", homeId.ToString()),
        ("Sync:HomeToken", token),
        ("Sync:LocalCompanyId", (localCompanyId ?? _companyId).ToString()),
        ("Sync:CloudCompanyId", cloudCompanyId),
        ("Sync:PairedAt", pairedAt.ToString("O")),
    ];

    private async Task EnsureAsync(SyncOptions options)
    {
        var db = Db();
        await new SyncLinkService(db, new StockService(db, new NullStringLocalizer<ErrorMessages>()), options, NullLogger<SyncLinkService>.Instance)
            .EnsureAsync();
    }

    private static readonly DateTimeOffset FirstPairing = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Link_FirstStart_CreatesLink_SetsNegativeWarn()
    {
        var homeId = Guid.NewGuid();
        var (token, _) = HomeTokens.Generate();

        await EnsureAsync(SyncOptions.From(Config(Paired(homeId, token, FirstPairing)), Desktop));

        var link = await Db().SyncLinks.SingleAsync();
        Assert.Equal(homeId, link.HomeId);
        Assert.Equal(_companyId, link.LocalCompanyId);
        Assert.Equal(Guid.Parse("66660000-0000-4000-8000-000000000001"), link.CloudCompanyId);
        Assert.Equal("https://app.pako.example/", link.CloudUrl);
        Assert.Null(link.CurrentEpochId);
        Assert.Equal(FirstPairing, link.PairedAt);
        var settings = await Db().StockSettings.SingleAsync(s => s.CompanyId == _companyId);
        Assert.Equal(NegativeStockPolicy.Warn, settings.NegativeStock);
    }

    [Fact]
    public async Task Link_SameStart_Twice_ChangesNothing_KeepsAdminChoice()
    {
        var homeId = Guid.NewGuid();
        var (token, _) = HomeTokens.Generate();
        var options = SyncOptions.From(Config(Paired(homeId, token, FirstPairing)), Desktop);
        await EnsureAsync(options);
        var db = Db();
        var link = await db.SyncLinks.SingleAsync();
        link.CurrentEpochId = Guid.NewGuid();
        (await db.StockSettings.SingleAsync(s => s.CompanyId == _companyId)).NegativeStock = NegativeStockPolicy.Block;
        await db.SaveChangesAsync();

        await EnsureAsync(options);

        var after = await Db().SyncLinks.SingleAsync();
        Assert.Null(after.NewEpochReason);
        Assert.Equal(link.CurrentEpochId, after.CurrentEpochId);
        Assert.Equal(NegativeStockPolicy.Block, (await Db().StockSettings.SingleAsync(s => s.CompanyId == _companyId)).NegativeStock);
    }

    [Fact]
    public async Task Link_HomeChanged_MarksNewEpochNeeded()
    {
        var (token, _) = HomeTokens.Generate();
        await EnsureAsync(SyncOptions.From(Config(Paired(Guid.NewGuid(), token, FirstPairing)), Desktop));
        var db = Db();
        (await db.SyncLinks.SingleAsync()).CurrentEpochId = Guid.NewGuid();
        await db.SaveChangesAsync();

        var other = Guid.NewGuid();
        var (otherToken, _) = HomeTokens.Generate();
        await EnsureAsync(SyncOptions.From(Config(Paired(other, otherToken, FirstPairing.AddHours(1))), Desktop));

        var link = await Db().SyncLinks.SingleAsync();
        Assert.Equal(other, link.HomeId);
        Assert.Equal("re-paired", link.NewEpochReason);
        Assert.Equal(FirstPairing.AddHours(1), link.PairedAt);
    }

    [Fact]
    public async Task Link_RePairSameHome_MarksNewEpochNeeded()
    {
        var homeId = Guid.NewGuid();
        var (token, _) = HomeTokens.Generate();
        await EnsureAsync(SyncOptions.From(Config(Paired(homeId, token, FirstPairing)), Desktop));
        var db = Db();
        var link = await db.SyncLinks.SingleAsync();
        link.CurrentEpochId = Guid.NewGuid();
        link.LastError = "HomeRevoked";
        link.FailureCount = 4;
        (await db.StockSettings.SingleAsync(s => s.CompanyId == _companyId)).NegativeStock = NegativeStockPolicy.Block;
        await db.SaveChangesAsync();

        var (newToken, _) = HomeTokens.Generate();
        await EnsureAsync(SyncOptions.From(Config(Paired(homeId, newToken, FirstPairing.AddDays(1))), Desktop));

        var after = await Db().SyncLinks.SingleAsync();
        Assert.Equal(homeId, after.HomeId);
        Assert.Equal("re-paired", after.NewEpochReason);
        Assert.Equal(FirstPairing.AddDays(1), after.PairedAt);
        Assert.Null(after.LastError);
        Assert.Equal(0, after.FailureCount);
        Assert.Equal(NegativeStockPolicy.Warn, (await Db().StockSettings.SingleAsync(s => s.CompanyId == _companyId)).NegativeStock);
    }

    [Theory]
    [InlineData("same", false)]
    [InlineData("cloud", true)]
    [InlineData("local", true)]
    public async Task Link_RePairOtherCompany_ClearsCompanyBoundState(string change, bool cleared)
    {
        var homeId = Guid.NewGuid();
        var (token, _) = HomeTokens.Generate();
        await EnsureAsync(SyncOptions.From(Config(Paired(homeId, token, FirstPairing)), Desktop));
        var otherLocal = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var db = Db();
        db.Companies.Add(new Company { Id = otherLocal, Name = "Other Co" });
        db.Warehouses.Add(new Warehouse { Id = warehouseId, CompanyId = _companyId, Code = "W1", Name = "W1" });
        db.WarehouseHomes.Add(new Pako.Domain.Sync.WarehouseHome { WarehouseId = warehouseId, CompanyId = _companyId, HomeId = homeId, AssignedAt = DateTimeOffset.UtcNow });
        db.SyncIdMaps.Add(new Pako.Domain.Sync.SyncIdMap { EntityType = "Item", LocalId = Guid.NewGuid(), CloudId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow });
        Pako.Domain.Sync.SyncOutboxRow Row(Pako.Domain.Sync.SyncEventKind kind, DateTimeOffset? acked) => new()
        {
            EventId = Guid.CreateVersion7(), CompanyId = _companyId, Kind = kind, CreatedAt = DateTimeOffset.UtcNow, AckedAt = acked,
        };
        var stock = Row(Pako.Domain.Sync.SyncEventKind.StockPosted, null);
        var coupon = Row(Pako.Domain.Sync.SyncEventKind.CouponIssued, null);
        var acked = Row(Pako.Domain.Sync.SyncEventKind.StockPosted, DateTimeOffset.UtcNow);
        db.SyncOutbox.AddRange(stock, coupon, acked);
        var link = await db.SyncLinks.SingleAsync();
        link.MasterCursor = 50;
        link.HeldMasterItems = "[{\"code\":\"7\"}]";
        await db.SaveChangesAsync();

        var (newToken, _) = HomeTokens.Generate();
        await EnsureAsync(SyncOptions.From(Config(Paired(homeId, newToken, FirstPairing.AddDays(1),
            localCompanyId: change == "local" ? otherLocal : null,
            cloudCompanyId: change == "cloud" ? "66660000-0000-4000-8000-000000000002" : "66660000-0000-4000-8000-000000000001")), Desktop));

        var after = await Db().SyncLinks.SingleAsync();
        Assert.Equal("re-paired", after.NewEpochReason);
        Assert.Equal(cleared ? 0 : 50, after.MasterCursor);
        Assert.Equal(cleared, after.HeldMasterItems == "[]");
        Assert.Equal(!cleared, await Db().WarehouseHomes.AnyAsync());
        Assert.Equal(!cleared, await Db().SyncIdMaps.AnyAsync());
        var rows = await Db().SyncOutbox.AsNoTracking().ToDictionaryAsync(r => r.Id);
        Assert.Equal(cleared, rows[stock.Id].SupersededAt is not null);
        Assert.Equal(cleared, rows[coupon.Id].SupersededAt is not null);
        Assert.Null(rows[acked.Id].SupersededAt);
    }

    [Fact]
    public void SyncOptions_HttpOutsideDevelopment_Refused()
    {
        var (token, _) = HomeTokens.Generate();
        var homeId = Guid.NewGuid();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            SyncOptions.From(Config(Paired(homeId, token, FirstPairing, "http://app.pako.example/")), Desktop));
        Assert.Contains("https", ex.Message);
        Assert.DoesNotContain(token, ex.Message);

        var loopback = SyncOptions.From(Config(Paired(homeId, token, FirstPairing, "http://127.0.0.1:5248")), Desktop);
        Assert.Equal(new Uri("http://127.0.0.1:5248/"), loopback.CloudUrl);
        Assert.Equal(new Uri("https://app.pako.example/pako/"),
            SyncOptions.From(Config(Paired(homeId, token, FirstPairing, "https://app.pako.example/pako")), Desktop).CloudUrl);
    }

    [Fact]
    public void SyncOptions_Malformed_Refused_WithoutEchoingTheToken()
    {
        var homeId = Guid.NewGuid();
        var bad = "pkh_" + new string('a', 32) + "_short";

        var ex = Assert.Throws<InvalidOperationException>(() => SyncOptions.From(Config(Paired(homeId, bad, FirstPairing)), Desktop));
        Assert.Contains("Sync:HomeToken", ex.Message);
        Assert.DoesNotContain(bad, ex.Message);

        var (token, _) = HomeTokens.Generate();
        Assert.Throws<InvalidOperationException>(() => SyncOptions.From(Config(Paired(homeId, token, FirstPairing)), new DesktopOptions()));
        Assert.Throws<InvalidOperationException>(() => SyncOptions.From(Config(("Sync:HomeId", homeId.ToString())), Desktop));
        Assert.DoesNotContain(token, SyncOptions.From(Config(Paired(homeId, token, FirstPairing)), Desktop).ToString());
        Assert.False(SyncOptions.From(Config(), Desktop).Paired);
    }

    [Fact]
    public async Task SyncSide_PairedOptions_RegistersHome()
    {
        var homeId = Guid.NewGuid();
        var (token, _) = HomeTokens.Generate();
        var dataDir = Path.Combine(Path.GetTempPath(), "pako-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", _connectionString);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("BackgroundJobs:Enabled", "false");
            b.UseSetting("Desktop:Enabled", "true");
            b.UseSetting("Desktop:LaunchSecret", "s3cret");
            b.UseSetting("Desktop:DataDirectory", dataDir);
            foreach (var (key, value) in Paired(homeId, token, FirstPairing)) b.UseSetting(key, value);
        });
        host.CreateClient();

        Assert.Equal(ISyncSide.Home(homeId, _companyId), host.Services.GetRequiredService<ISyncSide>());
        var link = await Db().SyncLinks.SingleAsync();
        Assert.Equal(homeId, link.HomeId);
        Assert.NotNull(link.CurrentEpochId);
        Assert.Equal((link.CurrentEpochId.Value, 1L), new EpochWitness(dataDir).Read());
        Assert.Equal(NegativeStockPolicy.Warn, (await Db().StockSettings.SingleAsync(s => s.CompanyId == _companyId)).NegativeStock);

        using var unpaired = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", _connectionString);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("BackgroundJobs:Enabled", "false");
            b.UseSetting("Desktop:Enabled", "true");
            b.UseSetting("Desktop:LaunchSecret", "s3cret");
        });
        unpaired.CreateClient();
        Assert.Equal(ISyncSide.Off, unpaired.Services.GetRequiredService<ISyncSide>());
        Assert.Equal(link.CurrentEpochId, (await Db().SyncLinks.SingleAsync()).CurrentEpochId);
        Directory.Delete(dataDir, true);
    }
}
