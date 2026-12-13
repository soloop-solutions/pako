using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pako.Api.Desktop;
using Pako.Api.Services.Sync;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;
using Pako.Infrastructure;
using Pako.Infrastructure.Sync;
using Xunit.Abstractions;
using static Pako.Tests.StockReportTestSupport;

namespace Pako.Tests;

[Collection(SyncXminCollection.Name)]
public sealed class SyncEpochTests(ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string Secret = "s3cret";
    private const string PortHeader = "X-Test-Local-Port";
    private const int TillPort = 5300;

    private readonly List<PakoDbContext> _contexts = new();
    private readonly Guid _home = Guid.NewGuid();
    private string _connectionString = null!;
    private string _dataDir = null!;
    private StockCo _c = null!;
    private Guid _main;
    private Guid _other;

    public async Task InitializeAsync()
    {
        var db = await PostgresTestDatabase.CreateAsync();
        _contexts.Add(db);
        _connectionString = db.Database.GetConnectionString()!;
        _c = await SeedAsync(db);
        _main = (await Stock(_c).DefaultWarehouseAsync(_c.Id)).Id;
        await db.SaveChangesAsync();
        _other = _main == _c.MainWarehouse ? _c.ShopWarehouse : _c.MainWarehouse;
        await HomeAsync(_main, _home);
        _dataDir = Path.Combine(Path.GetTempPath(), "pako-epoch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);
        var link = Db();
        link.SyncLinks.Add(new SyncLink
        {
            HomeId = _home, LocalCompanyId = _c.Id, CloudCompanyId = Guid.NewGuid(), CloudUrl = "https://app.pako.example/",
            PairedAt = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero),
        });
        await link.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var db in _contexts) await db.DisposeAsync();
        try { Directory.Delete(_dataDir, true); } catch (IOException) { }
    }

    private PakoDbContext Db(ISyncSide? side = null, string? applicationName = null)
    {
        var connection = applicationName is null
            ? _connectionString
            : new NpgsqlConnectionStringBuilder(_connectionString) { ApplicationName = applicationName }.ConnectionString;
        var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(connection).Options, null, side);
        _contexts.Add(db);
        return db;
    }

    private async Task HomeAsync(Guid warehouseId, Guid homeId)
    {
        var db = Db();
        db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = warehouseId, CompanyId = _c.Id, HomeId = homeId, AssignedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
    }

    private StockCo Home() => new()
    {
        Db = Db(ISyncSide.Home(_home)), Id = _c.Id, UserId = _c.UserId, Customer = _c.Customer, Vendor = _c.Vendor, S18 = _c.S18, B18 = _c.B18,
        Laptop = _c.Laptop, MainWarehouse = _c.MainWarehouse, ShopWarehouse = _c.ShopWarehouse,
    };

    private EpochWitness Witness() => new(_dataDir);

    private HomeEpochs Epochs(EpochWitness? witness = null, string? applicationName = null) =>
        new(Db(ISyncSide.Home(_home), applicationName), witness ?? Witness());

    private Task<SyncLink> LinkAsync() => Db().SyncLinks.AsNoTracking().SingleAsync();

    private async Task<(SyncOutboxRow Row, RebasePayload Payload)> RebaseAsync(Guid epochId)
    {
        var row = await Db().SyncOutbox.AsNoTracking().SingleAsync(r => r.Kind == SyncEventKind.Rebase && r.EpochId == epochId);
        return (row, JsonSerializer.Deserialize<RebasePayload>(row.Payload, Web)!);
    }

    private static decimal Sum(RebasePayload payload, Guid warehouseId, Guid itemId, string lot = "") =>
        payload.Balances.Where(b => b.WarehouseId == warehouseId && b.ItemId == itemId && b.LotNumber == lot).Sum(b => b.Quantity);

    private async Task<decimal> PendingDeltaAsync(Guid warehouseId, Guid itemId)
    {
        var rows = await Db().SyncOutbox.AsNoTracking()
            .Where(r => r.Kind == SyncEventKind.StockPosted && r.SupersededAt == null && r.Seq == null).ToListAsync();
        return rows.SelectMany(r => JsonSerializer.Deserialize<StockPostedPayload>(r.Payload, Web)!.Lines)
            .Where(l => l.WarehouseId == warehouseId && l.ItemId == itemId).Sum(l => l.QuantityDelta);
    }

    private async Task<decimal> OnHandAsync(Guid warehouseId, Guid itemId)
    {
        var db = Db();
        return await (from b in db.StockBalances
                      join l in db.StockLocations on b.LocationId equals l.Id
                      where l.WarehouseId == warehouseId && b.ItemId == itemId
                      select b.Quantity).SumAsync();
    }

    private async Task<Guid> InternalLocationAsync(Guid warehouseId) =>
        (await Db().StockLocations.AsNoTracking().SingleAsync(l => l.WarehouseId == warehouseId && l.Usage == LocationUsage.Internal)).Id;

    private static SyncOutboxRow Row(Guid companyId, SyncEventKind kind, Guid? epochId, long? seq, DateTimeOffset? acked = null) => new()
    {
        EventId = Guid.CreateVersion7(), CompanyId = companyId, Kind = kind, Payload = "{}", CreatedAt = DateTimeOffset.UtcNow,
        EpochId = epochId, Seq = seq, SentAt = seq is null ? null : DateTimeOffset.UtcNow, AckedAt = acked,
    };

    [Fact]
    public async Task Startup_NoLink_DoesNothing()
    {
        await Db().SyncLinks.ExecuteDeleteAsync();

        Assert.Null(await Epochs().CheckAtStartupAsync());

        Assert.False(await Db().SyncOutbox.AnyAsync(r => r.Kind == SyncEventKind.Rebase));
        Assert.Null(Witness().Read());
    }

    [Fact]
    public async Task Startup_NoEpoch_OpensFirstEpochWithRebase()
    {
        await BillAsync(Home(), _c.Laptop, Mar1, 10, 118m);

        Assert.Equal(HomeEpochs.First, await Epochs().CheckAtStartupAsync());

        var link = await LinkAsync();
        Assert.NotNull(link.CurrentEpochId);
        Assert.Equal(2, link.NextSeq);
        Assert.False(link.EpochAnnounced);
        Assert.Null(link.NewEpochReason);
        var (row, payload) = await RebaseAsync(link.CurrentEpochId!.Value);
        Assert.Equal(1, row.Seq);
        Assert.Equal(_c.Id, row.CompanyId);
        Assert.Null(row.SupersededAt);
        Assert.Equal(1, payload.V);
        Assert.Null(payload.PreviousEpochId);
        Assert.Equal(HomeEpochs.First, payload.Reason);
        var balance = Assert.Single(payload.Balances);
        Assert.Equal(new RebaseBalance(_main, _c.Laptop, "", 10m), balance);
        Assert.Equal((link.CurrentEpochId.Value, 1L), Witness().Read());
        Assert.True(await Db().SyncOutbox.Where(r => r.Kind == SyncEventKind.StockPosted).AllAsync(r => r.SupersededAt != null));
        using var json = JsonDocument.Parse(row.Payload);
        Assert.Equal(1, json.RootElement.GetProperty("v").GetInt32());
        Assert.Equal("", json.RootElement.GetProperty("balances")[0].GetProperty("lotNumber").GetString());
    }

    [Fact]
    public async Task Startup_WitnessAhead_OpensNewEpoch()
    {
        var first = await Epochs().OpenAsync(HomeEpochs.First);
        Witness().Write(first, 5);

        Assert.Equal(HomeEpochs.WitnessAhead, await Epochs().CheckAtStartupAsync());

        var link = await LinkAsync();
        Assert.NotEqual(first, link.CurrentEpochId);
        var (_, payload) = await RebaseAsync(link.CurrentEpochId!.Value);
        Assert.Equal(first, payload.PreviousEpochId);
        Assert.Equal(HomeEpochs.WitnessAhead, payload.Reason);
        Assert.Equal((link.CurrentEpochId.Value, 1L), Witness().Read());
    }

    [Fact]
    public async Task Startup_WitnessOtherEpoch_OpensNewEpoch()
    {
        var first = await Epochs().OpenAsync(HomeEpochs.First);
        Witness().Write(Guid.NewGuid(), 1);

        Assert.Equal(HomeEpochs.WitnessOtherEpoch, await Epochs().CheckAtStartupAsync());

        Assert.NotEqual(first, (await LinkAsync()).CurrentEpochId);
    }

    [Fact]
    public async Task Startup_WitnessMissingButSequencesAssigned_OpensNewEpoch()
    {
        var first = await Epochs().OpenAsync(HomeEpochs.First);
        File.Delete(Witness().Path);

        Assert.Equal(HomeEpochs.WitnessMissing, await Epochs().CheckAtStartupAsync());

        var link = await LinkAsync();
        Assert.NotEqual(first, link.CurrentEpochId);
        Assert.Equal((link.CurrentEpochId!.Value, 1L), Witness().Read());
    }

    [Fact]
    public async Task Startup_WitnessMatches_NoNewEpoch()
    {
        var first = await Epochs().OpenAsync(HomeEpochs.First);

        Assert.Null(await Epochs().CheckAtStartupAsync());

        await Db().SyncLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.NextSeq, 5L));
        Assert.Null(await Epochs().CheckAtStartupAsync());

        Assert.Equal(first, (await LinkAsync()).CurrentEpochId);
        Assert.Equal(1, await Db().SyncOutbox.CountAsync(r => r.Kind == SyncEventKind.Rebase));
    }

    [Fact]
    public async Task Startup_NewEpochReasonSet_OpensEpochWithThatReason()
    {
        var first = await Epochs().OpenAsync(HomeEpochs.First);
        await Db().SyncLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.NewEpochReason, "homes-changed"));

        Assert.Equal("homes-changed", await Epochs().CheckAtStartupAsync());

        var link = await LinkAsync();
        Assert.Null(link.NewEpochReason);
        var (_, payload) = await RebaseAsync(link.CurrentEpochId!.Value);
        Assert.Equal("homes-changed", payload.Reason);
        Assert.Equal(first, payload.PreviousEpochId);
    }

    [Fact]
    public async Task NewEpoch_SupersedesStock_ResequencesCouponsAndTransferEvents()
    {
        var first = await Epochs().OpenAsync(HomeEpochs.First);
        var acked = DateTimeOffset.UtcNow;
        var stockUnacked = Row(_c.Id, SyncEventKind.StockPosted, first, 2);
        var stockAcked = Row(_c.Id, SyncEventKind.StockPosted, first, 3, acked);
        var checkpointPending = Row(_c.Id, SyncEventKind.Checkpoint, null, null);
        var transferUnacked = Row(_c.Id, SyncEventKind.TransferEvent, first, 4);
        var couponUnacked = Row(_c.Id, SyncEventKind.CouponIssued, first, 5);
        var statusAcked = Row(_c.Id, SyncEventKind.CouponStatus, first, 6, acked);
        var couponPending = Row(_c.Id, SyncEventKind.CouponIssued, null, null);
        var db = Db();
        db.SyncOutbox.AddRange(stockUnacked, stockAcked, checkpointPending, transferUnacked, couponUnacked, statusAcked, couponPending);
        await db.SaveChangesAsync();
        await Db().SyncLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.NextSeq, 7L).SetProperty(l => l.EpochAnnounced, true));
        Witness().Write(first, 6);

        var second = await Epochs().OpenAsync("manual");

        var rows = await Db().SyncOutbox.AsNoTracking().ToDictionaryAsync(r => r.Id);
        Assert.NotNull(rows[stockUnacked.Id].SupersededAt);
        Assert.NotNull(rows[checkpointPending.Id].SupersededAt);
        var transfer = rows[transferUnacked.Id];
        Assert.Null(transfer.SupersededAt);
        Assert.Equal((null, null, null), (transfer.EpochId, transfer.Seq, transfer.SentAt));
        Assert.NotEqual(transferUnacked.EventId, transfer.EventId);
        Assert.NotNull((await Db().SyncOutbox.AsNoTracking().SingleAsync(r => r.Kind == SyncEventKind.Rebase && r.EpochId == first)).SupersededAt);
        Assert.Null(rows[stockAcked.Id].SupersededAt);
        Assert.Equal((first, 3L), (rows[stockAcked.Id].EpochId!.Value, rows[stockAcked.Id].Seq!.Value));

        var coupon = rows[couponUnacked.Id];
        Assert.Null(coupon.EpochId);
        Assert.Null(coupon.Seq);
        Assert.Null(coupon.SentAt);
        Assert.Null(coupon.SupersededAt);
        Assert.NotEqual(couponUnacked.EventId, coupon.EventId);
        Assert.Equal(statusAcked.EventId, rows[statusAcked.Id].EventId);
        Assert.Equal(couponPending.EventId, rows[couponPending.Id].EventId);
        Assert.Equal((first, 6L), (rows[statusAcked.Id].EpochId!.Value, rows[statusAcked.Id].Seq!.Value));
        Assert.Null(rows[couponPending.Id].Seq);
        Assert.Null(rows[couponPending.Id].SupersededAt);

        var link = await LinkAsync();
        Assert.Equal(second, link.CurrentEpochId);
        Assert.Equal(2, link.NextSeq);
        Assert.False(link.EpochAnnounced);
        var (rebase, payload) = await RebaseAsync(second);
        Assert.Equal(1, rebase.Seq);
        Assert.Equal(first, payload.PreviousEpochId);
        Assert.Equal("manual", payload.Reason);
        Assert.Equal((second, 1L), Witness().Read());
    }

    [Fact]
    public async Task NewEpoch_SupersededCouponRow_NotCarried()
    {
        var first = await Epochs().OpenAsync(HomeEpochs.First);
        var superseded = Row(_c.Id, SyncEventKind.CouponIssued, first, 2);
        superseded.SupersededAt = DateTimeOffset.UtcNow;
        var db = Db();
        db.SyncOutbox.Add(superseded);
        await db.SaveChangesAsync();
        await Db().SyncLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.NextSeq, 3L));
        Witness().Write(first, 2);

        await Epochs().OpenAsync("manual");

        var row = await Db().SyncOutbox.AsNoTracking().SingleAsync(r => r.Id == superseded.Id);
        Assert.Equal((superseded.EventId, (Guid?)first, (long?)2), (row.EventId, row.EpochId, row.Seq));
    }

    [Fact]
    public async Task NewEpoch_UnsequencedStockRowInSnapshot_Superseded_CountedOnceInRebase()
    {
        await Epochs().OpenAsync(HomeEpochs.First);
        await BillAsync(Home(), _c.Laptop, Mar1, 10, 118m);
        var posted = await Db().SyncOutbox.AsNoTracking().SingleAsync(r => r.Kind == SyncEventKind.StockPosted);
        Assert.Null(posted.Seq);

        var second = await Epochs().OpenAsync("manual");

        Assert.NotNull((await Db().SyncOutbox.AsNoTracking().SingleAsync(r => r.EventId == posted.EventId)).SupersededAt);
        var (_, payload) = await RebaseAsync(second);
        Assert.Equal(10m, Sum(payload, _main, _c.Laptop));
        Assert.Equal(0m, await PendingDeltaAsync(_main, _c.Laptop));
        Assert.Equal(10m, Sum(payload, _main, _c.Laptop) + await PendingDeltaAsync(_main, _c.Laptop));
    }

    [Fact]
    public async Task NewEpoch_RowCommittedAfterSnapshot_SequencedAfterRebase()
    {
        await Epochs().OpenAsync(HomeEpochs.First);
        await BillAsync(Home(), _c.Laptop, Mar1, 10, 118m);
        var before = await Db().SyncOutbox.AsNoTracking().SingleAsync(r => r.Kind == SyncEventKind.StockPosted);

        var app = "epoch-" + Guid.NewGuid().ToString("N");
        var blocker = Db();
        await using var hold = await blocker.Database.BeginTransactionAsync();
        await blocker.Database.ExecuteSqlRawAsync("SELECT 1 FROM sync_link FOR UPDATE");
        var opening = Epochs(applicationName: app).OpenAsync("manual");
        await WaitUntilBlockedAsync(app, opening);

        await BillAsync(Home(), _c.Laptop, Mar5, 3, 118m);
        await hold.CommitAsync();
        var second = await opening;

        var after = await Db().SyncOutbox.AsNoTracking()
            .SingleAsync(r => r.Kind == SyncEventKind.StockPosted && r.EventId != before.EventId);
        Assert.NotNull((await Db().SyncOutbox.AsNoTracking().SingleAsync(r => r.EventId == before.EventId)).SupersededAt);
        Assert.Null(after.SupersededAt);
        Assert.Null(after.Seq);
        Assert.Null(after.EpochId);
        Assert.True(after.Id > before.Id);
        var (rebase, payload) = await RebaseAsync(second);
        Assert.Equal(1, rebase.Seq);
        Assert.Equal(10m, Sum(payload, _main, _c.Laptop));
        Assert.Equal(2, (await LinkAsync()).NextSeq);
        Assert.Equal(await OnHandAsync(_main, _c.Laptop), Sum(payload, _main, _c.Laptop) + await PendingDeltaAsync(_main, _c.Laptop));
    }

    [Fact]
    public async Task NewEpoch_ConcurrentPostings_EachRowInRebaseOrAfter_NeverBothNeverNeither()
    {
        await Epochs().OpenAsync(HomeEpochs.First);
        var posting = Task.Run(async () =>
        {
            for (var i = 1; i <= 12; i++) await BillAsync(Home(), _c.Laptop, Mar1, i, 118m);
        });
        var epochs = new List<Guid>();
        while (!posting.IsCompleted)
        {
            epochs.Add(await Epochs().OpenAsync("manual"));
            await Task.Delay(15);
        }
        await posting;
        var last = await Epochs().OpenAsync("manual");
        epochs.Add(last);

        for (var i = 0; i < epochs.Count; i++)
        {
            var (rebase, _) = await RebaseAsync(epochs[i]);
            Assert.Equal(1, rebase.Seq);
            if (i < epochs.Count - 1) Assert.NotNull(rebase.SupersededAt);
        }
        var (_, payload) = await RebaseAsync(last);
        Assert.Equal(78m, await OnHandAsync(_main, _c.Laptop));
        Assert.Equal(78m, Sum(payload, _main, _c.Laptop));
        Assert.Equal(0m, await PendingDeltaAsync(_main, _c.Laptop));
        output.WriteLine($"epochs opened while posting: {epochs.Count}");
    }

    [Fact]
    public async Task OpenAsync_WaitsForHomeLock_SnapshotTakenAfterLock()
    {
        await Epochs().OpenAsync(HomeEpochs.First);
        await using var holder = new NpgsqlConnection(_connectionString);
        await holder.OpenAsync();
        await using var tx = await holder.BeginTransactionAsync();
        await using (var lockIt = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@k, 0))", holder, tx))
        {
            lockIt.Parameters.AddWithValue("k", HomeEpochs.LockKey(_home));
            await lockIt.ExecuteNonQueryAsync();
        }

        var opening = Epochs().OpenAsync("manual");
        await Task.Delay(400);
        Assert.False(opening.IsCompleted);
        await BillAsync(Home(), _c.Laptop, Mar1, 4, 118m);
        await tx.CommitAsync();
        var second = await opening;

        var (_, payload) = await RebaseAsync(second);
        Assert.Equal(4m, Sum(payload, _main, _c.Laptop));
        Assert.Equal(0m, await PendingDeltaAsync(_main, _c.Laptop));
        Assert.True(await Db().SyncOutbox.Where(r => r.Kind == SyncEventKind.StockPosted).AllAsync(r => r.SupersededAt != null));
    }

    [Fact]
    public async Task OpenAsync_OtherHomesLock_DoesNotBlock()
    {
        await using var holder = new NpgsqlConnection(_connectionString);
        await holder.OpenAsync();
        await using var tx = await holder.BeginTransactionAsync();
        await using (var lockIt = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@k, 0))", holder, tx))
        {
            lockIt.Parameters.AddWithValue("k", HomeEpochs.LockKey(Guid.NewGuid()));
            await lockIt.ExecuteNonQueryAsync();
        }

        var opening = Epochs().OpenAsync(HomeEpochs.First);
        Assert.Same(opening, await Task.WhenAny(opening, Task.Delay(10000)));
        await opening;
    }

    [Fact]
    public async Task Rebase_EqualsStockBalancesOfHomedWarehouses()
    {
        var far = await WarehouseAsync("FAR");
        await HomeAsync(far, Guid.NewGuid());
        var a = await AddItemAsync(_c, 11, "A");
        var b = await AddItemAsync(_c, 12, "B");
        var neg = await AddItemAsync(_c, 13, "Neg");
        var main = await InternalLocationAsync(_main);
        var supplier = Guid.NewGuid();
        var db = Db();
        db.StockLocations.Add(new StockLocation { Id = supplier, CompanyId = _c.Id, Name = "Supplier", Usage = LocationUsage.Supplier });
        db.StockBalances.AddRange(
            new StockBalance { CompanyId = _c.Id, ItemId = a.Id, LocationId = main, Quantity = 5m },
            new StockBalance { CompanyId = _c.Id, ItemId = b.Id, LocationId = main, Quantity = 0m },
            new StockBalance { CompanyId = _c.Id, ItemId = neg.Id, LocationId = main, Quantity = -2.5m },
            new StockBalance { CompanyId = _c.Id, ItemId = a.Id, LocationId = await InternalLocationAsync(_other), Quantity = 7m },
            new StockBalance { CompanyId = _c.Id, ItemId = a.Id, LocationId = await InternalLocationAsync(far), Quantity = 9m },
            new StockBalance { CompanyId = _c.Id, ItemId = b.Id, LocationId = supplier, Quantity = -40m });
        await db.SaveChangesAsync();

        var epoch = await Epochs().OpenAsync(HomeEpochs.First);

        var (_, payload) = await RebaseAsync(epoch);
        Assert.Equal(
            new[] { new RebaseBalance(_main, a.Id, "", 5m), new RebaseBalance(_main, neg.Id, "", -2.5m) }.OrderBy(x => x.ItemId),
            payload.Balances.OrderBy(x => x.ItemId));
    }

    private async Task<Guid> WarehouseAsync(string code) =>
        ((Pako.Api.Contracts.WarehouseResponse)Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ObjectResult>(
            (await Inventory(_c).CreateWarehouse(_c.Id, new Pako.Api.Contracts.SaveWarehouseRequest(code, code, null))).Result).Value!).Id;

    [Fact]
    public async Task Rebase_LotItem_RemainderKeyedEmpty()
    {
        var tracked = await AddItemAsync(_c, 21, "Milk");
        var whole = await AddItemAsync(_c, 22, "Yogurt");
        var main = await InternalLocationAsync(_main);
        var db = Db();
        var l1 = new Lot { Id = Guid.NewGuid(), CompanyId = _c.Id, ItemId = tracked.Id, Number = "L1" };
        var l2 = new Lot { Id = Guid.NewGuid(), CompanyId = _c.Id, ItemId = tracked.Id, Number = "L2" };
        var l3 = new Lot { Id = Guid.NewGuid(), CompanyId = _c.Id, ItemId = whole.Id, Number = "L3" };
        db.Lots.AddRange(l1, l2, l3);
        db.StockBalances.AddRange(
            new StockBalance { CompanyId = _c.Id, ItemId = tracked.Id, LocationId = main, Quantity = 10m },
            new StockBalance { CompanyId = _c.Id, ItemId = whole.Id, LocationId = main, Quantity = 5m });
        db.LotBalances.AddRange(
            new LotBalance { CompanyId = _c.Id, ItemId = tracked.Id, LotId = l1.Id, LocationId = main, Quantity = 4m },
            new LotBalance { CompanyId = _c.Id, ItemId = tracked.Id, LotId = l2.Id, LocationId = main, Quantity = 3m },
            new LotBalance { CompanyId = _c.Id, ItemId = whole.Id, LotId = l3.Id, LocationId = main, Quantity = 5m });
        await db.SaveChangesAsync();

        var epoch = await Epochs().OpenAsync(HomeEpochs.First);

        var (_, payload) = await RebaseAsync(epoch);
        Assert.Equal(4m, Sum(payload, _main, tracked.Id, "L1"));
        Assert.Equal(3m, Sum(payload, _main, tracked.Id, "L2"));
        Assert.Equal(3m, Sum(payload, _main, tracked.Id));
        Assert.Equal(5m, Sum(payload, _main, whole.Id, "L3"));
        Assert.DoesNotContain(payload.Balances, x => x.ItemId == whole.Id && x.LotNumber == "");
        Assert.Equal(4, payload.Balances.Count);
    }

    [Fact]
    public async Task Rebase_FiveThousandBalances_OneOutboxRow()
    {
        var db = Db();
        var main = await InternalLocationAsync(_main);
        var items = Enumerable.Range(0, 5000).Select(i => new Item
        {
            Id = Guid.NewGuid(), CompanyId = _c.Id, Code = 1000 + i, Name = $"Item {i}", Unit = "pc", Type = ItemType.Goods, TrackInventory = true,
        }).ToList();
        db.Items.AddRange(items);
        db.StockBalances.AddRange(items.Select((item, i) => new StockBalance { CompanyId = _c.Id, ItemId = item.Id, LocationId = main, Quantity = i + 1.25m }));
        await db.SaveChangesAsync();

        var epoch = await Epochs().OpenAsync(HomeEpochs.First);

        var rebases = await Db().SyncOutbox.AsNoTracking().Where(r => r.Kind == SyncEventKind.Rebase).ToListAsync();
        var row = Assert.Single(rebases);
        Assert.Equal(epoch, row.EpochId);
        var payload = JsonSerializer.Deserialize<RebasePayload>(row.Payload, Web)!;
        Assert.Equal(5000, payload.Balances.Count);
        Assert.Equal(5000 * 1.25m + 5000m * 4999m / 2m, payload.Balances.Sum(b => b.Quantity));
        output.WriteLine($"Rebase payload for 5000 balances: {System.Text.Encoding.UTF8.GetByteCount(row.Payload)} bytes");
    }

    private sealed class CommitCheckingWitness(string dataDirectory, string connectionString) : EpochWitness(dataDirectory)
    {
        public List<(Guid EpochId, long HighSeq, Guid? Committed, bool RebaseCommitted)> Writes { get; } = new();

        public override void Write(Guid epochId, long highSeq)
        {
            using var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(connectionString).Options);
            var committed = db.SyncLinks.AsNoTracking().Single().CurrentEpochId;
            var rebase = db.SyncOutbox.AsNoTracking().Any(r => r.Kind == SyncEventKind.Rebase && r.EpochId == epochId && r.Seq == highSeq);
            Writes.Add((epochId, highSeq, committed, rebase));
            base.Write(epochId, highSeq);
        }
    }

    [Fact]
    public async Task Witness_WrittenAfterCommit()
    {
        var witness = new CommitCheckingWitness(_dataDir, _connectionString);

        var epoch = await Epochs(witness).OpenAsync(HomeEpochs.First);

        var write = Assert.Single(witness.Writes);
        Assert.Equal((epoch, 1L, (Guid?)epoch, true), write);
        Assert.Equal((epoch, 1L), Witness().Read());
        Assert.False(File.Exists(Witness().Path + ".tmp"));
    }

    [Fact]
    public void Witness_CorruptOrMissing_ReadsAsNone()
    {
        var witness = Witness();
        Assert.Null(witness.Read());
        File.WriteAllText(witness.Path, "{ not json");
        Assert.Null(witness.Read());
        var epoch = Guid.NewGuid();
        witness.Write(epoch, 42);
        Assert.Equal((epoch, 42L), witness.Read());
        using var json = JsonDocument.Parse(File.ReadAllText(witness.Path));
        Assert.Equal(epoch, json.RootElement.GetProperty("epochId").GetGuid());
        Assert.Equal(42, json.RootElement.GetProperty("highSeq").GetInt64());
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

    private WebApplicationFactory<Program> Host() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("PAKO_FISCAL_KEY", Convert.ToBase64String(new byte[32]));
            b.UseSetting("ATK_APPLICATION_ID", "1");
            b.UseSetting("ATK_BASE_URL", "https://fiskalizimi.atk-ks.org");
            b.UseSetting("ConnectionStrings:Default", _connectionString);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("Desktop:Enabled", "true");
            b.UseSetting("Desktop:LaunchSecret", Secret);
            b.UseSetting("Desktop:TillPort", TillPort.ToString());
            b.ConfigureServices(s => s.AddSingleton<IStartupFilter, LocalPortFromHeader>());
        });

    private static HttpClient Client(WebApplicationFactory<Program> host, bool cookie = true, bool till = false)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (cookie) client.DefaultRequestHeaders.Add("Cookie", $"{LaunchSecretMiddleware.CookieName}={Secret}");
        if (till) client.DefaultRequestHeaders.Add(PortHeader, TillPort.ToString());
        return client;
    }

    [Fact]
    public async Task AfterRestore_MainPort_OpensEpochOnNextCheck()
    {
        var first = await Epochs().OpenAsync(HomeEpochs.First);
        using var host = Host();

        var response = await Client(host).PostAsync("/api/desktop/sync/after-restore", null);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(HomeEpochs.Restore, (await LinkAsync()).NewEpochReason);
        Assert.Equal(HomeEpochs.Restore, await Epochs().CheckAtStartupAsync());
        var link = await LinkAsync();
        Assert.NotEqual(first, link.CurrentEpochId);
        Assert.Equal(HomeEpochs.Restore, (await RebaseAsync(link.CurrentEpochId!.Value)).Payload.Reason);
    }

    [Fact]
    public async Task AfterRestore_Endpoint_RefusedOnTillPort()
    {
        using var host = Host();

        var response = await Client(host, cookie: false, till: true).PostAsync("/api/desktop/sync/after-restore", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null((await LinkAsync()).NewEpochReason);
    }

    [Fact]
    public async Task AfterRestore_WithoutLaunchCookie_Refused()
    {
        using var host = Host();

        var response = await Client(host, cookie: false).PostAsync("/api/desktop/sync/after-restore", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null((await LinkAsync()).NewEpochReason);
    }

    [Fact]
    public async Task AfterRestore_Unpaired_NoContent()
    {
        await Db().SyncLinks.ExecuteDeleteAsync();
        using var host = Host();

        var response = await Client(host).PostAsync("/api/desktop/sync/after-restore", null);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False(await Db().SyncLinks.AnyAsync());
    }

    private async Task WaitUntilBlockedAsync(string applicationName, Task opening)
    {
        await using var probe = new NpgsqlConnection(_connectionString);
        await probe.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (opening.IsCompleted)
            {
                await opening;
                throw new InvalidOperationException("OpenAsync finished without waiting on the sync_link row lock.");
            }
            await using var cmd = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE application_name = @a AND wait_event_type = 'Lock'", probe);
            cmd.Parameters.AddWithValue("a", applicationName);
            if ((long)(await cmd.ExecuteScalarAsync())! > 0) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("OpenAsync never reached the sync_link update.");
    }
}
