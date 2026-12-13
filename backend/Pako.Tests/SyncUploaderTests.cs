using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Pako.Api;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Desktop;
using Pako.Api.Services;
using Pako.Api.Services.Sync;
using Pako.Api.Sync;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Pos;
using Pako.Domain.Sync;
using Pako.Infrastructure;
using Pako.Infrastructure.Sync;
using Sef.Fiscal.Xk;
using static Pako.Tests.StockReportTestSupport;

namespace Pako.Tests;

[Collection(SyncXminCollection.Name)]
public sealed class SyncUploaderTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset PairedAt = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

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
    private Guid _other;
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
        _other = _main == _c.MainWarehouse ? _c.ShopWarehouse : _c.MainWarehouse;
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

        _dataDir = Path.Combine(Path.GetTempPath(), "pako-upload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);
        _options = SyncOptions.From(PairedConfig("http://localhost/"), new DesktopOptions { Enabled = true });
    }

    public async Task DisposeAsync()
    {
        foreach (var db in _contexts) await db.DisposeAsync();
        await _cloud.DisposeAsync();
        try { Directory.Delete(_dataDir, true); } catch (IOException) { }
    }

    private IConfiguration PairedConfig(string cloudUrl) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Sync:CloudUrl"] = cloudUrl,
        ["Sync:HomeId"] = _home.ToString(),
        ["Sync:HomeToken"] = _token,
        ["Sync:LocalCompanyId"] = _c.Id.ToString(),
        ["Sync:CloudCompanyId"] = _cloudCompany.ToString(),
        ["Sync:PairedAt"] = PairedAt.ToString("O"),
    }).Build();

    private PakoDbContext HomeDb(ISyncSide? side = null)
    {
        var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_homeCs).Options, null, side);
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

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Hook : DelegatingHandler
    {
        public Hook(HttpMessageHandler inner) => InnerHandler = inner;

        public Func<HttpRequestMessage, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>? Intercept { get; set; }
        public int Calls;
        public ConcurrentQueue<string> Paths { get; } = new();
        public ConcurrentQueue<string?> Authorizations { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Paths.Enqueue(request.RequestUri!.AbsolutePath);
            Authorizations.Enqueue(request.Headers.Authorization?.ToString());
            Task<HttpResponseMessage> Forward() => base.SendAsync(request, cancellationToken);
            return Intercept is null ? Forward() : Intercept(request, Forward);
        }
    }

    private sealed class CapturingLogger : ILogger<SyncUploader>
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception) + " " + exception);
    }

    private Hook NewHook() => new(_cloud.Server.CreateHandler());

    private SyncUploader Uploader(Hook? hook = null, TimeProvider? clock = null, ILogger<SyncUploader>? logger = null)
    {
        var db = HomeDb();
        var http = new HttpClient(hook ?? NewHook()) { BaseAddress = new Uri("http://localhost/") };
        return new SyncUploader(db, new HomeEpochs(db, Witness()), new IdTranslator(db), new SyncCloudClient(http, _options), Witness(),
            logger ?? NullLogger<SyncUploader>.Instance, clock);
    }

    private async Task DrainAsync(SyncUploader uploader)
    {
        for (var i = 0; i < 300; i++)
        {
            var result = await uploader.RunOnceAsync();
            Assert.True(result.Error is null, result.Error);
            if (result.Sent == 0 && !result.More && !await HomeDb().SyncOutbox.AnyAsync(r => r.AckedAt == null && r.SupersededAt == null)) return;
            if (result.Sent == 0 && !result.More) await Task.Delay(100);
        }
        Assert.Fail("The outbox did not drain.");
    }

    private Task ReceiveAsync(decimal quantity = 1m, Guid? itemId = null, Guid? warehouseId = null) =>
        PostDocumentAsync(HomeCo(), new SaveStockDocumentRequest(StockDocumentType.Receipt, Mar5, warehouseId ?? _main,
            new List<StockDocumentLineRequest> { new(itemId ?? _c.Laptop, quantity, 100m) }, PartnerId: _c.Vendor));

    private Task<SyncLink> LinkAsync() => HomeDb().SyncLinks.AsNoTracking().SingleAsync();

    private Task<List<SyncOutboxRow>> OutboxAsync() => HomeDb().SyncOutbox.AsNoTracking().OrderBy(r => r.Id).ToListAsync();

    private async Task<decimal> LocalOnHandAsync()
    {
        var db = HomeDb();
        return await (from b in db.StockBalances
                      join l in db.StockLocations on b.LocationId equals l.Id
                      where l.WarehouseId == _main && b.ItemId == _c.Laptop && l.Usage == LocationUsage.Internal
                      select b.Quantity).SumAsync();
    }

    private async Task<decimal?> MirrorAsync()
    {
        await using var db = CloudDb();
        return await db.MirrorStockBalances
            .Where(b => b.HomeId == _home && b.WarehouseId == _cloudWarehouse && b.ItemId == _cloudItem && b.LotKey == "")
            .Select(b => (decimal?)b.Quantity).SingleOrDefaultAsync();
    }

    private async Task<SyncHomeEpoch> CloudEpochAsync(Guid epochId)
    {
        await using var db = CloudDb();
        return await db.SyncHomeEpochs.AsNoTracking().SingleAsync(e => e.EpochId == epochId);
    }

    private async Task<List<SyncReceivedEvent>> ReceivedAsync(Guid epochId)
    {
        await using var db = CloudDb();
        return await db.SyncReceivedEvents.AsNoTracking().Where(r => r.EpochId == epochId).OrderBy(r => r.Seq).ToListAsync();
    }

    private async Task<DesktopSyncStatusResponse> StatusAsync(SyncOptions? options = null)
    {
        var result = await new DesktopSyncController().Status(HomeDb(), options ?? _options);
        return (DesktopSyncStatusResponse)Assert.IsType<OkObjectResult>(result.Result).Value!;
    }

    private static void AssertGapless(IEnumerable<SyncOutboxRow> rows, Guid epochId)
    {
        var seqs = rows.Where(r => r.EpochId == epochId).Select(r => r.Seq!.Value).OrderBy(s => s).ToList();
        Assert.Equal(Enumerable.Range(1, seqs.Count).Select(i => (long)i), seqs);
    }

    [Fact]
    public async Task Upload_FirstRound_OpensAnnouncesTranslatesAndAcks()
    {
        await ReceiveAsync(3m);

        await DrainAsync(Uploader());

        var link = await LinkAsync();
        var epochId = link.CurrentEpochId!.Value;
        Assert.True(link.EpochAnnounced);
        Assert.Null(link.LastError);
        Assert.NotNull(link.LastAckAt);
        var rows = (await OutboxAsync()).Where(r => r.SupersededAt == null).ToList();
        Assert.All(rows, r => Assert.NotNull(r.AckedAt));
        AssertGapless(rows, epochId);
        Assert.Equal(link.NextSeq - 1, (await CloudEpochAsync(epochId)).AppliedThroughSeq);
        Assert.Equal(await LocalOnHandAsync(), await MirrorAsync());
        Assert.Equal((epochId, link.NextSeq - 1), Witness().Read());
    }

    [Fact]
    public async Task Upload_OldestFirst_SequencesGapless_UnderConcurrentSales()
    {
        await DrainAsync(Uploader());
        var till = await OpenTillAsync(HomeCo(), _main);

        var sales = Enumerable.Range(0, 20).Select(_ => Task.Run(() => SaleAsync(HomeCo(), till))).ToList();
        var uploading = Task.Run(async () =>
        {
            var uploader = Uploader();
            while (!sales.All(s => s.IsCompleted))
            {
                var result = await uploader.RunOnceAsync();
                Assert.Null(result.Error);
            }
        });
        await Task.WhenAll(sales);
        await uploading;
        await DrainAsync(Uploader());

        var link = await LinkAsync();
        var epochId = link.CurrentEpochId!.Value;
        var rows = (await OutboxAsync()).Where(r => r.SupersededAt == null).ToList();
        Assert.True(rows.Count(r => r.Kind == SyncEventKind.StockPosted) >= 20);
        Assert.All(rows, r => Assert.NotNull(r.AckedAt));
        AssertGapless(rows, epochId);
        var received = await ReceivedAsync(epochId);
        Assert.Equal(rows.Where(r => r.EpochId == epochId).OrderBy(r => r.Seq).Select(r => (r.Seq!.Value, r.EventId)),
            received.Select(r => (r.Seq, r.EventId)));
        Assert.Equal(await LocalOnHandAsync(), await MirrorAsync());
        Assert.Equal(80m, await MirrorAsync());
    }

    [Fact]
    public async Task Upload_Sequencing_WaitsForOlderTransactionStillOpen()
    {
        await DrainAsync(Uploader());
        var payload = JsonSerializer.Serialize(new StockPostedPayload(1, "StockDocument", Guid.NewGuid(), "SD", Mar5,
            [new MoveLine(Guid.CreateVersion7(), _c.Laptop, _main, "", 0m, "Receipt")]), Web);

        var slowEventId = Guid.CreateVersion7();
        await using var slow = new NpgsqlConnection(_homeCs);
        await slow.OpenAsync();
        await using var transaction = await slow.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO sync_outbox (\"EventId\", \"CompanyId\", \"Kind\", \"Payload\", \"CreatedAt\") VALUES (@e, @c, 'StockPosted', @p::jsonb, now()) RETURNING \"Id\"",
            slow, transaction))
        {
            insert.Parameters.AddWithValue("e", slowEventId);
            insert.Parameters.AddWithValue("c", _c.Id);
            insert.Parameters.AddWithValue("p", payload);
            await insert.ExecuteScalarAsync();
        }
        var later = new SyncOutboxRow
        {
            EventId = Guid.CreateVersion7(), CompanyId = _c.Id, Kind = SyncEventKind.StockPosted, Payload = payload, CreatedAt = DateTimeOffset.UtcNow,
        };
        var db = HomeDb();
        db.SyncOutbox.Add(later);
        await db.SaveChangesAsync();

        var uploader = Uploader();
        for (var i = 0; i < 3; i++) await uploader.RunOnceAsync();
        Assert.Null((await HomeDb().SyncOutbox.AsNoTracking().SingleAsync(r => r.Id == later.Id)).Seq);

        await transaction.CommitAsync();
        await DrainAsync(uploader);

        var rows = await OutboxAsync();
        var earlier = rows.Single(r => r.EventId == slowEventId);
        Assert.True(earlier.Id < later.Id);
        Assert.Equal(earlier.Seq + 1, rows.Single(r => r.Id == later.Id).Seq);
        AssertGapless((await OutboxAsync()).Where(r => r.SupersededAt == null), (await LinkAsync()).CurrentEpochId!.Value);
    }

    [Fact]
    public async Task Upload_BatchCappedAt200()
    {
        await DrainAsync(Uploader());
        var db = HomeDb();
        var payload = JsonSerializer.Serialize(new StockPostedPayload(1, "StockDocument", Guid.NewGuid(), null, Mar5,
            [new MoveLine(Guid.CreateVersion7(), _c.Laptop, _main, "", 0m, "Receipt")]), Web);
        db.SyncOutbox.AddRange(Enumerable.Range(0, 250).Select(_ => new SyncOutboxRow
        {
            EventId = Guid.CreateVersion7(), CompanyId = _c.Id, Kind = SyncEventKind.StockPosted, Payload = payload, CreatedAt = DateTimeOffset.UtcNow,
        }));
        await db.SaveChangesAsync();
        var before = (await LinkAsync()).NextSeq;

        var uploader = Uploader();
        UploadResult first;
        var rounds = 0;
        do
        {
            first = await uploader.RunOnceAsync();
            if (first.Sent == 0) await Task.Delay(100);
        }
        while (first.Sent == 0 && ++rounds < 100);

        Assert.Equal(200, first.Sent);
        Assert.Equal(before + 200, (await LinkAsync()).NextSeq);
        Assert.True(first.More);
        await DrainAsync(uploader);
        Assert.Equal(before + 250, (await LinkAsync()).NextSeq);
    }

    [Fact]
    public async Task Upload_KillAfterSequenceCommit_ResendsSameSeq()
    {
        await DrainAsync(Uploader());
        await ReceiveAsync(2m);
        var hook = NewHook();
        hook.Intercept = (request, forward) => request.RequestUri!.AbsolutePath.EndsWith("/events")
            ? throw new HttpRequestException("killed")
            : forward();
        var clock = new ManualClock(DateTimeOffset.UtcNow);

        var killed = await Uploader(hook, clock).RunOnceAsync();

        Assert.Equal(SyncUploader.Unreachable, killed.Error);
        var pending = (await OutboxAsync()).Single(r => r.AckedAt == null && r.SupersededAt == null);
        Assert.NotNull(pending.Seq);

        clock.Now = clock.Now.AddMinutes(1);
        var retried = await Uploader(clock: clock).RunOnceAsync();

        Assert.Null(retried.Error);
        var row = (await OutboxAsync()).Single(r => r.Id == pending.Id);
        Assert.Equal((pending.EpochId, pending.Seq), (row.EpochId, row.Seq));
        Assert.NotNull(row.AckedAt);
        var received = (await ReceivedAsync(row.EpochId!.Value)).Single(r => r.Seq == row.Seq);
        Assert.Equal(pending.EventId, received.EventId);
        Assert.Equal(await LocalOnHandAsync(), await MirrorAsync());
    }

    [Fact]
    public async Task Upload_AckLost_RetrySameBatch_AppliedOnce()
    {
        await DrainAsync(Uploader());
        await ReceiveAsync(4m);
        var lost = 0;
        var hook = NewHook();
        hook.Intercept = async (request, forward) =>
        {
            var response = await forward();
            if (request.RequestUri!.AbsolutePath.EndsWith("/events") && Interlocked.Increment(ref lost) == 1) throw new HttpRequestException("ack lost");
            return response;
        };
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var uploader = Uploader(hook, clock);

        Assert.Equal(SyncUploader.Unreachable, (await uploader.RunOnceAsync()).Error);
        Assert.Contains(await OutboxAsync(), r => r.AckedAt == null && r.SupersededAt == null);
        clock.Now = clock.Now.AddMinutes(1);
        var retried = await uploader.RunOnceAsync();

        Assert.Null(retried.Error);
        Assert.Equal(1, retried.Sent);
        Assert.All((await OutboxAsync()).Where(r => r.SupersededAt == null), r => Assert.NotNull(r.AckedAt));
        Assert.Equal(104m, await MirrorAsync());
        Assert.Equal(await LocalOnHandAsync(), await MirrorAsync());
        await using var cloud = CloudDb();
        Assert.Equal(1, await cloud.MirrorStockMoves.CountAsync(m => m.HomeId == _home));
    }

    private async Task RollCloudBackAsync(Guid epochId, long appliedThrough)
    {
        await using var db = CloudDb();
        await db.SyncReceivedEvents.Where(r => r.EpochId == epochId && r.Seq > appliedThrough).ExecuteDeleteAsync();
        await db.SyncHomeEpochs.Where(e => e.EpochId == epochId).ExecuteUpdateAsync(s => s.SetProperty(e => e.AppliedThroughSeq, appliedThrough));
    }

    [Fact]
    public async Task Upload_Gap_RewindsToExpected()
    {
        await DrainAsync(Uploader());
        await ReceiveAsync();
        await ReceiveAsync();
        await ReceiveAsync();
        await DrainAsync(Uploader());
        var link = await LinkAsync();
        var epochId = link.CurrentEpochId!.Value;
        var high = link.NextSeq - 1;
        await RollCloudBackAsync(epochId, high - 2);
        await ReceiveAsync();

        var uploader = Uploader();
        var gap = await uploader.RunOnceAsync();

        Assert.Null(gap.Error);
        Assert.True(gap.More);
        Assert.Equal(0, gap.Sent);
        await DrainAsync(uploader);

        var rows = (await OutboxAsync()).Where(r => r.EpochId == epochId).ToList();
        Assert.Equal(epochId, (await LinkAsync()).CurrentEpochId);
        Assert.Equal(high + 1, (await CloudEpochAsync(epochId)).AppliedThroughSeq);
        Assert.Equal(rows.OrderBy(r => r.Seq).Select(r => (r.Seq!.Value, r.EventId)), (await ReceivedAsync(epochId)).Select(r => (r.Seq, r.EventId)));
        Assert.Equal(await LocalOnHandAsync(), await MirrorAsync());
    }

    [Fact]
    public async Task Upload_GapBeyondRetention_OpensNewEpoch()
    {
        await DrainAsync(Uploader());
        await ReceiveAsync();
        await ReceiveAsync();
        await DrainAsync(Uploader());
        var link = await LinkAsync();
        var epochId = link.CurrentEpochId!.Value;
        await RollCloudBackAsync(epochId, link.NextSeq - 2);
        var clock = new ManualClock(DateTimeOffset.UtcNow.AddDays(91));
        Assert.True(await Uploader(clock: clock).PruneAsync() > 0);
        await ReceiveAsync();

        await DrainAsync(Uploader(clock: clock));

        var after = await LinkAsync();
        Assert.NotEqual(epochId, after.CurrentEpochId);
        var opened = await CloudEpochAsync(after.CurrentEpochId!.Value);
        Assert.Equal(SyncUploader.GapUnrecoverable, opened.Reason);
        Assert.Equal(epochId, opened.PreviousEpochId);
        Assert.NotNull((await CloudEpochAsync(epochId)).ClosedAt);
        Assert.Equal(await LocalOnHandAsync(), await MirrorAsync());
        Assert.Equal(103m, await MirrorAsync());
    }

    [Fact]
    public async Task Upload_AckedRowsOlderThan90Days_Pruned()
    {
        await DrainAsync(Uploader());
        await ReceiveAsync();
        await DrainAsync(Uploader());
        await ReceiveAsync();
        var unsequenced = (await OutboxAsync()).Single(r => r.AckedAt == null);
        var acked = (await OutboxAsync()).Count(r => r.AckedAt != null);

        Assert.Equal(0, await Uploader(clock: new ManualClock(DateTimeOffset.UtcNow.AddDays(89))).PruneAsync());
        Assert.Equal(acked, await Uploader(clock: new ManualClock(DateTimeOffset.UtcNow.AddDays(91))).PruneAsync());

        var left = await OutboxAsync();
        Assert.Equal(unsequenced.Id, Assert.Single(left).Id);
    }

    [Fact]
    public async Task Upload_SupersededRowsOlderThan90Days_Pruned()
    {
        await DrainAsync(Uploader());
        await ReceiveAsync();
        var row = (await OutboxAsync()).Single(r => r.AckedAt == null);
        await HomeDb().SyncOutbox.Where(r => r.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.SupersededAt, DateTimeOffset.UtcNow));

        await Uploader(clock: new ManualClock(DateTimeOffset.UtcNow.AddDays(89))).PruneAsync();
        Assert.Contains(await OutboxAsync(), r => r.Id == row.Id);
        await Uploader(clock: new ManualClock(DateTimeOffset.UtcNow.AddDays(91))).PruneAsync();
        Assert.DoesNotContain(await OutboxAsync(), r => r.Id == row.Id);
    }

    [Fact]
    public async Task Upload_Refused_HoldsQueue_StatusShowsReason()
    {
        await DrainAsync(Uploader());
        await using (var cloud = CloudDb())
        {
            await cloud.WarehouseHomes.Where(h => h.WarehouseId == _cloudWarehouse).ExecuteDeleteAsync();
        }
        await ReceiveAsync();
        var clock = new ManualClock(DateTimeOffset.UtcNow);

        var result = await Uploader(clock: clock).RunOnceAsync();

        Assert.Equal("SyncRefused:WarehouseNotHomedHere", result.Error);
        Assert.Equal(clock.Now.AddSeconds(5), result.RetryAt);
        var link = await LinkAsync();
        Assert.Equal("SyncRefused:WarehouseNotHomedHere", link.LastError);
        Assert.Equal(1, link.FailureCount);
        Assert.Single(await OutboxAsync(), r => r.AckedAt == null);
        var status = await StatusAsync();
        Assert.Equal("SyncRefused:WarehouseNotHomedHere", status.LastError);
        Assert.Equal(1, status.Unsent);
    }

    [Fact]
    public async Task Upload_Revoked_StopsAndReports()
    {
        await using (var cloud = CloudDb())
        {
            await cloud.SyncHomes.Where(h => h.Id == _home).ExecuteUpdateAsync(s => s.SetProperty(h => h.RevokedAt, DateTimeOffset.UtcNow));
        }
        var hook = NewHook();
        var clock = new ManualClock(DateTimeOffset.UtcNow);

        var first = await Uploader(hook, clock).RunOnceAsync();
        clock.Now = clock.Now.AddHours(1);
        var second = await Uploader(hook, clock).RunOnceAsync();

        Assert.Equal(SyncUploader.Revoked, first.Error);
        Assert.Equal(SyncUploader.Revoked, second.Error);
        Assert.Equal(1, hook.Calls);
        Assert.Equal(SyncUploader.Revoked, (await LinkAsync()).LastError);
        Assert.Equal(SyncUploader.Revoked, (await StatusAsync()).LastError);
    }

    [Fact]
    public async Task Upload_CloudDown_BacksOff_5_30_120_600()
    {
        var hook = NewHook();
        hook.Intercept = (_, _) => throw new HttpRequestException("connection refused");
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualClock(start);
        var uploader = Uploader(hook, clock);
        var waits = new List<double>();

        for (var i = 0; i < 6; i++)
        {
            var result = await uploader.RunOnceAsync();
            Assert.Equal(SyncUploader.Unreachable, result.Error);
            var wait = (result.RetryAt!.Value - clock.Now).TotalSeconds;
            waits.Add(wait);
            var calls = hook.Calls;
            clock.Now = result.RetryAt.Value.AddSeconds(-1);
            Assert.Equal(SyncUploader.Unreachable, (await uploader.RunOnceAsync()).Error);
            Assert.Equal(calls, hook.Calls);
            clock.Now = result.RetryAt.Value;
        }

        Assert.Equal([5d, 30d, 120d, 600d, 600d, 600d], waits);
        Assert.Equal(6, hook.Calls);
        Assert.Equal(6, (await LinkAsync()).FailureCount);

        hook.Intercept = null;
        await DrainAsync(uploader);
        var link = await LinkAsync();
        Assert.Equal(0, link.FailureCount);
        Assert.Null(link.NextAttemptAt);
        Assert.Null(link.LastError);
    }

    [Fact]
    public async Task Upload_UnmappedItem_HoldsQueue_StatusShowsCode()
    {
        await DrainAsync(Uploader());
        var stray = await AddItemAsync(HomeCo(), 77, "Pa hartë");
        await ReceiveAsync(2m);
        await ReceiveAsync(1m, stray.Id);
        await ReceiveAsync(5m);
        var uploader = Uploader();

        for (var i = 0; i < 50 && (await LinkAsync()).LastError is null; i++)
        {
            await uploader.RunOnceAsync();
            await Task.Delay(50);
        }

        Assert.Equal("UnmappedItem:77", (await LinkAsync()).LastError);
        Assert.Equal("UnmappedItem:77", (await StatusAsync()).LastError);
        Assert.Equal(102m, await MirrorAsync());
        Assert.Equal(2, (await OutboxAsync()).Count(r => r.AckedAt == null));
        var held = await uploader.RunOnceAsync();
        Assert.Equal(0, held.Sent);
        Assert.Equal(2, (await OutboxAsync()).Count(r => r.AckedAt == null));

        var db = HomeDb();
        db.SyncIdMaps.Add(new SyncIdMap { EntityType = IdTranslator.ItemEntity, LocalId = stray.Id, CloudId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        await DrainAsync(uploader);

        Assert.Null((await LinkAsync()).LastError);
        Assert.Equal(107m, await MirrorAsync());
    }

    [Fact]
    public async Task Upload_UnmappedWarehouse_HoldsQueue()
    {
        await DrainAsync(Uploader());
        var db = HomeDb();
        db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = _other, CompanyId = _c.Id, HomeId = _home, AssignedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var code = (await HomeDb().Warehouses.AsNoTracking().SingleAsync(w => w.Id == _other)).Code;
        await ReceiveAsync(1m, warehouseId: _other);
        var uploader = Uploader();

        for (var i = 0; i < 50 && (await LinkAsync()).LastError is null; i++)
        {
            await uploader.RunOnceAsync();
            await Task.Delay(50);
        }

        Assert.Equal($"UnmappedWarehouse:{code}", (await LinkAsync()).LastError);
        Assert.Single(await OutboxAsync(), r => r.AckedAt == null);
    }

    private Hook InflatedAppliedThrough(long by)
    {
        var hook = NewHook();
        hook.Intercept = async (request, forward) =>
        {
            var response = await forward();
            if (!request.RequestUri!.AbsolutePath.EndsWith("/events") || !response.IsSuccessStatusCode) return response;
            var body = System.Text.Json.Nodes.JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            body["appliedThrough"] = body["appliedThrough"]!.GetValue<long>() + by;
            return new HttpResponseMessage(response.StatusCode) { Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json") };
        };
        return hook;
    }

    [Fact]
    public async Task Upload_AppliedThroughBeyondSent_AcksOnlyWhatWasSent()
    {
        await DrainAsync(Uploader());
        var stray = await AddItemAsync(HomeCo(), 78, "Pa hartë");
        await ReceiveAsync(2m);
        await ReceiveAsync(1m, stray.Id);

        var result = await Uploader(InflatedAppliedThrough(1)).RunOnceAsync();

        Assert.Equal(1, result.Sent);
        var held = (await OutboxAsync()).Single(r => r.Payload.Contains(stray.Id.ToString()));
        Assert.NotNull(held.Seq);
        Assert.Equal((await LinkAsync()).NextSeq - 1, held.Seq);
        Assert.Null(held.AckedAt);
        Assert.Equal(102m, await MirrorAsync());
    }

    [Fact]
    public async Task Upload_CloudAppliedBeyondPcSequence_OpensNewEpoch()
    {
        await DrainAsync(Uploader());
        var epochId = (await LinkAsync()).CurrentEpochId!.Value;
        await ReceiveAsync(3m);

        var result = await Uploader(InflatedAppliedThrough(10)).RunOnceAsync();

        Assert.Null(result.Error);
        Assert.True(result.More);
        var link = await LinkAsync();
        Assert.NotEqual(epochId, link.CurrentEpochId);
        await DrainAsync(Uploader());
        Assert.Equal(SyncUploader.CloudAheadReason, (await CloudEpochAsync(link.CurrentEpochId!.Value)).Reason);
        Assert.Equal(await LocalOnHandAsync(), await MirrorAsync());
    }

    [Fact]
    public async Task Upload_CloudAheadAgainWithin5Minutes_BacksOffInsteadOfNewEpoch()
    {
        await DrainAsync(Uploader());
        await ReceiveAsync(3m);
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var hook = InflatedAppliedThrough(10);

        Assert.Null((await Uploader(hook, clock).RunOnceAsync()).Error);
        var ahead = (await LinkAsync()).CurrentEpochId;
        await ReceiveAsync(1m);
        clock.Now = clock.Now.AddMinutes(1);
        var held = await Uploader(hook, clock).RunOnceAsync();

        Assert.Equal(SyncUploader.CloudErrorPrefix + SyncUploader.CloudAheadReason, held.Error);
        Assert.Equal(clock.Now + SyncUploader.BackoffAfter(1), held.RetryAt);
        Assert.Equal(ahead, (await LinkAsync()).CurrentEpochId);

        clock.Now = clock.Now.AddMinutes(5);
        Assert.Null((await Uploader(hook, clock).RunOnceAsync()).Error);
        Assert.NotEqual(ahead, (await LinkAsync()).CurrentEpochId);
    }

    [Fact]
    public async Task Upload_TwoWorkers_OneSends()
    {
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var hook = NewHook();
        hook.Intercept = async (_, forward) =>
        {
            entered.TrySetResult();
            await release.Task;
            return await forward();
        };
        var other = NewHook();

        var first = Task.Run(() => Uploader(hook).RunOnceAsync());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = await Uploader(other).RunOnceAsync();
        release.SetResult();
        var firstResult = await first;

        Assert.Equal(SyncUploader.Busy, second.Error);
        Assert.Equal(0, other.Calls);
        Assert.Null(firstResult.Error);
        await DrainAsync(Uploader());
    }

    [Fact]
    public async Task Upload_SequenceConflict_OpensNewEpoch()
    {
        await DrainAsync(Uploader());
        await ReceiveAsync();
        await DrainAsync(Uploader());
        var epochId = (await LinkAsync()).CurrentEpochId!.Value;
        var last = (await OutboxAsync()).Where(r => r.EpochId == epochId).MaxBy(r => r.Seq)!;
        await HomeDb().SyncOutbox.Where(r => r.Id == last.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.EventId, Guid.CreateVersion7()).SetProperty(r => r.AckedAt, (DateTimeOffset?)null));

        var result = await Uploader().RunOnceAsync();

        Assert.Null(result.Error);
        Assert.True(result.More);
        var link = await LinkAsync();
        Assert.NotEqual(epochId, link.CurrentEpochId);
        await DrainAsync(Uploader());
        Assert.Equal(SyncUploader.SequenceConflictReason, (await CloudEpochAsync(link.CurrentEpochId!.Value)).Reason);
        Assert.Equal(await LocalOnHandAsync(), await MirrorAsync());
    }

    [Fact]
    public async Task Upload_NewEpochReason_OpensEpochBeforeSending()
    {
        await DrainAsync(Uploader());
        var old = (await LinkAsync()).CurrentEpochId!.Value;
        await ReceiveAsync(6m);
        await HomeDb().SyncLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.NewEpochReason, HomeEpochs.Restore));
        var hook = NewHook();

        await DrainAsync(Uploader(hook));

        var link = await LinkAsync();
        Assert.NotEqual(old, link.CurrentEpochId);
        Assert.Null(link.NewEpochReason);
        Assert.EndsWith("/api/sync/epochs", hook.Paths.First());
        var received = await ReceivedAsync(link.CurrentEpochId!.Value);
        Assert.Equal(SyncEventKind.Rebase, received.First().Kind);
        var opened = await CloudEpochAsync(link.CurrentEpochId!.Value);
        Assert.Equal(HomeEpochs.Restore, opened.Reason);
        Assert.NotNull((await CloudEpochAsync(old)).ClosedAt);
        Assert.Equal(106m, await MirrorAsync());
        Assert.Equal(await LocalOnHandAsync(), await MirrorAsync());
    }

    [Fact]
    public async Task Upload_EpochAnnouncedButClosedOnCloud_OpensNewEpoch()
    {
        await DrainAsync(Uploader());
        var old = (await LinkAsync()).CurrentEpochId!.Value;
        await using (var cloud = CloudDb())
        {
            await cloud.SyncHomeEpochs.Where(e => e.EpochId == old).ExecuteUpdateAsync(s => s.SetProperty(e => e.ClosedAt, DateTimeOffset.UtcNow));
        }
        await ReceiveAsync();

        await DrainAsync(Uploader());

        var link = await LinkAsync();
        Assert.NotEqual(old, link.CurrentEpochId);
        Assert.Equal(SyncUploader.EpochClosedReason, (await CloudEpochAsync(link.CurrentEpochId!.Value)).Reason);
        Assert.Equal(await LocalOnHandAsync(), await MirrorAsync());
    }

    [Fact]
    public async Task Upload_TokenOnlyInAuthorizationHeader_NeverInErrorsLogsOrStatus()
    {
        var logger = new CapturingLogger();
        var hook = NewHook();
        hook.Intercept = (_, _) => throw new HttpRequestException("connection refused");
        var clock = new ManualClock(DateTimeOffset.UtcNow);

        var down = await Uploader(hook, clock, logger).RunOnceAsync();
        hook.Intercept = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://elsewhere.example/") } });
        clock.Now = clock.Now.AddHours(1);
        var redirected = await Uploader(hook, clock, logger).RunOnceAsync();
        await using (var cloud = CloudDb())
        {
            await cloud.SyncHomes.Where(h => h.Id == _home).ExecuteUpdateAsync(s => s.SetProperty(h => h.RevokedAt, DateTimeOffset.UtcNow));
        }
        hook.Intercept = null;
        clock.Now = clock.Now.AddHours(1);
        var revoked = await Uploader(hook, clock, logger).RunOnceAsync();

        Assert.Equal(SyncUploader.Unreachable, down.Error);
        Assert.Equal("SyncCloudError:302", redirected.Error);
        Assert.Equal(SyncUploader.Revoked, revoked.Error);
        Assert.Equal(3, hook.Calls);
        Assert.All(hook.Authorizations, a => Assert.Equal("Bearer " + _token, a));
        Assert.NotEmpty(logger.Lines);
        Assert.DoesNotContain(logger.Lines, l => l.Contains(_token, StringComparison.Ordinal));
        var status = await StatusAsync();
        Assert.DoesNotContain(_token, JsonSerializer.Serialize(status, Web), StringComparison.Ordinal);
        Assert.DoesNotContain(_token, (await LinkAsync()).LastError ?? "", StringComparison.Ordinal);
        Assert.False(SyncCloudClient.CreatePrimaryHandler().AllowAutoRedirect);
        Assert.Equal(TimeSpan.FromSeconds(30), SyncCloudClient.Timeout);
    }

    [Fact]
    public async Task Status_ReportsQueue_AckAndUnhomedMoves()
    {
        await ReceiveAsync();
        await DrainAsync(Uploader());
        await ReceiveAsync();
        await ReceiveAsync();
        await PostDocumentAsync(HomeCo(), new SaveStockDocumentRequest(StockDocumentType.Receipt, Mar5, _other,
            new List<StockDocumentLineRequest> { new(_c.Laptop, 1m, 100m) }, PartnerId: _c.Vendor));
        await HomeDb().SyncLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.HeldMasterItems, "[{\"code\":1},{\"code\":2}]"));

        var status = await StatusAsync();

        var link = await LinkAsync();
        var oldest = (await OutboxAsync()).Where(r => r.AckedAt == null && r.SupersededAt == null).Min(r => r.CreatedAt);
        Assert.True(status.Paired);
        Assert.Equal(_home, status.HomeId);
        Assert.Equal("http://localhost/", status.CloudUrl);
        Assert.Equal(link.CurrentEpochId, status.EpochId);
        Assert.Equal(link.NextSeq - 1, status.LastAckedSeq);
        Assert.Equal(2, status.Unsent);
        Assert.Equal(oldest, status.OldestUnsentAt);
        Assert.Equal(link.LastAckAt, status.LastAckAt);
        Assert.Null(status.LastError);
        Assert.Equal(2, status.HeldMasterRows);
        Assert.Equal(1, status.MovesInUnhomedWarehouses);
    }

    [Fact]
    public async Task Status_Unpaired_ReportsNotPaired()
    {
        var status = await StatusAsync(SyncOptions.From(new ConfigurationBuilder().Build(), new DesktopOptions { Enabled = true }));

        Assert.False(status.Paired);
        Assert.Null(status.HomeId);
        Assert.Equal(0, status.Unsent);
    }

    [Fact]
    public async Task Signal_WakesWaiter_TimeoutOtherwise()
    {
        var signal = new SyncCaptureSignal();

        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None));
        signal.Notify();
        signal.Notify();
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task UploadJob_RegisteredOnlyWhenPairedAndJobsEnabled(bool paired, bool jobs)
    {
        await using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", _homeCs);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("BackgroundJobs:Enabled", jobs ? "true" : "false");
            b.UseSetting("Desktop:Enabled", "true");
            b.UseSetting("Desktop:LaunchSecret", "s3cret");
            b.UseSetting("Desktop:DataDirectory", _dataDir);
            if (paired)
            {
                foreach (var (key, value) in PairedConfig("http://127.0.0.1:9/").AsEnumerable()) b.UseSetting(key, value);
            }
        });

        var hosted = host.Services.GetServices<IHostedService>().Select(s => s.GetType()).ToList();
        Assert.Equal(paired && jobs, hosted.Contains(typeof(SyncUploadJob)));
        using var scope = host.Services.CreateScope();
        Assert.Equal(paired, scope.ServiceProvider.GetService<SyncUploader>() is not null);
        Assert.Equal(paired, scope.ServiceProvider.GetService<ISyncCaptureSignal>() is SyncCaptureSignal);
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
        new ConfigurationBuilder().Build(), allowDevFallback: true);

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

    private sealed record Till(Guid SessionId, Guid Cash);

    private static async Task<Till> OpenTillAsync(StockCo c, Guid warehouseId)
    {
        var store = (StoreResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).CreateStore(c.Id,
            new SaveStoreRequest("PR1", "Prishtina 1", "Rr. Agim Ramadani", 1, "Prishtinë", warehouseId))).Result).Value!;
        var register = (RegisterResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).CreateRegister(c.Id,
            new SaveRegisterRequest(store.Id, "K1", "Arka 1", RegisterProfile.Retail, FiscalMode.Training, 1, c.Account("100100")))).Result).Value!;
        var session = (SessionSummaryResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).OpenSession(c.Id, register.Id, new OpenSessionRequest(50m))).Result).Value!;
        var cash = (await c.Db.PaymentMethods.AsNoTracking().FirstAsync(m => m.CompanyId == c.Id && m.Kind == PaymentMethodKind.Cash)).Id;
        return new Till(session.Id, cash);
    }

    private static async Task<PosOrderResponse> SaleAsync(StockCo c, Till till) =>
        (PosOrderResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).SubmitOrder(c.Id,
            new PosOrderRequest(Guid.NewGuid(), till.SessionId, PosOrderKind.Sale, new DateTime(2026, 10, 31, 10, 0, 0, DateTimeKind.Utc),
                new List<PosOrderLineRequest> { new(c.Laptop, "Laptop", 1m, 236m, null) }, new List<PosPaymentRequest> { new(till.Cash, 236m) }))).Result).Value!;
}
