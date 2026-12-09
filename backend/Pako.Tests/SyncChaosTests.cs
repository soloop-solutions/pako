using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Pako.Api.Contracts;
using Pako.Api.Services.Sync;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;
using Pako.Infrastructure;
using Pako.Infrastructure.Sync;
using Pako.Tests.Chaos;
using static Pako.Tests.StockReportTestSupport;

namespace Pako.Tests;

[Collection(SyncXminCollection.Name)]
[Trait("Category", "SyncChaos")]
public sealed class SyncChaosTests : SyncScenarioHarness
{
    private static readonly TimeSpan ProcessWait = TimeSpan.FromSeconds(60);

    private static async Task UntilAsync(Func<Task<bool>> done, TimeSpan timeout, string what, Func<string>? context = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!await done())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for {what}.{Environment.NewLine}{context?.Invoke()}");
            await Task.Delay(100);
        }
    }

    private static async Task ExecAsync(string cs, string sql)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static Task KillOnceAsync(string cs, string name, string table, string timing, int onCall) => ExecAsync(cs, $"""
        CREATE SEQUENCE {name}_calls;
        CREATE FUNCTION {name}() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF nextval('{name}_calls') = {onCall} THEN PERFORM pg_terminate_backend(pg_backend_pid()); END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER {name} {timing} ON {table} FOR EACH ROW EXECUTE FUNCTION {name}();
        """);

    private static async Task<bool> LockFreeAsync(string cs, string key)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended(@key, 0))", connection);
        command.Parameters.AddWithValue("key", key);
        var free = await command.ExecuteScalarAsync() is true;
        if (free)
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended(@key, 0))", connection);
            unlock.Parameters.AddWithValue("key", key);
            await unlock.ExecuteScalarAsync();
        }
        return free;
    }

    private async Task<(Guid Home, Guid Cloud)> LotItemAsync(Site s, int code, string name)
    {
        var home = await AddItemAsync(HomeCo(s), code, name);
        var cloudId = Guid.NewGuid();
        await using (var cloud = CloudDb())
        {
            cloud.Items.Add(new Item
            {
                Id = cloudId, CompanyId = _cloudCo.Id, Code = code, Name = name, Unit = "pc", Type = ItemType.Goods, TrackInventory = true, TrackLots = true,
                DefaultTaxDefinitionId = _cloudCo.S18,
            });
            await cloud.SaveChangesAsync();
        }
        var db = HomeDb(s);
        await db.Items.Where(i => i.Id == home.Id).ExecuteUpdateAsync(u => u.SetProperty(i => i.TrackLots, true));
        db.SyncIdMaps.Add(new SyncIdMap { EntityType = IdTranslator.ItemEntity, LocalId = home.Id, CloudId = cloudId, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        return (home.Id, cloudId);
    }

    private async Task AssertAppliedOnceAsync(Site s)
    {
        var rows = (await OutboxAsync(s)).Where(r => r.SupersededAt == null).ToList();
        Assert.All(rows, r => Assert.NotNull(r.AckedAt));
        await using var cloud = CloudDb();
        var received = await cloud.SyncReceivedEvents.AsNoTracking().Where(e => e.HomeId == s.Id).ToListAsync();
        Assert.Equal(received.Count, received.Select(e => e.EventId).Distinct().Count());
        Assert.Equal(received.Count, received.Select(e => (e.EpochId, e.Seq)).Distinct().Count());
        var moves = await cloud.MirrorStockMoves.AsNoTracking().Where(m => m.HomeId == s.Id).ToListAsync();
        Assert.Equal(moves.Count, moves.Select(m => (m.MoveId, m.WarehouseId, m.LotKey)).Distinct().Count());
    }

    private sealed class NoHeartbeat : IHeartbeatSender
    {
        public Task<string?> SendAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
    }

    [Fact]
    public async Task KillAfterCloudApplied_BeforeAck_RestartResendsSameSeq_AppliedOnce()
    {
        await using var cloud = FakeCloudServer.Start(_cloudCs);
        cloud.Mode = FakeCloudServer.FaultMode.ApplyThenCloseSocket;
        await ReceiveAsync(_a, 6m);
        var pending = (await OutboxAsync(_a)).Single(r => r.AckedAt == null && r.SupersededAt == null);

        await using var home = await PakoApiProcess.StartAsync(_a.Cs, cloud.BaseUrl, SyncConfig(_a), _a.DataDir);
        await cloud.Applied.WaitAsync(ProcessWait);
        await home.KillAsync();

        var sent = (await OutboxAsync(_a)).Single(r => r.Id == pending.Id);
        Assert.NotNull(sent.Seq);
        Assert.Null(sent.AckedAt);
        await using (var db = CloudDb())
        {
            var applied = await db.SyncReceivedEvents.AsNoTracking().SingleAsync(e => e.EventId == sent.EventId);
            Assert.Equal((sent.EpochId!.Value, sent.Seq!.Value), (applied.EpochId, applied.Seq));
            Assert.NotNull(applied.AppliedAt);
        }
        Assert.Equal(106m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));

        cloud.Mode = FakeCloudServer.FaultMode.Normal;
        var before = cloud.Batches.Count;
        await home.RestartAsync();
        await UntilAsync(async () => (await OutboxAsync(_a)).Single(r => r.Id == pending.Id).AckedAt is not null, ProcessWait, "the resent batch to be acked",
            () => home.RecentOutput);
        await home.KillAsync();

        var resent = cloud.Batches.Skip(before).First(b => b.Events.Any(e => e.EventId == sent.EventId));
        Assert.Equal(sent.EpochId, resent.EpochId);
        Assert.Equal(sent.Seq, resent.Events.Single(e => e.EventId == sent.EventId).Seq);
        Assert.Contains(cloud.Answers.Skip(before), a => a.Outcome == SyncIngest.Applied && a.AppliedThrough >= sent.Seq);
        Assert.Equal(sent.EpochId, (await LinkAsync(_a)).CurrentEpochId);
        Assert.Equal(2, home.Starts);
        await AssertAppliedOnceAsync(_a);
        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(106m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
    }

    [Fact]
    public async Task KillDuringSequencingTxn_NoSeqConsumed_NoGap()
    {
        await ReceiveAsync(_a, 1m);
        await ReceiveAsync(_a, 2m);
        await ReceiveAsync(_a, 3m, _a.Mouse);
        var before = await LinkAsync(_a);
        var witness = Witness(_a).Read();
        await ExecAsync(_a.Cs, """
            CREATE SEQUENCE chaos_sequencing_calls;
            CREATE FUNCTION chaos_sequencing() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('chaos_sequencing_calls') = 2 THEN PERFORM pg_terminate_backend(pg_backend_pid()); END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER chaos_sequencing BEFORE UPDATE OF "Seq" ON sync_outbox FOR EACH ROW
                WHEN (OLD."Seq" IS NULL AND NEW."Seq" IS NOT NULL) EXECUTE FUNCTION chaos_sequencing();
            """);

        await Assert.ThrowsAnyAsync<Exception>(() => Uploader(_a).RunOnceAsync());

        var after = await LinkAsync(_a);
        Assert.Equal(before.NextSeq, after.NextSeq);
        Assert.Equal(before.CurrentEpochId, after.CurrentEpochId);
        Assert.All((await OutboxAsync(_a)).Where(r => r.AckedAt == null && r.SupersededAt == null), r => Assert.Null(r.Seq));
        Assert.Equal(witness, Witness(_a).Read());
        Assert.True(await LockFreeAsync(_a.Cs, SyncLockKeys.Home(_a.Id)));
        Assert.True(await LockFreeAsync(_a.Cs, SyncLockKeys.Upload(_a.Id)));

        await DrainAsync(_a);

        var rows = (await OutboxAsync(_a)).Where(r => r.EpochId == before.CurrentEpochId && r.Seq >= before.NextSeq).OrderBy(r => r.Seq).ToList();
        Assert.Equal(new long[] { before.NextSeq, before.NextSeq + 1, before.NextSeq + 2 }, rows.Select(r => r.Seq!.Value));
        await AssertAppliedOnceAsync(_a);
        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(103m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
    }

    [Fact]
    public async Task IngestConnectionKilledMidBatch_NothingApplied_RetrySucceeds()
    {
        await ReceiveAsync(_a, 4m);
        await ReceiveAsync(_a, 5m, _a.Mouse);
        var link = await LinkAsync(_a);
        var appliedBefore = (await CloudEpochAsync(link.CurrentEpochId!.Value)).AppliedThroughSeq;
        await KillOnceAsync(_cloudCs, "chaos_ingest", "mirror_stock_moves", "AFTER INSERT", 2);

        await FailingRoundAsync(_a);

        Assert.Equal(appliedBefore, (await CloudEpochAsync(link.CurrentEpochId!.Value)).AppliedThroughSeq);
        await using (var cloud = CloudDb())
        {
            Assert.False(await cloud.SyncReceivedEvents.AnyAsync(e => e.EpochId == link.CurrentEpochId && e.Seq > appliedBefore));
        }
        Assert.Equal(100m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
        Assert.Equal(50m, await MirrorQuantityAsync(_a, _cloudMouse));

        await DrainAsync(_a);

        await AssertAppliedOnceAsync(_a);
        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(104m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
        Assert.Equal(55m, await MirrorQuantityAsync(_a, _cloudMouse));
    }

    [Fact]
    public async Task CrashBetweenOutboxCommitAndSignal_TickPicksUp()
    {
        var signal = new SyncCaptureSignal();
        await ReceiveAsync(_a, 2m);
        Assert.Contains(await OutboxAsync(_a), r => r.AckedAt == null && r.SupersededAt == null);
        var services = new ServiceCollection()
            .AddScoped<IUploadRound>(_ => Uploader(_a))
            .AddScoped<IHeartbeatSender>(_ => new NoHeartbeat())
            .BuildServiceProvider();
        var job = new SyncUploadJob(services.GetRequiredService<IServiceScopeFactory>(), signal, new MasterPullSignal(signal),
            NullLogger<SyncUploadJob>.Instance, _clock);

        var ticks = 0;
        while (await HomeDb(_a).SyncOutbox.AnyAsync(r => r.AckedAt == null && r.SupersededAt == null))
        {
            Assert.True(++ticks <= 50, "The tick never uploaded the row.");
            Assert.True(await job.TickAsync(default) <= SyncUploadJob.Tick);
            if (await HomeDb(_a).SyncOutbox.AnyAsync(r => r.AckedAt == null && r.SupersededAt == null)) await Task.Delay(100);
        }

        Assert.False(await signal.WaitAsync(TimeSpan.Zero, default));
        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(102m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
    }

    [Fact]
    public async Task ResponseLost_Resent_AppliedOnce()
    {
        await ReceiveAsync(_a, 3m);
        await WriteOffAsync(_a, 1m, _a.Mouse);
        _a.Faults.DropResponses = true;

        await FailingRoundAsync(_a);
        await FailingRoundAsync(_a);

        Assert.Equal(2, _a.Faults.Dropped);
        Assert.Equal(103m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
        Assert.Contains(await OutboxAsync(_a), r => r.AckedAt == null && r.SupersededAt == null && r.Seq != null);

        _a.Faults.DropResponses = false;
        await DrainAsync(_a);

        await AssertAppliedOnceAsync(_a);
        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(103m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
        Assert.Equal(49m, await MirrorQuantityAsync(_a, _cloudMouse));
        await using var cloud = CloudDb();
        Assert.Empty(await cloud.SyncDiscrepancies.AsNoTracking().Where(d => d.HomeId == _a.Id).Select(d => d.Detail).ToListAsync());
    }

    [Fact]
    public async Task LotTrackedSale_KillMidUpload_LotKeysMatch()
    {
        var (serum, cloudSerum) = await LotItemAsync(_a, 31, "Serum");
        foreach (var (lot, quantity, expiry) in new[] { ("L-A", 5m, new DateOnly(2027, 1, 31)), ("L-B", 4m, new DateOnly(2027, 6, 30)) })
        {
            await PostDocumentAsync(HomeCo(_a), new SaveStockDocumentRequest(StockDocumentType.Receipt, Mar5, _a.Main,
                new List<StockDocumentLineRequest> { new(serum, quantity, 20m, LotNumber: lot, ExpiryDate: expiry) }, PartnerId: _a.C.Vendor));
        }
        foreach (var (lot, quantity) in new[] { ("L-A", 3m), ("L-B", 1m) })
        {
            await PostDocumentAsync(HomeCo(_a), new SaveStockDocumentRequest(StockDocumentType.Delivery, Mar10, _a.Main,
                new List<StockDocumentLineRequest> { new(serum, quantity, LotNumber: lot) }, PartnerId: _a.C.Customer));
        }
        _a.Faults.ApplyThenAbort = true;

        await FailingRoundAsync(_a);
        Assert.Equal(1, _a.Faults.Dropped);
        await DrainAsync(_a);

        await AssertAppliedOnceAsync(_a);
        await AssertMirrorEqualsHomeLotsAsync(_a);
        var lots = (await MirrorStockAsync(_a)).Where(r => r.Item == cloudSerum).Select(r => (r.Lot, r.Quantity)).OrderBy(r => r.Lot).ToList();
        Assert.Equal(new[] { ("L-A", 2m), ("L-B", 3m) }, lots);
    }
}
