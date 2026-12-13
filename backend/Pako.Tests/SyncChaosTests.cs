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

    private static readonly TimeSpan Step = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Offline48h = TimeSpan.FromHours(48);

    private sealed class CountingHeartbeat : IHeartbeatSender
    {
        public int Beats;

        public Task<string?> SendAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref Beats);
            return Task.FromResult<string?>(null);
        }
    }

    private sealed class OutboxRowCounter : Microsoft.EntityFrameworkCore.Diagnostics.IMaterializationInterceptor
    {
        public int Rows;

        public object InitializedInstance(Microsoft.EntityFrameworkCore.Diagnostics.MaterializationInterceptionData materializationData, object entity)
        {
            if (entity is SyncOutboxRow) Rows++;
            return entity;
        }
    }

    private async Task CaptureReceiptsAsync(Site s, int count, Guid itemId, decimal quantity = 1m)
    {
        for (var done = 0; done < count;)
        {
            var c = HomeCo(s);
            await c.Db.Database.OpenConnectionAsync();
            var stock = Stock(c);
            var main = (await stock.DocumentLocationAsync(c.Id, s.Main)).Id;
            var vendor = (await stock.VirtualLocationAsync(c.Id, LocationUsage.Supplier)).Id;
            await c.Db.SaveChangesAsync();
            for (var i = 0; i < 100 && done < count; i++, done++)
            {
                await stock.ApplyAsync(c.Id, Mar5, StockMoveSource.StockDocument, Guid.NewGuid(), $"CH-{done}", new[]
                {
                    new Pako.Api.Services.StockService.MoveRequest(itemId, StockMoveKind.Receipt, vendor, main, quantity, 10m),
                });
                await c.Db.SaveChangesAsync();
            }
            await c.Db.Database.CloseConnectionAsync();
        }
    }

    private SyncHeartbeat Heartbeat(Site s, TimeProvider? clock = null)
    {
        var db = HomeDb(s);
        return new SyncHeartbeat(db, new SyncCloudClient(s.Http, s.Options), new Pako.Api.Services.Sef.SefModeOptions(),
            NullLogger<SyncHeartbeat>.Instance, null, clock);
    }

    private async Task<Pako.Domain.Sync.SyncHome> CloudHomeAsync(Site s)
    {
        await using var cloud = CloudDb();
        return await cloud.SyncHomes.AsNoTracking().SingleAsync(h => h.Id == s.Id);
    }

    private async Task AssertDrainedInQueueOrderAsync(Site s, long firstId)
    {
        var link = await LinkAsync(s);
        var rows = (await OutboxAsync(s)).Where(r => r.Id >= firstId && r.SupersededAt == null).OrderBy(r => r.Id).ToList();
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Equal(link.CurrentEpochId, r.EpochId));
        Assert.All(rows, r => Assert.NotNull(r.AckedAt));
        Assert.Equal(Enumerable.Range(0, rows.Count).Select(i => rows[0].Seq!.Value + i), rows.Select(r => r.Seq!.Value));
        await using var cloud = CloudDb();
        var received = await cloud.SyncReceivedEvents.AsNoTracking().Where(e => e.EpochId == link.CurrentEpochId && e.Seq >= rows[0].Seq)
            .OrderBy(e => e.Seq).ToListAsync();
        Assert.Equal(rows.Select(r => (r.Seq!.Value, r.EventId)), received.Select(e => (e.Seq, e.EventId)));
        Assert.All(received, e => Assert.NotNull(e.AppliedAt));
        Assert.Equal(received.Select(e => e.AppliedAt!.Value), received.Select(e => e.AppliedAt!.Value).Order());
    }

    [Fact]
    public async Task Offline48h_ManualClock_5000Events_DrainInSeqOrder()
    {
        var firstId = (await OutboxAsync(_a)).Max(r => r.Id) + 1;
        var start = _clock.Now;
        _a.Faults.Down = true;
        var steps = (int)(Offline48h / Step);
        var captured = 0;
        for (var step = 1; step <= steps; step++)
        {
            var due = 5000 * step / steps - captured;
            await CaptureReceiptsAsync(_a, due, _a.C.Laptop);
            captured += due;
            _clock.Now = start + step * Step;
            Assert.Equal(SyncUploader.Unreachable, (await Uploader(_a).RunOnceAsync()).Error);
        }
        Assert.Equal(5000, captured);
        Assert.Equal(5000, (await OutboxAsync(_a)).Count(r => r.Id >= firstId && r.AckedAt == null));

        _a.Faults.Down = false;
        await DrainAsync(_a);

        await AssertDrainedInQueueOrderAsync(_a, firstId);
        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(5100m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
    }

    [Fact]
    public async Task Offline48h_BackoffNeverExceedsCap()
    {
        var cap = SyncUploader.BackoffAfter(int.MaxValue);
        await ReceiveAsync(_a, 1m);
        var start = _clock.Now;
        _a.Faults.Down = true;
        var calls = _a.Faults.Calls;
        var steps = (int)(Offline48h / Step);
        var waits = new List<TimeSpan>();
        for (var step = 0; step < steps; step++)
        {
            _clock.Now = start + step * Step;
            var result = await Uploader(_a).RunOnceAsync();
            Assert.Equal(SyncUploader.Unreachable, result.Error);
            waits.Add(result.RetryAt!.Value - _clock.Now);
            var stored = (await LinkAsync(_a)).NextAttemptAt!.Value;
            Assert.True(stored - _clock.Now <= cap, $"stored retry {stored:O} at {_clock.Now:O}");
        }

        Assert.All(waits, w => Assert.True(w > TimeSpan.Zero && w <= cap, w.ToString()));
        Assert.Equal(cap, waits[^1]);
        Assert.Equal(steps, _a.Faults.Calls - calls);
        _a.Faults.Down = false;
        _clock.Now = start + Offline48h;
        await DrainAsync(_a);
        await AssertMirrorEqualsHomeAsync(_a);
    }

    [Fact]
    public async Task Offline_UnsentOldRaisedAfter1h_ClearedAfterDrain()
    {
        await ReceiveAsync(_a, 2m);
        var oldest = (await OutboxAsync(_a)).Where(r => r.AckedAt == null && r.SupersededAt == null).Min(r => r.CreatedAt);
        var start = _clock.Now;
        _a.Faults.Down = true;
        for (var step = 1; step <= 7; step++)
        {
            _clock.Now = start + step * Step;
            await Uploader(_a).RunOnceAsync();
            Assert.Equal(SyncUploader.Unreachable, await Heartbeat(_a).SendAsync());
        }

        _a.Faults.Down = false;
        Assert.Null(await Heartbeat(_a).SendAsync());
        var reported = await CloudHomeAsync(_a);
        Assert.Equal(1, reported.UnsentEvents);
        Assert.Equal(oldest, reported.OldestUnsentAt);
        var skew = TimeSpan.FromMilliseconds(reported.ClockSkewMs ?? 0);
        Assert.False(HomeStatus.Evaluate(reported, oldest + skew + HomeStatus.UnsentLimit - TimeSpan.FromMinutes(1)).UnsentOld);
        Assert.True(HomeStatus.Evaluate(reported, oldest + skew + HomeStatus.UnsentLimit + TimeSpan.FromMinutes(1)).UnsentOld);

        await DrainAsync(_a);
        Assert.Null(await Heartbeat(_a).SendAsync());
        var drained = await CloudHomeAsync(_a);
        Assert.Equal(0, drained.UnsentEvents);
        Assert.Null(drained.OldestUnsentAt);
        Assert.False(HomeStatus.Evaluate(drained, oldest + Offline48h).UnsentOld);
    }

    [Fact]
    public async Task Offline48h_UploaderLoadsAtMostOneBatch()
    {
        var firstId = (await OutboxAsync(_a)).Max(r => r.Id) + 1;
        _a.Faults.Down = true;
        await CaptureReceiptsAsync(_a, 450, _a.Mouse);
        _clock.Now += Offline48h;
        await FailingRoundAsync(_a);
        _a.Faults.Down = false;

        var perRound = new List<int>();
        for (var round = 0; round < 50 && await HomeDb(_a).SyncOutbox.AnyAsync(r => r.AckedAt == null && r.SupersededAt == null); round++)
        {
            var counter = new OutboxRowCounter();
            var result = await Uploader(_a, counter).RunOnceAsync();
            Assert.Null(result.Error);
            perRound.Add(counter.Rows);
            if (result.Sent == 0 && !result.More) await Task.Delay(100);
        }

        Assert.All(perRound, n => Assert.InRange(n, 0, SyncUploader.BatchSize));
        Assert.Contains(SyncUploader.BatchSize, perRound);
        Assert.Equal(450, perRound.Sum());
        await AssertDrainedInQueueOrderAsync(_a, firstId);
        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(500m, await MirrorQuantityAsync(_a, _cloudMouse));
    }

    [Fact]
    public async Task ClockJumpsBack2h_DuringOutage_UploadResumes_NoStall()
    {
        await ReceiveAsync(_a, 2m);
        _a.Faults.Down = true;
        for (var i = 0; i < 3; i++) await FailingRoundAsync(_a);
        var failed = await Uploader(_a).RunOnceAsync();
        Assert.Equal(SyncUploader.Unreachable, failed.Error);
        var beats = new CountingHeartbeat();
        var services = new ServiceCollection()
            .AddScoped<IUploadRound>(_ => Uploader(_a))
            .AddScoped<IHeartbeatSender>(_ => beats)
            .BuildServiceProvider();
        var signal = new SyncCaptureSignal();
        var job = new SyncUploadJob(services.GetRequiredService<IServiceScopeFactory>(), signal, new MasterPullSignal(signal),
            NullLogger<SyncUploadJob>.Instance, _clock);
        await job.TickAsync(default);
        Assert.Equal(1, beats.Beats);

        _clock.Now -= TimeSpan.FromHours(2);
        _a.Faults.Down = false;
        var resumed = await Uploader(_a).RunOnceAsync();
        var wait = await job.TickAsync(default);

        Assert.Null(resumed.Error);
        Assert.Equal(1, resumed.Sent);
        Assert.Null((await LinkAsync(_a)).NextAttemptAt);
        Assert.Equal(2, beats.Beats);
        Assert.True(wait <= SyncUploadJob.Tick);
        await DrainAsync(_a);
        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(102m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
    }

    [Fact]
    public async Task ClockJumpsForward6h_ClockSkewFlagged_OrderUnchanged()
    {
        var firstId = (await OutboxAsync(_a)).Max(r => r.Id) + 1;
        _a.Faults.Down = true;
        await ReceiveAsync(_a, 1m);
        await FailingRoundAsync(_a);
        _clock.Now += TimeSpan.FromHours(6);
        await ReceiveAsync(_a, 2m);
        await WriteOffAsync(_a, 1m, _a.Mouse);
        await ReceiveAsync(_a, 3m, _a.Mouse);
        await FailingRoundAsync(_a);

        _a.Faults.Down = false;
        Assert.Null(await Heartbeat(_a, _clock).SendAsync());
        var home = await CloudHomeAsync(_a);
        Assert.InRange(home.ClockSkewMs!.Value, (long)TimeSpan.FromHours(5.9).TotalMilliseconds, (long)TimeSpan.FromHours(6.1).TotalMilliseconds);
        Assert.True(HomeStatus.Evaluate(home, DateTimeOffset.UtcNow).ClockSkew);
        await DrainAsync(_a);

        await AssertDrainedInQueueOrderAsync(_a, firstId);
        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(103m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
        Assert.Equal(52m, await MirrorQuantityAsync(_a, _cloudMouse));
    }
}

[Collection(SyncXminCollection.Name)]
[Trait("Category", "SyncChaos")]
public sealed class SyncCloudPowerLossTests : SyncScenarioHarness
{
    internal static async Task DropAsync(string cs, string sql)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private ChaosPostgres? _server;

    public override async Task InitializeAsync()
    {
        _server = await ChaosPostgres.StartAsync();
        await base.InitializeAsync();
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        if (_server is not null) await _server.DisposeAsync();
    }

    private protected override Task<PakoDbContext> CloudDatabaseAsync() => _server!.CreateDatabaseAsync();

    [ChaosDockerFact]
    public async Task PostgresKilledMidIngestBatch_RestartedCloud_ResumesAppliedOnce()
    {
        await ReceiveAsync(_a, 4m);
        await ReceiveAsync(_a, 5m, _a.Mouse);
        await ReceiveAsync(_a, 6m);
        var link = await LinkAsync(_a);
        var appliedBefore = (await CloudEpochAsync(link.CurrentEpochId!.Value)).AppliedThroughSeq;
        await using (var connection = new NpgsqlConnection(_cloudCs))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                CREATE SEQUENCE chaos_hold_calls;
                CREATE FUNCTION chaos_hold() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF nextval('chaos_hold_calls') = 2 THEN PERFORM pg_sleep(60); END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER chaos_hold AFTER INSERT ON mirror_stock_moves FOR EACH ROW EXECUTE FUNCTION chaos_hold();
                """, connection);
            await command.ExecuteNonQueryAsync();
        }

        var round = Task.Run(() => Uploader(_a).RunOnceAsync());
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (await SequenceValueAsync("chaos_hold_calls") < 2)
        {
            Assert.True(DateTime.UtcNow < deadline, "The ingest batch never reached its second move.");
            await Task.Delay(100);
        }
        await _server!.KillAsync();
        var failed = await round;
        Assert.Equal(SyncUploader.Unreachable, failed.Error);
        _clock.Now = failed.RetryAt!.Value;

        await _server.StartAgainAsync();
        await DropAsync(_cloudCs, "DROP TRIGGER chaos_hold ON mirror_stock_moves");

        Assert.Equal(appliedBefore, (await CloudEpochAsync(link.CurrentEpochId!.Value)).AppliedThroughSeq);
        await using (var cloud = CloudDb())
        {
            Assert.False(await cloud.SyncReceivedEvents.AnyAsync(e => e.EpochId == link.CurrentEpochId && e.Seq > appliedBefore));
        }
        await DrainAsync(_a);

        await using (var cloud = CloudDb())
        {
            var received = await cloud.SyncReceivedEvents.AsNoTracking().Where(e => e.HomeId == _a.Id).ToListAsync();
            Assert.Equal(received.Count, received.Select(e => e.EventId).Distinct().Count());
            var moves = await cloud.MirrorStockMoves.AsNoTracking().Where(m => m.HomeId == _a.Id).ToListAsync();
            Assert.Equal(moves.Count, moves.Select(m => (m.MoveId, m.WarehouseId, m.LotKey)).Distinct().Count());
        }
        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(110m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
        Assert.Equal(55m, await MirrorQuantityAsync(_a, _cloudMouse));
    }

    private async Task<long> SequenceValueAsync(string sequence)
    {
        await using var connection = new NpgsqlConnection(_cloudCs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT CASE WHEN is_called THEN last_value ELSE 0 END FROM {sequence}", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}

[Collection(SyncXminCollection.Name)]
[Trait("Category", "SyncChaos")]
public sealed class SyncHomePowerLossTests : SyncScenarioHarness
{
    private ChaosPostgres? _server;

    public override async Task InitializeAsync()
    {
        _server = await ChaosPostgres.StartAsync();
        await base.InitializeAsync();
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        if (_server is not null) await _server.DisposeAsync();
    }

    private protected override Task<PakoDbContext> HomeDatabaseAsync(string name) =>
        name == "Prizren" ? _server!.CreateDatabaseAsync() : base.HomeDatabaseAsync(name);

    [ChaosDockerFact]
    public async Task PostgresKilledMidCapture_HomeReopens_OutboxMatchesMoves()
    {
        await ReceiveAsync(_a, 3m);
        await using (var connection = new NpgsqlConnection(_a.Cs))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                CREATE SEQUENCE chaos_capture_calls;
                CREATE FUNCTION chaos_capture() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF nextval('chaos_capture_calls') = 1 THEN PERFORM pg_sleep(60); END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER chaos_capture AFTER INSERT ON sync_outbox FOR EACH ROW EXECUTE FUNCTION chaos_capture();
                """, connection);
            await command.ExecuteNonQueryAsync();
        }

        var posting = Task.Run(() => ReceiveAsync(_a, 7m, _a.Mouse));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (await SequenceValueAsync("chaos_capture_calls") < 1)
        {
            Assert.True(DateTime.UtcNow < deadline, "The capture never reached the outbox insert.");
            await Task.Delay(100);
        }
        await _server!.KillAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => posting);
        await _server.StartAgainAsync();
        await SyncCloudPowerLossTests.DropAsync(_a.Cs, "DROP TRIGGER chaos_capture ON sync_outbox");

        Assert.Null(await new HomeEpochs(HomeDb(_a, ISyncSide.Home(_a.Id)), Witness(_a)).CheckAtStartupAsync());
        await AssertOutboxMatchesMovesAsync();
        Assert.Equal(50m, await LocalQuantityAsync(_a.Mouse));
        await ReceiveAsync(_a, 2m, _a.Mouse);
        await AssertOutboxMatchesMovesAsync();
        await DrainAsync(_a);

        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(103m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
        Assert.Equal(52m, await MirrorQuantityAsync(_a, _cloudMouse));
    }

    private async Task<decimal> LocalQuantityAsync(Guid itemId)
    {
        var db = HomeDb(_a);
        return await (from b in db.StockBalances
                      join l in db.StockLocations on b.LocationId equals l.Id
                      where l.WarehouseId == _a.Main && b.ItemId == itemId && l.Usage == LocationUsage.Internal
                      select b.Quantity).SumAsync();
    }

    private async Task AssertOutboxMatchesMovesAsync()
    {
        var db = HomeDb(_a);
        var moves = await db.StockMoves.AsNoTracking().Where(m => m.SourceType != StockMoveSource.Bill).Select(m => m.Id).ToListAsync();
        var lines = (await OutboxAsync(_a)).Where(r => r.Kind == SyncEventKind.StockPosted)
            .SelectMany(r => System.Text.Json.JsonSerializer.Deserialize<StockPostedPayload>(r.Payload, Web)!.Lines)
            .Select(l => l.MoveId).ToList();
        Assert.NotEmpty(moves);
        Assert.Equal(lines.Count, lines.Distinct().Count());
        Assert.Equal(moves.Order(), lines.Order());
    }

    private async Task<long> SequenceValueAsync(string sequence)
    {
        await using var connection = new NpgsqlConnection(_a.Cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT CASE WHEN is_called THEN last_value ELSE 0 END FROM {sequence}", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
