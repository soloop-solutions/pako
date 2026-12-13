using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Pako.Api.Auth;
using Pako.Api.Contracts;
using Pako.Api.Desktop;
using Pako.Api.Services.Sync;
using Pako.Api.Sync;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;
using Pako.Infrastructure;
using Pako.Infrastructure.Identity;
using Pako.Infrastructure.Sync;
using Xunit.Abstractions;
using static Pako.Tests.StockReportTestSupport;

namespace Pako.Tests;

[Collection(SyncXminCollection.Name)]
public sealed class SyncCheckpointTests(ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset PairedAt = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private const string Secret = "s3cret";
    private const string PortHeader = "X-Test-Local-Port";
    private const int TillPort = 5300;

    private readonly List<PakoDbContext> _contexts = new();
    private readonly Guid _home = Guid.NewGuid();
    private readonly Guid _cloudItem = Guid.NewGuid();
    private string _homeCs = null!;
    private string _cloudCs = null!;
    private string _dataDir = null!;
    private string _token = null!;
    private WebApplicationFactory<Program> _cloud = null!;
    private SyncOptions _options = null!;
    private StockCo _c = null!;
    private Guid _main;
    private Guid _cloudCompany;
    private Guid _cloudWarehouse;

    public async Task InitializeAsync()
    {
        var home = await PostgresTestDatabase.CreateAsync();
        _contexts.Add(home);
        _homeCs = home.Database.GetConnectionString()!;
        _c = await SeedAsync(home);
        _main = (await Stock(_c).DefaultWarehouseAsync(_c.Id)).Id;
        await home.SaveChangesAsync();
        await BillAsync(_c, _c.Laptop, Mar1, 100, 118m);

        await using (var cloudDb = await PostgresTestDatabase.CreateAsync())
        {
            _cloudCs = cloudDb.Database.GetConnectionString()!;
        }
        _cloud = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", _cloudCs);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("Platform:AllowSelfRegistration", "true");
            b.UseSetting("BackgroundJobs:Enabled", "false");
        });

        var (token, hash) = HomeTokens.Generate();
        _token = token;
        _cloudCompany = Guid.NewGuid();
        _cloudWarehouse = Guid.NewGuid();
        await using (var db = CloudDb())
        {
            db.Companies.Add(new Company { Id = _cloudCompany, Name = "Cloud Co" });
            db.SyncHomes.Add(new SyncHome { Id = _home, CompanyId = _cloudCompany, Name = "Prizren", CreatedAt = DateTimeOffset.UtcNow });
            db.SyncHomeCredentials.Add(new SyncHomeCredential
            {
                Id = HomeTokens.CredentialId(token), CompanyId = _cloudCompany, HomeId = _home, TokenHash = hash, CreatedAt = DateTimeOffset.UtcNow
            });
            db.Warehouses.Add(new Warehouse { Id = _cloudWarehouse, CompanyId = _cloudCompany, Code = "PRZ", Name = "Prizren" });
            await db.SaveChangesAsync();
            db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = _cloudWarehouse, CompanyId = _cloudCompany, HomeId = _home, AssignedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        var link = HomeDb();
        link.WarehouseHomes.Add(new WarehouseHome { WarehouseId = _main, CompanyId = _c.Id, HomeId = _home, AssignedAt = DateTimeOffset.UtcNow });
        link.SyncLinks.Add(new SyncLink
        {
            HomeId = _home, LocalCompanyId = _c.Id, CloudCompanyId = _cloudCompany, CloudUrl = "http://localhost/", PairedAt = PairedAt,
        });
        link.SyncIdMaps.Add(new SyncIdMap { EntityType = IdTranslator.WarehouseEntity, LocalId = _main, CloudId = _cloudWarehouse, CreatedAt = DateTimeOffset.UtcNow });
        link.SyncIdMaps.Add(new SyncIdMap { EntityType = IdTranslator.ItemEntity, LocalId = _c.Laptop, CloudId = _cloudItem, CreatedAt = DateTimeOffset.UtcNow });
        await link.SaveChangesAsync();

        _dataDir = Path.Combine(Path.GetTempPath(), "pako-checkpoint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);
        _options = SyncOptions.From(PairedConfig(), new DesktopOptions { Enabled = true });
    }

    public async Task DisposeAsync()
    {
        foreach (var db in _contexts) await db.DisposeAsync();
        await _cloud.DisposeAsync();
        try { Directory.Delete(_dataDir, true); } catch (IOException) { }
    }

    private Dictionary<string, string?> PairedSettings() => new()
    {
        ["Sync:CloudUrl"] = "http://localhost/",
        ["Sync:HomeId"] = _home.ToString(),
        ["Sync:HomeToken"] = _token,
        ["Sync:LocalCompanyId"] = _c.Id.ToString(),
        ["Sync:CloudCompanyId"] = _cloudCompany.ToString(),
        ["Sync:PairedAt"] = PairedAt.ToString("O"),
    };

    private IConfiguration PairedConfig() => new ConfigurationBuilder().AddInMemoryCollection(PairedSettings()).Build();

    private PakoDbContext HomeDb(ISyncSide? side = null, string? applicationName = null)
    {
        var cs = applicationName is null
            ? _homeCs
            : new NpgsqlConnectionStringBuilder(_homeCs) { ApplicationName = applicationName }.ConnectionString;
        var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(cs).Options, null, side);
        _contexts.Add(db);
        return db;
    }

    private PakoDbContext CloudDb() => new(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_cloudCs).Options);

    private StockCo HomeCo() => new()
    {
        Db = HomeDb(ISyncSide.Home(_home)), Id = _c.Id, UserId = _c.UserId, Customer = _c.Customer, Vendor = _c.Vendor, S18 = _c.S18, B18 = _c.B18,
        Laptop = _c.Laptop, MainWarehouse = _c.MainWarehouse, ShopWarehouse = _c.ShopWarehouse,
    };

    private EpochWitness Witness() => new(_dataDir);

    private SyncUploader Uploader(string? applicationName = null)
    {
        var db = HomeDb(applicationName: applicationName);
        var http = new HttpClient(_cloud.Server.CreateHandler()) { BaseAddress = new Uri("http://localhost/") };
        return new SyncUploader(db, new HomeEpochs(db, Witness()), new IdTranslator(db), new SyncCloudClient(http, _options), Witness(),
            NullLogger<SyncUploader>.Instance);
    }

    private async Task DrainAsync(SyncUploader? uploader = null)
    {
        uploader ??= Uploader();
        for (var i = 0; i < 300; i++)
        {
            var result = await uploader.RunOnceAsync();
            Assert.True(result.Error is null, result.Error);
            if (result.Sent == 0 && !result.More && !await HomeDb().SyncOutbox.AnyAsync(r => r.AckedAt == null && r.SupersededAt == null)) return;
            if (result.Sent == 0 && !result.More) await Task.Delay(100);
        }
        Assert.Fail("The outbox did not drain.");
    }

    private Task ReceiveAsync(decimal quantity, Guid? itemId = null) =>
        PostDocumentAsync(HomeCo(), new SaveStockDocumentRequest(StockDocumentType.Receipt, Mar5, _main,
            new List<StockDocumentLineRequest> { new(itemId ?? _c.Laptop, quantity, 100m) }, PartnerId: _c.Vendor));

    private Task<bool> RequestAsync(DateOnly? on = null) => CheckpointJob.RequestAsync(HomeDb(), on);

    private Task<SyncLink> LinkAsync() => HomeDb().SyncLinks.AsNoTracking().SingleAsync();

    private Task<List<SyncOutboxRow>> OutboxAsync() => HomeDb().SyncOutbox.AsNoTracking().OrderBy(r => r.Id).ToListAsync();

    private async Task<SyncOutboxRow> CheckpointRowAsync() =>
        (await OutboxAsync()).Where(r => r.Kind == SyncEventKind.Checkpoint && r.SupersededAt == null).OrderByDescending(r => r.Id).First();

    private static CheckpointPayload Payload(SyncOutboxRow row) => JsonSerializer.Deserialize<CheckpointPayload>(row.Payload, Web)!;

    private async Task<decimal> LocalOnHandAsync(Guid? itemId = null)
    {
        var db = HomeDb();
        var item = itemId ?? _c.Laptop;
        return await (from b in db.StockBalances
                      join l in db.StockLocations on b.LocationId equals l.Id
                      where l.WarehouseId == _main && b.ItemId == item && l.Usage == LocationUsage.Internal
                      select b.Quantity).SumAsync();
    }

    private async Task<decimal?> MirrorAsync(Guid? cloudItem = null, string lot = "")
    {
        await using var db = CloudDb();
        var item = cloudItem ?? _cloudItem;
        return await db.MirrorStockBalances
            .Where(b => b.HomeId == _home && b.WarehouseId == _cloudWarehouse && b.ItemId == item && b.LotKey == lot)
            .Select(b => (decimal?)b.Quantity).SingleOrDefaultAsync();
    }

    private async Task<List<SyncDiscrepancy>> MismatchesAsync()
    {
        await using var db = CloudDb();
        return await db.SyncDiscrepancies.AsNoTracking().Where(d => d.HomeId == _home && d.Kind == DiscrepancyKind.CheckpointMismatch).ToListAsync();
    }

    private static CheckpointRow Row(Guid warehouse, Guid item, decimal quantity, string lot = "") => new(warehouse, item, lot, quantity);

    [Fact]
    public void Comparer_Equal_NoDifferences()
    {
        var w = Guid.NewGuid();
        var i = Guid.NewGuid();
        var home = new[] { Row(w, i, 5m), Row(w, i, 2.5m, "L1"), Row(w, i, 0.5m, "L1") };
        var mirror = new[] { Row(w, i, 5.0000m), Row(w, i, 3m, "L1") };

        Assert.Empty(CheckpointComparer.Compare(home, mirror));
        Assert.Empty(CheckpointComparer.Compare([], []));
    }

    [Fact]
    public void Comparer_MissingRowCountsAsZero()
    {
        var w = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var home = new[] { Row(w, a, 4m), Row(w, c, 1.0001m), Row(w, c, 0m, "Z") };
        var mirror = new[] { Row(w, b, 7m), Row(w, c, 1m), Row(w, a, 0m, "L9") };

        var differences = CheckpointComparer.Compare(home, mirror);

        Assert.Equal(3, differences.Count);
        Assert.Contains(new CheckpointComparer.Difference(w, a, "", 4m, 0m), differences);
        Assert.Contains(new CheckpointComparer.Difference(w, b, "", 0m, 7m), differences);
        Assert.Contains(new CheckpointComparer.Difference(w, c, "", 1.0001m, 1m), differences);
    }

    [Fact]
    public void Ingest_CheckpointPayload_Validated()
    {
        SyncEventsRequest Batch(string payload) => new(Guid.NewGuid(), Guid.NewGuid(),
            [new SyncEventDto(Guid.NewGuid(), 1, "Checkpoint", DateTimeOffset.UtcNow, JsonDocument.Parse(payload).RootElement.Clone())]);

        var parsed = Assert.Single(SyncIngest.Parse(Batch($"{{\"v\":1,\"rows\":[{{\"warehouseId\":\"{Guid.NewGuid()}\",\"itemId\":\"{Guid.NewGuid()}\",\"lotNumber\":\"L1\",\"quantity\":2.5}}]}}")));
        Assert.Equal(2.5m, Assert.Single(Assert.IsType<CheckpointPayload>(parsed.Payload).Rows).Quantity);
        Assert.Equal(SyncIngest.PayloadInvalid, Assert.Throws<SyncBatchInvalidException>(() => SyncIngest.Parse(Batch("{\"v\":1}"))).Code);
        Assert.Equal(SyncIngest.PayloadInvalid, Assert.Throws<SyncBatchInvalidException>(() =>
            SyncIngest.Parse(Batch($"{{\"v\":1,\"rows\":[{{\"warehouseId\":\"{Guid.Empty}\",\"itemId\":\"{Guid.NewGuid()}\",\"lotNumber\":\"\",\"quantity\":1}}]}}"))).Code);
    }

    [Fact]
    public async Task Checkpoint_AfterLostEvent_FlagsItem_DoesNotCorrect()
    {
        await ReceiveAsync(5m);
        await DrainAsync();
        Assert.Equal(105m, await MirrorAsync());

        await ReceiveAsync(3m);
        var lost = (await OutboxAsync()).Single(r => r.Seq == null && r.SupersededAt == null);
        await HomeDb().SyncOutbox.Where(r => r.Id == lost.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.SupersededAt, DateTimeOffset.UtcNow));

        Assert.True(await RequestAsync());
        await DrainAsync();

        var mismatch = Assert.Single(await MismatchesAsync());
        Assert.Equal(_cloudWarehouse, mismatch.WarehouseId);
        Assert.Equal(_cloudItem, mismatch.ItemId);
        Assert.Null(mismatch.LotNumber);
        Assert.Equal(108m, mismatch.HomeQuantity);
        Assert.Equal(105m, mismatch.MirrorQuantity);
        Assert.Equal((await CheckpointRowAsync()).Seq, mismatch.AsOfSeq);
        Assert.Equal((await LinkAsync()).CurrentEpochId, mismatch.EpochId);
        Assert.Equal(_cloudCompany, mismatch.CompanyId);
        Assert.Null(mismatch.AcknowledgedAt);
        Assert.Equal(105m, await MirrorAsync());
    }

    [Fact]
    public async Task Checkpoint_Matching_WritesNothing()
    {
        await ReceiveAsync(2m);
        await DrainAsync();
        Assert.True(await RequestAsync());
        await DrainAsync();

        var checkpoint = await CheckpointRowAsync();
        Assert.NotNull(checkpoint.AckedAt);
        Assert.Equal(102m, Assert.Single(Payload(checkpoint).Rows).Quantity);
        Assert.Empty(await MismatchesAsync());
        await using var db = CloudDb();
        Assert.NotNull((await db.SyncReceivedEvents.SingleAsync(e => e.EventId == checkpoint.EventId)).AppliedAt);
    }

    [Fact]
    public async Task Checkpoint_PayloadMatchesBalancesAtItsSeq()
    {
        await ReceiveAsync(10m);
        await DrainAsync();
        await ReceiveAsync(4m);
        Assert.True(await RequestAsync());
        var before = await LocalOnHandAsync();
        Assert.Equal(114m, before);

        const string app = "pako-checkpoint-sequencer";
        await using var blocker = new NpgsqlConnection(_homeCs);
        await blocker.OpenAsync();
        await using var hold = await blocker.BeginTransactionAsync();
        await using (var lockLink = new NpgsqlCommand("SELECT 1 FROM sync_link FOR UPDATE", blocker, hold))
        {
            await lockLink.ExecuteScalarAsync();
        }

        var round = Task.Run(() => Uploader(app).RunOnceAsync());
        await WaitUntilBlockedAsync(app, round);
        await InvoiceAsync(HomeCo(), _c.Laptop, Mar5, 6, 354m);
        await hold.RollbackAsync();
        var result = await round;
        Assert.Null(result.Error);

        var rows = await OutboxAsync();
        var checkpoint = rows.Single(r => r.Kind == SyncEventKind.Checkpoint);
        Assert.Equal(before, Payload(checkpoint).Rows.Single(r => r.ItemId == _c.Laptop && r.WarehouseId == _main && r.LotNumber == "").Quantity);
        var sale = rows.Last(r => r.Kind == SyncEventKind.StockPosted);
        Assert.True(sale.Seq is null || sale.Seq > checkpoint.Seq);
        Assert.All(rows.Where(r => r.Id != sale.Id && r.Kind == SyncEventKind.StockPosted && r.SupersededAt == null), r => Assert.True(r.Seq < checkpoint.Seq));

        await DrainAsync();
        Assert.True((await OutboxAsync()).Single(r => r.Id == sale.Id).Seq > checkpoint.Seq);
        Assert.Empty(await MismatchesAsync());
        Assert.Equal(108m, await LocalOnHandAsync());
        Assert.Equal(108m, await MirrorAsync());
    }

    private async Task WaitUntilBlockedAsync(string applicationName, Task running)
    {
        await using var probe = new NpgsqlConnection(_homeCs);
        await probe.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (running.IsCompleted)
            {
                await running;
                throw new InvalidOperationException("The upload round finished without waiting on the sync_link row lock.");
            }
            await using var cmd = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE application_name = @a AND wait_event_type = 'Lock' AND query ILIKE '%sync_link%'", probe);
            cmd.Parameters.AddWithValue("a", applicationName);
            if ((long)(await cmd.ExecuteScalarAsync())! > 0) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("The sequencing never reached the sync_link update.");
    }

    private async Task AddZeroRowsAsync(int count)
    {
        var payload = JsonSerializer.Serialize(new StockPostedPayload(1, "StockDocument", Guid.NewGuid(), null, Mar5,
            [new MoveLine(Guid.CreateVersion7(), _c.Laptop, _main, "", 0m, "Receipt")]), Web);
        var db = HomeDb();
        db.SyncOutbox.AddRange(Enumerable.Range(0, count).Select(_ => new SyncOutboxRow
        {
            EventId = Guid.CreateVersion7(), CompanyId = _c.Id, Kind = SyncEventKind.StockPosted, Payload = payload, CreatedAt = DateTimeOffset.UtcNow,
        }));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Checkpoint_SequencedLast_AfterEveryVisibleRow_IgnoresBatchCap()
    {
        await DrainAsync();
        var before = (await LinkAsync()).NextSeq;
        await AddZeroRowsAsync(125);
        Assert.True(await RequestAsync());
        await AddZeroRowsAsync(125);

        var first = await Uploader().RunOnceAsync();

        Assert.Null(first.Error);
        Assert.Equal(SyncUploader.BatchSize, first.Sent);
        Assert.True(first.More);
        var rows = (await OutboxAsync()).Where(r => r.SupersededAt == null && (r.Seq == null || r.Seq >= before)).ToList();
        var checkpoint = rows.Single(r => r.Kind == SyncEventKind.Checkpoint);
        var stock = rows.Where(r => r.Kind == SyncEventKind.StockPosted).ToList();
        Assert.Equal(250, stock.Count);
        Assert.All(stock, r => Assert.True(r.Seq < checkpoint.Seq));
        Assert.Equal(before + 250, checkpoint.Seq);
        Assert.Equal(before + 251, (await LinkAsync()).NextSeq);
        Assert.Equal((checkpoint.EpochId!.Value, checkpoint.Seq!.Value), Witness().Read());

        await DrainAsync();
        Assert.Empty(await MismatchesAsync());
    }

    [Fact]
    public async Task Checkpoint_LotItem_NoFalseMismatch()
    {
        var milk = await AddItemAsync(_c, 21, "Milk");
        var location = (await HomeDb().StockLocations.AsNoTracking().SingleAsync(l => l.WarehouseId == _main && l.Usage == LocationUsage.Internal)).Id;
        var cloudMilk = Guid.NewGuid();
        var db = HomeDb();
        var l1 = new Lot { Id = Guid.NewGuid(), CompanyId = _c.Id, ItemId = milk.Id, Number = "L1" };
        var l2 = new Lot { Id = Guid.NewGuid(), CompanyId = _c.Id, ItemId = milk.Id, Number = "L2" };
        db.Lots.AddRange(l1, l2);
        db.StockBalances.Add(new StockBalance { CompanyId = _c.Id, ItemId = milk.Id, LocationId = location, Quantity = 10m });
        db.LotBalances.AddRange(
            new LotBalance { CompanyId = _c.Id, ItemId = milk.Id, LotId = l1.Id, LocationId = location, Quantity = 4m },
            new LotBalance { CompanyId = _c.Id, ItemId = milk.Id, LotId = l2.Id, LocationId = location, Quantity = 3m });
        db.SyncIdMaps.Add(new SyncIdMap { EntityType = IdTranslator.ItemEntity, LocalId = milk.Id, CloudId = cloudMilk, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        await DrainAsync();
        Assert.True(await RequestAsync());
        await DrainAsync();

        Assert.Equal(4m, await MirrorAsync(cloudMilk, "L1"));
        Assert.Equal(3m, await MirrorAsync(cloudMilk, "L2"));
        Assert.Equal(3m, await MirrorAsync(cloudMilk));
        var rows = Payload(await CheckpointRowAsync()).Rows.Where(r => r.ItemId == milk.Id).OrderBy(r => r.LotNumber).ToList();
        Assert.Equal(["", "L1", "L2"], rows.Select(r => r.LotNumber));
        Assert.Empty(await MismatchesAsync());
    }

    [Fact]
    public async Task Checkpoint_UnmappedItem_HoldsQueue()
    {
        await DrainAsync();
        var stranger = await AddItemAsync(_c, 77, "Unmapped");
        var location = (await HomeDb().StockLocations.AsNoTracking().SingleAsync(l => l.WarehouseId == _main && l.Usage == LocationUsage.Internal)).Id;
        var db = HomeDb();
        db.StockBalances.Add(new StockBalance { CompanyId = _c.Id, ItemId = stranger.Id, LocationId = location, Quantity = 2m });
        await db.SaveChangesAsync();
        Assert.True(await RequestAsync());

        var result = await Uploader().RunOnceAsync();

        Assert.Equal(IdTranslator.UnmappedItem + "77", result.Error);
        var checkpoint = await CheckpointRowAsync();
        Assert.NotNull(checkpoint.Seq);
        Assert.Null(checkpoint.AckedAt);
        Assert.Contains(Payload(checkpoint).Rows, r => r.ItemId == stranger.Id);
        await using var cloud = CloudDb();
        Assert.False(await cloud.SyncReceivedEvents.AnyAsync(e => e.EventId == checkpoint.EventId));
    }

    [Fact]
    public async Task Checkpoint_FiveThousandRows_OneOutboxRow_Applied()
    {
        var location = (await HomeDb().StockLocations.AsNoTracking().SingleAsync(l => l.WarehouseId == _main && l.Usage == LocationUsage.Internal)).Id;
        var db = HomeDb();
        var items = Enumerable.Range(0, 5000).Select(i => new Item
        {
            Id = Guid.NewGuid(), CompanyId = _c.Id, Code = 1000 + i, Name = $"Item {i}", Unit = "pc", Type = ItemType.Goods, TrackInventory = true,
        }).ToList();
        db.Items.AddRange(items);
        db.StockBalances.AddRange(items.Select((item, i) => new StockBalance { CompanyId = _c.Id, ItemId = item.Id, LocationId = location, Quantity = i + 1.25m }));
        db.SyncIdMaps.AddRange(items.Select(item => new SyncIdMap
        {
            EntityType = IdTranslator.ItemEntity, LocalId = item.Id, CloudId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow
        }));
        await db.SaveChangesAsync();

        await DrainAsync();
        Assert.True(await RequestAsync());
        await DrainAsync();

        var checkpoints = (await OutboxAsync()).Where(r => r.Kind == SyncEventKind.Checkpoint).ToList();
        var row = Assert.Single(checkpoints);
        Assert.Equal(5001, Payload(row).Rows.Count);
        var bytes = System.Text.Encoding.UTF8.GetByteCount(row.Payload);
        output.WriteLine($"Checkpoint payload for 5001 rows: {bytes} bytes");
        Assert.True(bytes * 2 < SyncIngest.MaxBodyBytes);
        Assert.NotNull(row.AckedAt);
        Assert.Empty(await MismatchesAsync());
    }

    private MirrorApplier CloudApplier(PakoDbContext db, Guid epochId) => new(db, _cloudCompany, _home, epochId);

    private async Task<Guid> CloudEpochAsync()
    {
        var epochId = Guid.CreateVersion7();
        await using var db = CloudDb();
        db.SyncHomeEpochs.Add(new SyncHomeEpoch { EpochId = epochId, CompanyId = _cloudCompany, HomeId = _home, Reason = "first", OpenedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        return epochId;
    }

    private async Task MirrorRowAsync(Guid warehouse, Guid item, decimal quantity, string lot = "")
    {
        await using var db = CloudDb();
        db.MirrorStockBalances.Add(new MirrorStockBalance
        {
            HomeId = _home, WarehouseId = warehouse, ItemId = item, LotKey = lot, CompanyId = _cloudCompany, Quantity = quantity, AsOfSeq = 1, UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static IngestEvent CheckpointEvent(long seq, params CheckpointRow[] rows) =>
        new(Guid.CreateVersion7(), seq, SyncEventKind.Checkpoint, "hash", new CheckpointPayload(1, rows));

    [Fact]
    public async Task Checkpoint_ScopeIsWarehousesHomedHere_MissingBothWays()
    {
        var epoch = await CloudEpochAsync();
        var movedAway = Guid.NewGuid();
        await using (var db = CloudDb())
        {
            db.Warehouses.Add(new Warehouse { Id = movedAway, CompanyId = _cloudCompany, Code = "OLD", Name = "Old" });
            await db.SaveChangesAsync();
        }
        var onlyMirror = Guid.NewGuid();
        var onlyHome = Guid.NewGuid();
        var same = Guid.NewGuid();
        await MirrorRowAsync(_cloudWarehouse, onlyMirror, 6m);
        await MirrorRowAsync(_cloudWarehouse, same, 2m, "L1");
        await MirrorRowAsync(movedAway, same, 50m);

        await using (var db = CloudDb())
        {
            var result = await CloudApplier(db, epoch).ApplyAsync(CheckpointEvent(7,
                Row(_cloudWarehouse, onlyHome, 3m), Row(_cloudWarehouse, same, 2m, "L1"), Row(movedAway, same, 9m), Row(Guid.NewGuid(), same, 1m)), default);
            Assert.True(result.Handled);
            Assert.Null(result.Refusal);
        }

        var mismatches = (await MismatchesAsync()).OrderBy(d => d.HomeQuantity).ToList();
        Assert.Equal(2, mismatches.Count);
        Assert.Equal((onlyMirror, 0m, 6m), (mismatches[0].ItemId!.Value, mismatches[0].HomeQuantity!.Value, mismatches[0].MirrorQuantity!.Value));
        Assert.Equal((onlyHome, 3m, 0m), (mismatches[1].ItemId!.Value, mismatches[1].HomeQuantity!.Value, mismatches[1].MirrorQuantity!.Value));
        Assert.All(mismatches, d => Assert.Equal((epoch, 7L, _cloudWarehouse), (d.EpochId!.Value, d.AsOfSeq!.Value, d.WarehouseId!.Value)));
        await using var check = CloudDb();
        Assert.Equal(58m, await check.MirrorStockBalances.Where(b => b.HomeId == _home).SumAsync(b => b.Quantity));
    }

    [Fact]
    public async Task Checkpoint_PersistingMismatch_OneOpenRow_AcknowledgedStaysUntilQuantitiesChange()
    {
        var epoch = await CloudEpochAsync();
        var item = Guid.NewGuid();
        await MirrorRowAsync(_cloudWarehouse, item, 1m, "L1");

        async Task CheckpointAsync(long seq, decimal home)
        {
            await using var db = CloudDb();
            await CloudApplier(db, epoch).ApplyAsync(CheckpointEvent(seq, Row(_cloudWarehouse, item, home, "L1")), default);
        }

        await CheckpointAsync(4, 5m);
        await CheckpointAsync(4, 5m);
        await CheckpointAsync(9, 5m);
        var open = Assert.Single(await MismatchesAsync());
        Assert.Equal((9L, 5m, 1m, "L1"), (open.AsOfSeq!.Value, open.HomeQuantity!.Value, open.MirrorQuantity!.Value, open.LotNumber));
        Assert.Null(open.AcknowledgedAt);

        await using (var db = CloudDb())
        {
            await db.SyncDiscrepancies.Where(d => d.Id == open.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.AcknowledgedAt, DateTimeOffset.UtcNow));
        }
        await CheckpointAsync(12, 5m);
        var acknowledged = Assert.Single(await MismatchesAsync());
        Assert.NotNull(acknowledged.AcknowledgedAt);
        Assert.Equal(9L, acknowledged.AsOfSeq);

        await CheckpointAsync(15, 6m);
        await CheckpointAsync(18, 7m);
        var rows = await MismatchesAsync();
        Assert.Equal(2, rows.Count);
        var reopened = Assert.Single(rows, d => d.AcknowledgedAt is null);
        Assert.Equal((18L, 7m), (reopened.AsOfSeq!.Value, reopened.HomeQuantity!.Value));
        Assert.Contains("18", reopened.Detail);
    }

    [Fact]
    public async Task Checkpoint_Detail_InvariantCulture()
    {
        var epoch = await CloudEpochAsync();
        var item = Guid.NewGuid();
        await MirrorRowAsync(_cloudWarehouse, item, 1m);
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            await using var db = CloudDb();
            await CloudApplier(db, epoch).ApplyAsync(CheckpointEvent(3, Row(_cloudWarehouse, item, 2.5m)), default);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }

        Assert.Contains("counts 2.5,", Assert.Single(await MismatchesAsync()).Detail);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly TimeZoneInfo PlusOne = TimeZoneInfo.CreateCustomTimeZone("Test+1", TimeSpan.FromHours(1), "Test+1", "Test+1");

    [Fact]
    public void Schedule_DueAtTwoLocal_OncePerLocalDay()
    {
        var day = new DateOnly(2026, 12, 9);
        Assert.Null(CheckpointJob.DueOn(new DateTimeOffset(2026, 12, 9, 0, 59, 0, TimeSpan.Zero), PlusOne, new DateOnly(2026, 12, 8)));
        Assert.Equal(day, CheckpointJob.DueOn(new DateTimeOffset(2026, 12, 9, 1, 0, 0, TimeSpan.Zero), PlusOne, new DateOnly(2026, 12, 8)));
        Assert.Null(CheckpointJob.DueOn(new DateTimeOffset(2026, 12, 9, 1, 0, 0, TimeSpan.Zero), PlusOne, day));
        Assert.Equal(day, CheckpointJob.DueOn(new DateTimeOffset(2026, 12, 9, 15, 0, 0, TimeSpan.Zero), PlusOne, new DateOnly(2026, 12, 1)));
        Assert.Equal(day, CheckpointJob.DueOn(new DateTimeOffset(2026, 12, 9, 15, 0, 0, TimeSpan.Zero), PlusOne, null));
        var plusFour = TimeZoneInfo.CreateCustomTimeZone("Test+4", TimeSpan.FromHours(4), "Test+4", "Test+4");
        Assert.Equal(new DateOnly(2026, 12, 11), CheckpointJob.DueOn(new DateTimeOffset(2026, 12, 10, 22, 30, 0, TimeSpan.Zero), plusFour, day));
    }

    private CheckpointJob Job(TimeProvider clock)
    {
        var services = new ServiceCollection().AddScoped(_ => HomeDb()).BuildServiceProvider();
        return new CheckpointJob(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<CheckpointJob>.Instance, clock, PlusOne);
    }

    private async Task<int> PendingAsync() =>
        await HomeDb().SyncOutbox.CountAsync(r => r.Kind == SyncEventKind.Checkpoint && r.Seq == null && r.SupersededAt == null);

    [Fact]
    public async Task Job_MissedTwoAm_RunsAtStart_OncePerDay_NeverTwoPending()
    {
        await DrainAsync();
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 9, 0, 30, 0, TimeSpan.Zero));
        var job = Job(clock);

        Assert.False(await job.RunOnceAsync(default));
        Assert.Equal(0, await PendingAsync());

        clock.Now = new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);
        Assert.True(await job.RunOnceAsync(default));
        Assert.Equal(1, await PendingAsync());
        Assert.Equal(new DateOnly(2026, 12, 9), (await LinkAsync()).LastCheckpointOn);
        Assert.False(await job.RunOnceAsync(default));
        Assert.False(await Job(clock).RunOnceAsync(default));
        Assert.Equal(1, await PendingAsync());

        Assert.False(await RequestAsync());
        Assert.Equal(1, await PendingAsync());

        clock.Now = new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero);
        Assert.False(await job.RunOnceAsync(default));
        Assert.Equal(1, await PendingAsync());
        Assert.Equal(new DateOnly(2026, 12, 10), (await LinkAsync()).LastCheckpointOn);

        await DrainAsync();
        Assert.Equal(0, await PendingAsync());
        clock.Now = new DateTimeOffset(2026, 12, 11, 1, 0, 0, TimeSpan.Zero);
        Assert.True(await job.RunOnceAsync(default));
        Assert.Equal(1, await PendingAsync());
    }

    [Fact]
    public async Task Request_Concurrent_NeverTwoPending()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => RequestAsync())));

        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(1, await PendingAsync());
        var row = await CheckpointRowAsync();
        Assert.Equal(_c.Id, row.CompanyId);
        Assert.Null(row.EpochId);
    }

    private sealed class LocalPortFromHeader : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (int.TryParse(context.Request.Headers[PortHeader], out var port)) context.Connection.LocalPort = port;
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private WebApplicationFactory<Program> Desktop(bool enabled = true, bool paired = true) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", _homeCs);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("BackgroundJobs:Enabled", "false");
            if (enabled)
            {
                b.UseSetting("Desktop:Enabled", "true");
                b.UseSetting("Desktop:LaunchSecret", Secret);
                b.UseSetting("Desktop:TillPort", TillPort.ToString());
                b.UseSetting("Desktop:DataDirectory", _dataDir);
                if (paired) foreach (var (key, value) in PairedSettings()) b.UseSetting(key, value);
            }
            b.ConfigureServices(s => s.AddSingleton<IStartupFilter, LocalPortFromHeader>());
        });

    private static HttpClient Client(WebApplicationFactory<Program> host, Guid? userId, bool till = false)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (!till) client.DefaultRequestHeaders.Add("Cookie", $"{LaunchSecretMiddleware.CookieName}={Secret}");
        if (till) client.DefaultRequestHeaders.Add(PortHeader, TillPort.ToString());
        if (userId is { } id)
        {
            var token = host.Services.GetRequiredService<IJwtTokenService>().GenerateToken(new AppUser { Id = id, Email = $"{id:N}@example.com" });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private async Task<Guid> MemberAsync(MembershipRole role)
    {
        var userId = Guid.NewGuid();
        var db = HomeDb();
        db.Memberships.Add(Membership.ForCompany(userId, _c.Id, role));
        await db.SaveChangesAsync();
        return userId;
    }

    [Fact]
    public async Task DesktopRebase_NonAdmin_403()
    {
        using var host = Desktop();
        var viewer = await MemberAsync(MembershipRole.ClientViewer);
        var stranger = Guid.NewGuid();
        var viewerClient = Client(host, viewer);
        var epochBefore = (await LinkAsync()).CurrentEpochId;
        Assert.NotNull(epochBefore);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.PostAsync("/api/desktop/sync/rebase", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(host, stranger).PostAsync("/api/desktop/sync/rebase", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(host, viewer).PostAsync("/api/desktop/sync/checkpoint", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(host, null).PostAsync("/api/desktop/sync/rebase", null)).StatusCode);

        Assert.Equal(epochBefore, (await LinkAsync()).CurrentEpochId);
        Assert.Equal(0, await PendingAsync());
    }

    [Fact]
    public async Task DesktopRebase_OpensManualEpoch()
    {
        using var host = Desktop();
        var admin = Client(host, _c.UserId);
        var before = (await LinkAsync()).CurrentEpochId;
        Assert.NotNull(before);

        var response = await admin.PostAsync("/api/desktop/sync/rebase", null);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var link = await LinkAsync();
        Assert.NotNull(link.CurrentEpochId);
        Assert.NotEqual(before, link.CurrentEpochId);
        var rebase = (await OutboxAsync()).Single(r => r.Kind == SyncEventKind.Rebase && r.EpochId == link.CurrentEpochId);
        Assert.Equal(1, rebase.Seq);
        Assert.Equal(HomeEpochs.Manual, JsonSerializer.Deserialize<RebasePayload>(rebase.Payload, Web)!.Reason);
        Assert.Equal((link.CurrentEpochId!.Value, 1L), Witness().Read());
    }

    [Fact]
    public async Task DesktopRebase_UploadRunning_409_SyncUploadBusy()
    {
        using var host = Desktop();
        var admin = Client(host, _c.UserId);
        var before = (await LinkAsync()).CurrentEpochId;
        await using var upload = new Npgsql.NpgsqlConnection(_homeCs);
        await upload.OpenAsync();
        await using (var take = new Npgsql.NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended(@key, 0))", upload))
        {
            take.Parameters.AddWithValue("key", SyncLockKeys.Upload(_home));
            await take.ExecuteScalarAsync();
        }

        var response = await admin.PostAsync("/api/desktop/sync/rebase", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(SyncUploader.Busy, body.RootElement.GetProperty("code").GetString());
        Assert.Equal(before, (await LinkAsync()).CurrentEpochId);
    }

    [Fact]
    public async Task DesktopCheckpoint_Admin_InsertsOnePending_Idempotent()
    {
        using var host = Desktop();
        var admin = Client(host, _c.UserId);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync("/api/desktop/sync/checkpoint", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync("/api/desktop/sync/checkpoint", null)).StatusCode);

        Assert.Equal(1, await PendingAsync());
        Assert.Equal("{}", (await CheckpointRowAsync()).Payload.Replace(" ", ""));
    }

    [Fact]
    public async Task DesktopCheckpointAndRebase_Unpaired_409()
    {
        using var host = Desktop(paired: false);
        var admin = Client(host, _c.UserId);

        var checkpoint = await admin.PostAsync("/api/desktop/sync/checkpoint", null);
        var rebase = await admin.PostAsync("/api/desktop/sync/rebase", null);

        Assert.Equal(HttpStatusCode.Conflict, checkpoint.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, rebase.StatusCode);
        using var doc = JsonDocument.Parse(await rebase.Content.ReadAsStringAsync());
        Assert.Equal("SyncNotPaired", doc.RootElement.GetProperty("code").GetString());
        Assert.Equal(0, await PendingAsync());
        Assert.Null((await LinkAsync()).CurrentEpochId);
    }

    [Fact]
    public async Task DesktopCheckpointAndRebase_RefusedOnTillPort()
    {
        using var host = Desktop();
        var till = Client(host, _c.UserId, till: true);
        var before = (await LinkAsync()).CurrentEpochId;
        Assert.NotNull(before);

        Assert.Equal(HttpStatusCode.Forbidden, (await till.PostAsync("/api/desktop/sync/checkpoint", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await till.PostAsync("/api/desktop/sync/rebase", null)).StatusCode);

        Assert.Equal(0, await PendingAsync());
        Assert.Equal(before, (await LinkAsync()).CurrentEpochId);
    }

    [Fact]
    public async Task DesktopCheckpointAndRebase_HiddenWhenDesktopDisabled()
    {
        using var host = Desktop(enabled: false);
        var admin = Client(host, _c.UserId);

        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync("/api/desktop/sync/checkpoint", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync("/api/desktop/sync/rebase", null)).StatusCode);
        Assert.Equal(0, await PendingAsync());
    }

    private async Task<(HttpClient Client, Guid CompanyId, Guid HomeId)> CloudOwnerAsync()
    {
        var client = _cloud.CreateClient();
        var registered = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest($"owner-{Guid.NewGuid():N}@example.com", "Passw0rd!x"));
        registered.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await registered.Content.ReadFromJsonAsync<AuthResponse>())!.Token);
        var companyId = (await (await client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Sync Co"))).Content.ReadFromJsonAsync<CompanyResponse>())!.Id;
        var home = (await (await client.PostAsJsonAsync($"/api/companies/{companyId}/sync/homes", new CreateHomeRequest("Prizren"))).Content.ReadFromJsonAsync<HomeResponse>())!;
        return (client, companyId, home.Id);
    }

    private async Task<SyncDiscrepancy> DiscrepancyAsync(Guid companyId, Guid homeId, DiscrepancyKind kind, DateTimeOffset detected, bool acknowledged = false)
    {
        var row = new SyncDiscrepancy
        {
            Id = Guid.CreateVersion7(), CompanyId = companyId, HomeId = homeId, Kind = kind, WarehouseId = Guid.NewGuid(), ItemId = Guid.NewGuid(),
            LotNumber = "L1", HomeQuantity = 3m, MirrorQuantity = 2m, AsOfSeq = 11, DetectedAt = detected,
            AcknowledgedAt = acknowledged ? detected.AddMinutes(5) : null, Note = acknowledged ? "auto" : null,
        };
        await using var db = CloudDb();
        db.SyncDiscrepancies.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private static async Task<PaginatedResponse<DiscrepancyResponse>> ListAsync(HttpClient client, Guid companyId, string query = "")
    {
        var response = await client.GetAsync($"/api/companies/{companyId}/sync/discrepancies{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PaginatedResponse<DiscrepancyResponse>>(Web))!;
    }

    [Fact]
    public async Task Discrepancies_Paged_FilterByHomeKindState()
    {
        var (owner, companyId, homeA) = await CloudOwnerAsync();
        var homeB = (await (await owner.PostAsJsonAsync($"/api/companies/{companyId}/sync/homes", new CreateHomeRequest("Peja"))).Content.ReadFromJsonAsync<HomeResponse>())!.Id;
        var (_, otherCompany, otherHome) = await CloudOwnerAsync();
        var t0 = new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero);
        var rows = new List<SyncDiscrepancy>();
        for (var i = 0; i < 5; i++) rows.Add(await DiscrepancyAsync(companyId, homeA, DiscrepancyKind.CheckpointMismatch, t0.AddMinutes(i)));
        rows.Add(await DiscrepancyAsync(companyId, homeA, DiscrepancyKind.RestoreRebase, t0.AddMinutes(10)));
        rows.Add(await DiscrepancyAsync(companyId, homeB, DiscrepancyKind.CheckpointMismatch, t0.AddMinutes(20), acknowledged: true));
        await DiscrepancyAsync(otherCompany, otherHome, DiscrepancyKind.CheckpointMismatch, t0.AddMinutes(30));

        var all = await ListAsync(owner, companyId);
        Assert.Equal(7, all.Total);
        Assert.Equal(rows.OrderByDescending(r => r.DetectedAt).Select(r => r.Id), all.Items.Select(r => r.Id));
        var first = all.Items.Single(r => r.Id == rows[0].Id);
        Assert.Equal(("CheckpointMismatch", homeA, "L1", 3m, 2m, 11L), (first.Kind, first.HomeId, first.LotNumber, first.HomeQuantity!.Value, first.MirrorQuantity!.Value, first.AsOfSeq!.Value));

        var page = await ListAsync(owner, companyId, "?page=2&pageSize=3");
        Assert.Equal((7, 2, 3), (page.Total, page.Page, page.PageSize));
        Assert.Equal(all.Items.Skip(3).Take(3).Select(r => r.Id), page.Items.Select(r => r.Id));
        Assert.Equal(200, (await ListAsync(owner, companyId, "?pageSize=5000")).PageSize);
        Assert.Equal(1, (await ListAsync(owner, companyId, "?page=0")).Page);

        Assert.Equal(6, (await ListAsync(owner, companyId, $"?homeId={homeA}")).Total);
        Assert.Equal(6, (await ListAsync(owner, companyId, "?kind=CheckpointMismatch")).Total);
        Assert.Equal(5, (await ListAsync(owner, companyId, $"?homeId={homeA}&kind=CheckpointMismatch&state=open")).Total);
        var acknowledged = await ListAsync(owner, companyId, "?state=acknowledged");
        Assert.Equal(rows[6].Id, Assert.Single(acknowledged.Items).Id);
        Assert.Equal(6, (await ListAsync(owner, companyId, "?state=open")).Total);
        Assert.Equal(0, (await ListAsync(owner, companyId, $"?homeId={otherHome}")).Total);
        await AssertCodedAsync(await owner.GetAsync($"/api/companies/{companyId}/sync/discrepancies?kind=Nope"), "SyncDiscrepancyKindInvalid");
        await AssertCodedAsync(await owner.GetAsync($"/api/companies/{companyId}/sync/discrepancies?state=closed"), "SyncDiscrepancyStateInvalid");
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync($"/api/companies/{otherCompany}/sync/discrepancies")).StatusCode);
    }

    private static async Task AssertCodedAsync(HttpResponseMessage response, string code)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Acknowledge_RecordsUserAndNote()
    {
        var (owner, companyId, homeId) = await CloudOwnerAsync();
        var (other, otherCompany, otherHome) = await CloudOwnerAsync();
        var row = await DiscrepancyAsync(companyId, homeId, DiscrepancyKind.CheckpointMismatch, DateTimeOffset.UtcNow);
        var foreign = await DiscrepancyAsync(otherCompany, otherHome, DiscrepancyKind.CheckpointMismatch, DateTimeOffset.UtcNow);

        await AssertCodedAsync(await owner.PostAsJsonAsync($"/api/companies/{companyId}/sync/discrepancies/{row.Id}/acknowledge",
            new AcknowledgeRequest(new string('x', 1001))), "SyncNoteTooLong");

        var response = await owner.PostAsJsonAsync($"/api/companies/{companyId}/sync/discrepancies/{row.Id}/acknowledge", new AcknowledgeRequest("counted again, PC is right"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<DiscrepancyResponse>(Web))!;
        Assert.Equal(row.Id, body.Id);
        Assert.NotNull(body.AcknowledgedAt);
        Assert.Equal("counted again, PC is right", body.Note);
        Assert.False(string.IsNullOrEmpty(body.AcknowledgedBy));
        await using (var db = CloudDb())
        {
            var stored = await db.SyncDiscrepancies.SingleAsync(d => d.Id == row.Id);
            Assert.NotNull(stored.AcknowledgedByUserId);
            Assert.Equal(body.AcknowledgedAt, stored.AcknowledgedAt);
            Assert.Equal(body.AcknowledgedBy, (await db.Users.SingleAsync(u => u.Id == stored.AcknowledgedByUserId)).Email);
        }

        var again = await owner.PostAsJsonAsync($"/api/companies/{companyId}/sync/discrepancies/{row.Id}/acknowledge", new AcknowledgeRequest("second"));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var second = (await again.Content.ReadFromJsonAsync<DiscrepancyResponse>(Web))!;
        Assert.Equal((body.AcknowledgedAt, body.Note, body.AcknowledgedBy), (second.AcknowledgedAt, second.Note, second.AcknowledgedBy));

        var cross = await owner.PostAsJsonAsync($"/api/companies/{companyId}/sync/discrepancies/{foreign.Id}/acknowledge", new AcknowledgeRequest("x"));
        Assert.Equal(HttpStatusCode.NotFound, cross.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await other.PostAsJsonAsync($"/api/companies/{companyId}/sync/discrepancies/{row.Id}/acknowledge", new AcknowledgeRequest("x"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await owner.PostAsJsonAsync($"/api/companies/{otherCompany}/sync/discrepancies/{foreign.Id}/acknowledge", new AcknowledgeRequest("x"))).StatusCode);
        await using (var db = CloudDb())
        {
            Assert.Null((await db.SyncDiscrepancies.SingleAsync(d => d.Id == foreign.Id)).AcknowledgedAt);
        }
    }

    [Fact]
    public void Fixture_Discrepancies_KindIsDiscrepancyKind()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "apps", "web", "src", "mocks", "sync-discrepancies.json");
        var fixture = JsonSerializer.Deserialize<PaginatedResponse<DiscrepancyResponse>>(File.ReadAllText(path), Web)!;
        Assert.All(fixture.Items, d => Assert.True(Enum.TryParse<DiscrepancyKind>(d.Kind, out _), d.Kind));
    }

    [Fact]
    public void DiscrepancyRoutes_InventoryApprove()
    {
        foreach (var name in new[] { "Discrepancies", "Acknowledge" })
        {
            var method = typeof(Pako.Api.Controllers.SyncAdminController).GetMethod(name)!;
            var attribute = method.GetCustomAttributes(typeof(Pako.Api.Authorization.RequireCompanyAccessAttribute), false)
                .Cast<Pako.Api.Authorization.RequireCompanyAccessAttribute>().Single();
            Assert.Equal(new object[] { false, false, Pako.Domain.Hr.AccessModule.Inventory, true }, attribute.Arguments);
        }
    }
}
