using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Pako.Api.Contracts;
using Pako.Api.Services;
using Pako.Api.Services.Sync;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;
using Pako.Infrastructure;
using Pako.Tests.Chaos;
using Xunit.Abstractions;
using static Pako.Tests.StockReportTestSupport;

namespace Pako.Tests;

[Collection(SyncXminCollection.Name)]
[Trait("Category", "SyncSoak")]
public sealed class SyncSoakTests(ITestOutputHelper output) : SyncScenarioHarness
{
    private const double UploadIngest50kBaselineSeconds = 100;
    private const double Checkpoint20kBaselineSeconds = 0.5;
    private const double NetworkStockPage50kBaselineSeconds = 0.2;
    private const long UploadIngest50kRetainedMaxBytes = 64L * 1024 * 1024;

    private const int StockEvents = 50_000;
    private const int CheckpointItems = 20_000;
    private const int NetworkItems = 10_000;
    private const int NetworkWarehouses = 5;
    private const int OtherWarehouses = 100;
    private const int RaceMoves = 50_000;

    [Fact]
    public void Budget_FactorEnvScalesLimits()
    {
        var baseline = TimeSpan.FromSeconds(10);

        Assert.Equal(TimeSpan.FromSeconds(30), SoakBudget.Time("upload", baseline, null));
        Assert.Equal(TimeSpan.FromSeconds(60), SoakBudget.Time("upload", baseline, "2"));
        Assert.Equal(TimeSpan.FromSeconds(15), SoakBudget.Time("upload", baseline, "0.5"));
        Assert.Equal(TimeSpan.FromSeconds(30), SoakBudget.Time("upload", baseline, "0"));
        Assert.Equal(TimeSpan.FromSeconds(30), SoakBudget.Time("upload", baseline, "-3"));
        Assert.Equal(TimeSpan.FromSeconds(30), SoakBudget.Time("upload", baseline, "fast"));
        Assert.Throws<ArgumentException>(() => SoakBudget.Time(" ", baseline, null));
    }

    private async Task SoakDrainAsync(Site s)
    {
        for (var round = 0; round < 2000; round++)
        {
            UploadResult result;
            await using (var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(s.Cs).Options))
            {
                var uploader = new SyncUploader(db, new HomeEpochs(db, Witness(s)), new IdTranslator(db), new SyncCloudClient(s.Http, s.Options), Witness(s),
                    NullLogger<SyncUploader>.Instance, _clock);
                result = await uploader.RunOnceAsync();
            }
            Assert.True(result.Error is null, result.Error);
            if (result.Sent > 0 || result.More) continue;
            await using (var check = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(s.Cs).Options))
            {
                if (!await check.SyncOutbox.AnyAsync(r => r.AckedAt == null && r.SupersededAt == null)) return;
            }
            await Task.Delay(100);
        }
        Assert.Fail($"The outbox of {s.Name} did not drain.");
    }

    private async Task CaptureAsync(Site s, int events, Func<int, IReadOnlyList<(Guid Item, decimal Quantity)>> lines)
    {
        for (var done = 0; done < events;)
        {
            var c = HomeCo(s);
            await c.Db.Database.OpenConnectionAsync();
            var stock = Stock(c);
            var main = (await stock.DocumentLocationAsync(c.Id, s.Main)).Id;
            var vendor = (await stock.VirtualLocationAsync(c.Id, LocationUsage.Supplier)).Id;
            await c.Db.SaveChangesAsync();
            for (var i = 0; i < 200 && done < events; i++, done++)
            {
                await stock.ApplyAsync(c.Id, Mar5, StockMoveSource.StockDocument, Guid.NewGuid(), $"SOAK-{done}",
                    lines(done).Select(l => new StockService.MoveRequest(l.Item, StockMoveKind.Receipt, vendor, main, l.Quantity, 10m)).ToList());
                await c.Db.SaveChangesAsync();
                c.Db.ChangeTracker.Clear();
            }
            await c.Db.Database.CloseConnectionAsync();
            await c.Db.DisposeAsync();
        }
    }

    private async Task<List<(Guid Home, Guid Cloud)>> MappedItemsAsync(Site s, int count, int firstCode)
    {
        var pairs = Enumerable.Range(0, count).Select(_ => (Home: Guid.NewGuid(), Cloud: Guid.NewGuid())).ToList();
        foreach (var chunk in pairs.Select((p, i) => (p, i)).Chunk(2000))
        {
            await using (var home = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(s.Cs).Options))
            {
                home.Items.AddRange(chunk.Select(x => NewItem(x.p.Home, s.C.Id, firstCode + x.i, s.C.S18)));
                home.SyncIdMaps.AddRange(chunk.Select(x => new SyncIdMap
                {
                    EntityType = IdTranslator.ItemEntity, LocalId = x.p.Home, CloudId = x.p.Cloud, CreatedAt = DateTimeOffset.UtcNow,
                }));
                await home.SaveChangesAsync();
            }
            await using var cloud = CloudDb();
            cloud.Items.AddRange(chunk.Select(x => NewItem(x.p.Cloud, _cloudCo.Id, firstCode + x.i, _cloudCo.S18)));
            await cloud.SaveChangesAsync();
        }
        return pairs;
    }

    private async Task CloneAsync(string table, string where, int count, Dictionary<string, string> set)
    {
        var columns = new List<string>();
        await using (var connection = new NpgsqlConnection(_cloudCs))
        {
            await connection.OpenAsync();
            await using var list = new NpgsqlCommand("""
                SELECT column_name FROM information_schema.columns
                WHERE table_schema = current_schema() AND table_name = @table AND is_generated = 'NEVER' AND COALESCE(identity_generation, '') <> 'ALWAYS'
                ORDER BY ordinal_position
                """, connection);
            list.Parameters.AddWithValue("table", table);
            await using var reader = await list.ExecuteReaderAsync();
            while (await reader.ReadAsync()) columns.Add(reader.GetString(0));
        }
        var names = string.Join(", ", columns.Select(c => $"\"{c}\""));
        var values = string.Join(", ", columns.Select(c => set.TryGetValue(c, out var expression) ? expression : $"src.\"{c}\""));
        await ExecAsync(_cloudCs, $"INSERT INTO {table} ({names}) SELECT {values} FROM (SELECT * FROM {table} WHERE {where} LIMIT 1) src CROSS JOIN generate_series(0, {count - 1}) n");
    }

    private static Item NewItem(Guid id, Guid companyId, int code, Guid tax) => new()
    {
        Id = id, CompanyId = companyId, Code = code, Name = $"Soak {code}", Unit = "pc", Type = ItemType.Goods, TrackInventory = true,
        DefaultTaxDefinitionId = tax,
    };

    private static async Task ExecAsync(string cs, string sql, params NpgsqlParameter[] parameters)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 600 };
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    [SoakFact]
    public async Task Soak_50kStockEvents_UploadAndIngest_WithinBudget_MirrorEqualsHome()
    {
        var seeding = Stopwatch.StartNew();
        await CaptureAsync(_a, StockEvents, _ => [(_a.C.Laptop, 1m)]);
        seeding.Stop();
        output.WriteLine($"soak seed {StockEvents} events via capture: {seeding.Elapsed.TotalSeconds:0.000} s");
        Assert.Equal(StockEvents, await HomeDb(_a).SyncOutbox.CountAsync(r => r.AckedAt == null && r.SupersededAt == null));

        var before = GC.GetTotalMemory(forceFullCollection: true);
        var drain = Stopwatch.StartNew();
        await SoakDrainAsync(_a);
        drain.Stop();
        var retained = GC.GetTotalMemory(forceFullCollection: true) - before;

        output.WriteLine(SoakBudget.Within("upload-ingest-50k", TimeSpan.FromSeconds(UploadIngest50kBaselineSeconds), drain.Elapsed));
        output.WriteLine($"soak upload-ingest-50k retained managed bytes after full GC: {retained}");
        Assert.True(retained < UploadIngest50kRetainedMaxBytes, $"{retained} bytes retained");
        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(100m + StockEvents, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
    }

    [SoakFact]
    public async Task Soak_NightlyCheckpoint_20kItems_WithinBudget_NoDiscrepancy()
    {
        var items = await MappedItemsAsync(_a, CheckpointItems, 100_000);
        await CaptureAsync(_a, CheckpointItems / 1000, e => items.Skip(e * 1000).Take(1000).Select((p, i) => (p.Home, (decimal)(i % 7 + 1))).ToList());
        await SoakDrainAsync(_a);

        _clock.Now = new DateTimeOffset(_clock.Now.UtcDateTime.Date.AddDays(1).AddHours(2).AddMinutes(30), TimeSpan.Zero);
        var services = new ServiceCollection().AddScoped(_ => HomeDb(_a)).BuildServiceProvider();
        var job = new CheckpointJob(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<CheckpointJob>.Instance, _clock, TimeZoneInfo.Utc);
        var watch = Stopwatch.StartNew();
        Assert.True(await job.RunOnceAsync(default));
        await SoakDrainAsync(_a);
        watch.Stop();

        output.WriteLine(SoakBudget.Within("checkpoint-20k", TimeSpan.FromSeconds(Checkpoint20kBaselineSeconds), watch.Elapsed));
        await using var cloud = CloudDb();
        var link = await LinkAsync(_a);
        Assert.True(await cloud.SyncReceivedEvents.AnyAsync(e => e.EpochId == link.CurrentEpochId && e.Kind == SyncEventKind.Checkpoint && e.AppliedAt != null));
        Assert.Empty(await cloud.SyncDiscrepancies.AsNoTracking().Where(d => d.HomeId == _a.Id).Select(d => d.Detail).ToListAsync());
        Assert.Equal(CheckpointItems + 2, (await MirrorStockAsync(_a)).Count);
        await AssertMirrorEqualsHomeAsync(_a);
    }

    [SoakFact]
    public async Task Soak_NetworkStock_50kRows_PageWithinBudget_ReadsBalancesNotMoves()
    {
        var warehouses = Enumerable.Range(0, NetworkWarehouses).Select(_ => Guid.NewGuid()).ToArray();
        await using (var cloud = CloudDb())
        {
            cloud.Warehouses.AddRange(warehouses.Select((w, i) => new Warehouse { Id = w, CompanyId = _cloudCo.Id, Code = $"SK{i}", Name = $"Soak {i}" }));
            for (var at = 0; at < NetworkItems; at += 2000)
            {
                cloud.Items.AddRange(Enumerable.Range(at, Math.Min(2000, NetworkItems - at))
                    .Select(i => NewItem(Guid.NewGuid(), _cloudCo.Id, 200_000 + i, _cloudCo.S18)));
                await cloud.SaveChangesAsync();
                cloud.ChangeTracker.Clear();
            }
            cloud.WarehouseHomes.AddRange(warehouses.Select((w, i) => new WarehouseHome
            {
                WarehouseId = w, CompanyId = _cloudCo.Id, HomeId = i % 2 == 0 ? _a.Id : _b.Id, AssignedAt = DateTimeOffset.UtcNow,
            }));
            await cloud.SaveChangesAsync();
        }
        await ExecAsync(_cloudCs, """
            INSERT INTO mirror_stock_balances ("HomeId", "WarehouseId", "ItemId", "LotKey", "CompanyId", "Quantity", "AsOfSeq", "UpdatedAt")
            SELECT h."HomeId", h."WarehouseId", i."Id", '', @company, (i."Code" % 13) - 2, 1, now()
            FROM warehouse_homes h CROSS JOIN items i
            WHERE h."WarehouseId" = ANY(@warehouses) AND i."CompanyId" = @company AND i."Code" >= 200000;
            ANALYZE mirror_stock_balances; ANALYZE items; ANALYZE warehouse_homes; ANALYZE warehouses; ANALYZE stock_balances;
            """, new NpgsqlParameter("company", _cloudCo.Id), new NpgsqlParameter("warehouses", warehouses));

        var recorder = new QueryPlan.Recorder();
        await using var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_cloudCs).AddInterceptors(recorder).Options);
        var watch = Stopwatch.StartNew();
        var (page, total) = await new NetworkStockService(db).PageAsync(_cloudCo.Id, null, null, false, 1, 100, default);
        watch.Stop();

        output.WriteLine(SoakBudget.Within("network-stock-page-50k", TimeSpan.FromSeconds(NetworkStockPage50kBaselineSeconds), watch.Elapsed));
        Assert.Equal(100, page.Count);
        Assert.True(total >= NetworkItems * NetworkWarehouses, total.ToString());
        Assert.InRange(recorder.Commands.Count, 1, 5);
        string[] moveTables = ["stock_moves", "mirror_stock_moves", "sync_outbox", "sync_received_events"];
        var read = new HashSet<string>();
        foreach (var command in recorder.Commands)
        {
            var plan = await QueryPlan.ExplainAsync(db, command);
            output.WriteLine(QueryPlan.Describe(plan));
            read.UnionWith(plan.Where(n => n.Relation is not null).Select(n => n.Relation!));
        }
        Assert.Contains("mirror_stock_balances", read);
        Assert.Contains("stock_balances", read);
        Assert.Empty(read.Intersect(moveTables));
    }

    [SoakFact]
    public async Task Soak_RaceCheckQuery_UsesIndex_NoSeqScan()
    {
        await using (var cloud = CloudDb())
        {
            var c = new StockCo
            {
                Db = cloud, Id = _cloudCo.Id, UserId = _cloudCo.UserId, Customer = _cloudCo.Customer, Vendor = _cloudCo.Vendor, S18 = _cloudCo.S18,
                B18 = _cloudCo.B18, Laptop = _cloudCo.Laptop, MainWarehouse = _cloudCo.MainWarehouse, ShopWarehouse = _cloudCo.ShopWarehouse,
            };
            await BillAsync(c, _cloudCo.Laptop, Mar1, 5, 118m);
        }
        await CloneAsync("warehouses", $"\"Id\" = '{_cloudCo.ShopWarehouse}'", OtherWarehouses, new()
        {
            ["Id"] = "gen_random_uuid()", ["Code"] = "'SOAK' || n", ["Name"] = "'Soak ' || n",
        });
        await CloneAsync("stock_locations", $"\"CompanyId\" = '{_cloudCo.Id}' AND \"Usage\" = '{LocationUsage.Internal}'", OtherWarehouses, new()
        {
            ["Id"] = "gen_random_uuid()",
            ["WarehouseId"] = "(SELECT w.\"Id\" FROM warehouses w WHERE w.\"Code\" = 'SOAK' || n)",
        });
        await CloneAsync("stock_moves", $"\"CompanyId\" = '{_cloudCo.Id}'", RaceMoves, new()
        {
            ["Id"] = "gen_random_uuid()",
            ["ToLocationId"] = $"(SELECT l.\"Id\" FROM stock_locations l JOIN warehouses w ON w.\"Id\" = l.\"WarehouseId\" WHERE w.\"Code\" = 'SOAK' || (n % {OtherWarehouses}))",
        });
        await ExecAsync(_cloudCs, "ANALYZE stock_moves; ANALYZE stock_locations; ANALYZE warehouses; ANALYZE warehouse_homes;");

        var recorder = new QueryPlan.Recorder();
        await using var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_cloudCs).AddInterceptors(recorder).Options);
        await new HomeRegistry(db, TimeProvider.System).HeartbeatAsync(_cloudCo.Id, _a.Id,
            new HeartbeatRequest(DateTimeOffset.UtcNow, 0, null, null, "soak", 0, null));

        var probes = recorder.Commands.Where(c => c.Sql.Contains("stock_moves")).ToList();
        Assert.NotEmpty(probes);
        foreach (var probe in probes)
        {
            var plan = await QueryPlan.ExplainAsync(db, probe);
            output.WriteLine(QueryPlan.Describe(plan));
            QueryPlan.AssertNoSeqScan(plan, "stock_moves");
        }
        await using var check = CloudDb();
        Assert.Equal(_cloudCo.MainWarehouse, Assert.Single(await check.SyncDiscrepancies.AsNoTracking()
            .Where(d => d.HomeId == _a.Id && d.Kind == DiscrepancyKind.WarehouseNotHomedHere).ToListAsync()).WarehouseId);
    }
}
