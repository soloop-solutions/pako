using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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

public abstract class SyncScenarioHarness : IAsyncLifetime
{
    private protected static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private protected static readonly DateTimeOffset PairedAt = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private protected readonly List<PakoDbContext> _contexts = new();
    private protected readonly ManualClock _clock = new(DateTimeOffset.UtcNow);
    private protected string _cloudCs = null!;
    private protected WebApplicationFactory<Program> _cloud = null!;
    private protected StockCo _cloudCo = null!;
    private protected Guid _cloudMouse;
    private protected Site _a = null!;
    private protected Site _b = null!;

    private protected sealed class Site
    {
        public required string Name { get; init; }
        public required Guid Id { get; init; }
        public required string Cs { get; set; }
        public required string DataDir { get; init; }
        public required string Token { get; init; }
        public required StockCo C { get; init; }
        public required Guid Main { get; init; }
        public required Guid Shop { get; init; }
        public required Guid Mouse { get; init; }
        public required Guid CloudWarehouse { get; init; }
        public required Faults Faults { get; init; }
        public required HttpClient Http { get; init; }
        public required SyncOptions Options { get; init; }
    }

    public virtual async Task InitializeAsync()
    {
        await using (var cloudDb = await CloudDatabaseAsync())
        {
            _cloudCs = cloudDb.Database.GetConnectionString()!;
            _cloudCo = await SeedAsync(cloudDb);
            _cloudMouse = (await AddItemAsync(_cloudCo, 2, "Mouse")).Id;
        }
        _cloud = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", _cloudCs);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("BackgroundJobs:Enabled", "false");
        });

        _a = await SiteAsync("Prizren", _cloudCo.MainWarehouse);
        _b = await SiteAsync("Peja", _cloudCo.ShopWarehouse);
        await DrainAsync(_a);
        await DrainAsync(_b);
    }

    public virtual async Task DisposeAsync()
    {
        foreach (var db in _contexts) await db.DisposeAsync();
        foreach (var site in new[] { _a, _b }.Where(s => s is not null))
        {
            site.Http.Dispose();
            try { Directory.Delete(site.DataDir, true); } catch (IOException) { }
        }
        await _cloud.DisposeAsync();
    }

    private protected async Task<Site> SiteAsync(string name, Guid cloudWarehouse)
    {
        var homeId = Guid.NewGuid();
        var db = await HomeDatabaseAsync(name);
        _contexts.Add(db);
        var cs = db.Database.GetConnectionString()!;
        var c = await SeedAsync(db);
        var main = (await Stock(c).DefaultWarehouseAsync(c.Id)).Id;
        await db.SaveChangesAsync();
        var shop = main == c.MainWarehouse ? c.ShopWarehouse : c.MainWarehouse;
        var mouse = (await AddItemAsync(c, 2, "Mouse")).Id;
        await BillAsync(c, c.Laptop, Mar1, 100, 118m);
        await BillAsync(c, mouse, Mar1, 50, 11.8m);

        var (token, hash) = HomeTokens.Generate();
        await using (var cloud = CloudDb())
        {
            cloud.SyncHomes.Add(new SyncHome { Id = homeId, CompanyId = _cloudCo.Id, Name = name, CreatedAt = DateTimeOffset.UtcNow });
            cloud.SyncHomeCredentials.Add(new SyncHomeCredential
            {
                Id = HomeTokens.CredentialId(token), CompanyId = _cloudCo.Id, HomeId = homeId, TokenHash = hash, CreatedAt = DateTimeOffset.UtcNow,
            });
            await cloud.SaveChangesAsync();
            cloud.WarehouseHomes.Add(new WarehouseHome { WarehouseId = cloudWarehouse, CompanyId = _cloudCo.Id, HomeId = homeId, AssignedAt = DateTimeOffset.UtcNow });
            await cloud.SaveChangesAsync();
        }

        var link = Context(cs);
        link.WarehouseHomes.Add(new WarehouseHome { WarehouseId = main, CompanyId = c.Id, HomeId = homeId, AssignedAt = DateTimeOffset.UtcNow });
        link.SyncLinks.Add(new SyncLink { HomeId = homeId, LocalCompanyId = c.Id, CloudCompanyId = _cloudCo.Id, CloudUrl = "http://localhost/", PairedAt = PairedAt });
        link.SyncIdMaps.Add(new SyncIdMap { EntityType = IdTranslator.WarehouseEntity, LocalId = main, CloudId = cloudWarehouse, CreatedAt = DateTimeOffset.UtcNow });
        link.SyncIdMaps.Add(new SyncIdMap { EntityType = IdTranslator.ItemEntity, LocalId = c.Laptop, CloudId = _cloudCo.Laptop, CreatedAt = DateTimeOffset.UtcNow });
        link.SyncIdMaps.Add(new SyncIdMap { EntityType = IdTranslator.ItemEntity, LocalId = mouse, CloudId = _cloudMouse, CreatedAt = DateTimeOffset.UtcNow });
        await link.SaveChangesAsync();

        var dataDir = Path.Combine(Path.GetTempPath(), "pako-scenario-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        var faults = new Faults(_cloud.Server.CreateHandler());
        var options = SyncOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sync:CloudUrl"] = "http://localhost/",
            ["Sync:HomeId"] = homeId.ToString(),
            ["Sync:HomeToken"] = token,
            ["Sync:LocalCompanyId"] = c.Id.ToString(),
            ["Sync:CloudCompanyId"] = _cloudCo.Id.ToString(),
            ["Sync:PairedAt"] = PairedAt.ToString("O"),
        }).Build(), new DesktopOptions { Enabled = true });
        return new Site
        {
            Name = name, Id = homeId, Cs = cs, DataDir = dataDir, Token = token, C = c, Main = main, Shop = shop, Mouse = mouse,
            CloudWarehouse = cloudWarehouse, Faults = faults, Http = new HttpClient(faults, disposeHandler: true) { BaseAddress = new Uri("http://localhost/") },
            Options = options,
        };
    }

    private protected virtual Task<PakoDbContext> CloudDatabaseAsync() => PostgresTestDatabase.CreateAsync();

    private protected virtual Task<PakoDbContext> HomeDatabaseAsync(string name) => PostgresTestDatabase.CreateAsync();

    private protected PakoDbContext Context(string cs, ISyncSide? side = null, params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors)
    {
        var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(cs).AddInterceptors(interceptors).Options, null, side);
        _contexts.Add(db);
        return db;
    }

    private protected PakoDbContext HomeDb(Site s, ISyncSide? side = null) => Context(s.Cs, side);

    private protected PakoDbContext CloudDb() => new(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_cloudCs).Options);

    private protected StockCo HomeCo(Site s) => new()
    {
        Db = HomeDb(s, ISyncSide.Home(s.Id)), Id = s.C.Id, UserId = s.C.UserId, Customer = s.C.Customer, Vendor = s.C.Vendor, S18 = s.C.S18, B18 = s.C.B18,
        Laptop = s.C.Laptop, MainWarehouse = s.C.MainWarehouse, ShopWarehouse = s.C.ShopWarehouse,
    };

    private protected static EpochWitness Witness(Site s) => new(s.DataDir);

    private protected SyncUploader Uploader(Site s, params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors)
    {
        var db = Context(s.Cs, null, interceptors);
        return new SyncUploader(db, new HomeEpochs(db, Witness(s)), new IdTranslator(db), new SyncCloudClient(s.Http, s.Options), Witness(s),
            NullLogger<SyncUploader>.Instance, _clock);
    }

    private protected sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private protected sealed class Faults(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public volatile bool Down;
        public volatile bool TimedOut;
        public volatile bool Duplicate;
        public volatile bool DropResponses;
        public volatile bool ApplyThenAbort;
        public int Calls;
        public int Deliveries;
        public int Dropped;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            if (Down) throw new HttpRequestException("cloud down");
            if (TimedOut) throw new TaskCanceledException("timed out", new TimeoutException());
            var events = request.RequestUri!.AbsolutePath.EndsWith("/events", StringComparison.Ordinal);
            if (events && (DropResponses || ApplyThenAbort))
            {
                ApplyThenAbort = false;
                using (var lost = await Deliver(request, cancellationToken)) { }
                Interlocked.Increment(ref Dropped);
                throw new HttpRequestException("connection reset after the cloud answered");
            }
            if (Duplicate && request.Content is not null)
            {
                var body = await request.Content.ReadAsByteArrayAsync(cancellationToken);
                using (var first = await Deliver(Copy(request, body), cancellationToken)) { }
                request = Copy(request, body);
            }
            return await Deliver(request, cancellationToken);
        }

        private Task<HttpResponseMessage> Deliver(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Deliveries);
            return base.SendAsync(request, cancellationToken);
        }

        private static HttpRequestMessage Copy(HttpRequestMessage request, byte[] body)
        {
            var copy = new HttpRequestMessage(request.Method, request.RequestUri) { Content = new ByteArrayContent(body) };
            foreach (var header in request.Headers) copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            foreach (var header in request.Content!.Headers.Where(h => h.Key != "Content-Length")) copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return copy;
        }
    }

    private protected async Task DrainAsync(Site s)
    {
        var uploader = Uploader(s);
        for (var i = 0; i < 300; i++)
        {
            var result = await uploader.RunOnceAsync();
            if (result.Error is not null)
            {
                Assert.True(result.Error == SyncUploader.Unreachable && result.RetryAt is not null, result.Error);
                _clock.Now = result.RetryAt!.Value;
                continue;
            }
            if (result.Sent == 0 && !result.More && !await HomeDb(s).SyncOutbox.AnyAsync(r => r.AckedAt == null && r.SupersededAt == null)) return;
            if (result.Sent == 0 && !result.More) await Task.Delay(100);
        }
        Assert.Fail($"The outbox of {s.Name} did not drain.");
    }

    private protected async Task<UploadResult> FailingRoundAsync(Site s)
    {
        var result = await Uploader(s).RunOnceAsync();
        Assert.Equal(SyncUploader.Unreachable, result.Error);
        _clock.Now = result.RetryAt!.Value;
        return result;
    }

    private protected Task ReceiveAsync(Site s, decimal quantity, Guid? itemId = null, Guid? warehouseId = null) =>
        PostDocumentAsync(HomeCo(s), new SaveStockDocumentRequest(StockDocumentType.Receipt, Mar5, warehouseId ?? s.Main,
            new List<StockDocumentLineRequest> { new(itemId ?? s.C.Laptop, quantity, 100m) }, PartnerId: s.C.Vendor));

    private protected Task WriteOffAsync(Site s, decimal quantity, Guid itemId) =>
        PostDocumentAsync(HomeCo(s), new SaveStockDocumentRequest(StockDocumentType.WriteOff, Mar20, s.Main,
            new List<StockDocumentLineRequest> { new(itemId, quantity) }, Reason: WriteOffReason.Expired, AtkNoticeDate: Mar1));

    private protected Task<SyncLink> LinkAsync(Site s) => HomeDb(s).SyncLinks.AsNoTracking().SingleAsync();

    private protected Task<List<SyncOutboxRow>> OutboxAsync(Site s) => HomeDb(s).SyncOutbox.AsNoTracking().OrderBy(r => r.Id).ToListAsync();

    private protected async Task<List<(Guid Warehouse, Guid Item, string Lot, decimal Quantity)>> HomeStockAsync(Site s)
    {
        var db = HomeDb(s);
        Assert.False(await db.LotBalances.AnyAsync());
        var maps = await db.SyncIdMaps.AsNoTracking().ToListAsync();
        Guid Cloud(string entity, Guid local) => maps.Single(m => m.EntityType == entity && m.LocalId == local).CloudId;
        var rows = await (from b in db.StockBalances.AsNoTracking()
                          join l in db.StockLocations.AsNoTracking() on b.LocationId equals l.Id
                          join h in db.WarehouseHomes.AsNoTracking() on l.WarehouseId equals h.WarehouseId
                          where h.HomeId == s.Id && l.Usage == LocationUsage.Internal
                          group b by new { WarehouseId = l.WarehouseId!.Value, b.ItemId } into g
                          select new { g.Key.WarehouseId, g.Key.ItemId, Quantity = g.Sum(x => x.Quantity) }).ToListAsync();
        return rows.Where(r => r.Quantity != 0)
            .Select(r => (Cloud(IdTranslator.WarehouseEntity, r.WarehouseId), Cloud(IdTranslator.ItemEntity, r.ItemId), "", r.Quantity))
            .OrderBy(r => r.Item1).ThenBy(r => r.Item2).ToList();
    }

    private protected async Task<List<(Guid Warehouse, Guid Item, string Lot, decimal Quantity)>> MirrorStockAsync(Site s)
    {
        await using var db = CloudDb();
        var rows = await db.MirrorStockBalances.AsNoTracking().Where(b => b.HomeId == s.Id && b.Quantity != 0).ToListAsync();
        Assert.All(rows, r => Assert.Equal(_cloudCo.Id, r.CompanyId));
        return rows.Select(r => (r.WarehouseId, r.ItemId, r.LotKey, r.Quantity)).OrderBy(r => r.WarehouseId).ThenBy(r => r.ItemId).ToList();
    }

    private protected async Task AssertMirrorEqualsHomeAsync(Site s)
    {
        var home = await HomeStockAsync(s);
        Assert.NotEmpty(home);
        Assert.Equal(home, await MirrorStockAsync(s));
    }

    private protected async Task<List<(Guid Warehouse, Guid Item, string Lot, decimal Quantity)>> HomeLotStockAsync(Site s)
    {
        var db = HomeDb(s);
        var maps = await db.SyncIdMaps.AsNoTracking().ToListAsync();
        Guid Cloud(string entity, Guid local) => maps.Single(m => m.EntityType == entity && m.LocalId == local).CloudId;
        return (await HomeBalances.ReadAsync(db, s.Id)).Where(r => r.Quantity != 0)
            .Select(r => (Cloud(IdTranslator.WarehouseEntity, r.WarehouseId), Cloud(IdTranslator.ItemEntity, r.ItemId), r.LotNumber, r.Quantity))
            .OrderBy(r => r.Item1).ThenBy(r => r.Item2).ThenBy(r => r.LotNumber, StringComparer.Ordinal).ToList();
    }

    private protected async Task AssertMirrorEqualsHomeLotsAsync(Site s)
    {
        var home = await HomeLotStockAsync(s);
        Assert.NotEmpty(home);
        var mirror = (await MirrorStockAsync(s)).OrderBy(r => r.Warehouse).ThenBy(r => r.Item).ThenBy(r => r.Lot, StringComparer.Ordinal).ToList();
        Assert.Equal(home, mirror);
    }

    private protected IReadOnlyDictionary<string, string?> SyncConfig(Site s) => new Dictionary<string, string?>
    {
        ["Sync:HomeId"] = s.Id.ToString(),
        ["Sync:HomeToken"] = s.Token,
        ["Sync:LocalCompanyId"] = s.C.Id.ToString(),
        ["Sync:CloudCompanyId"] = _cloudCo.Id.ToString(),
        ["Sync:PairedAt"] = PairedAt.ToString("O"),
    };

    private protected async Task<decimal> MirrorQuantityAsync(Site s, Guid item)
    {
        await using var db = CloudDb();
        return await db.MirrorStockBalances.Where(b => b.HomeId == s.Id && b.WarehouseId == s.CloudWarehouse && b.ItemId == item && b.LotKey == "")
            .Select(b => b.Quantity).SingleOrDefaultAsync();
    }

    private protected async Task<List<SyncDiscrepancy>> DiscrepanciesAsync(Site s, DiscrepancyKind kind)
    {
        await using var db = CloudDb();
        return await db.SyncDiscrepancies.AsNoTracking().Where(d => d.HomeId == s.Id && d.Kind == kind).ToListAsync();
    }

    private protected async Task<SyncHomeEpoch> CloudEpochAsync(Guid epochId)
    {
        await using var db = CloudDb();
        return await db.SyncHomeEpochs.AsNoTracking().SingleAsync(e => e.EpochId == epochId);
    }

    private protected async Task<string> SnapshotAsync(Site s)
    {
        var target = await PostgresTestDatabase.CreateAsync();
        _contexts.Add(target);
        var targetCs = target.Database.GetConnectionString()!;
        var from = new NpgsqlConnectionStringBuilder(s.Cs).SearchPath!;
        var to = new NpgsqlConnectionStringBuilder(targetCs).SearchPath!;
        await using var connection = new NpgsqlConnection(s.Cs);
        await connection.OpenAsync();
        var tables = new List<(string Table, List<string> Columns)>();
        var sequences = new List<(string Table, string Column)>();
        await using (var list = new NpgsqlCommand(
            """
            SELECT c.table_name, c.column_name, c.is_identity = 'YES' OR COALESCE(c.column_default LIKE 'nextval%', false)
            FROM information_schema.columns c
            JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name
            WHERE c.table_schema = @schema AND t.table_type = 'BASE TABLE' AND c.is_generated = 'NEVER' AND c.table_name <> '__EFMigrationsHistory'
            ORDER BY c.table_name, c.ordinal_position
            """, connection))
        {
            list.Parameters.AddWithValue("schema", from);
            await using var reader = await list.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var (table, column) = (reader.GetString(0), reader.GetString(1));
                if (tables.Count == 0 || tables[^1].Table != table) tables.Add((table, new List<string>()));
                tables[^1].Columns.Add(column);
                if (reader.GetBoolean(2)) sequences.Add((table, column));
            }
        }
        var sql = new System.Text.StringBuilder("SET session_replication_role = replica;");
        sql.Append($"TRUNCATE {string.Join(", ", tables.Select(t => $"\"{to}\".\"{t.Table}\""))};");
        foreach (var (table, columns) in tables)
        {
            var names = string.Join(", ", columns.Select(c => $"\"{c}\""));
            sql.Append($"INSERT INTO \"{to}\".\"{table}\" ({names}) OVERRIDING SYSTEM VALUE SELECT {names} FROM \"{from}\".\"{table}\";");
        }
        foreach (var (table, column) in sequences)
        {
            sql.Append($"SELECT setval(pg_get_serial_sequence('\"{to}\".\"{table}\"', '{column}'), COALESCE((SELECT max(\"{column}\") FROM \"{to}\".\"{table}\"), 0) + 1, false);");
        }
        sql.Append("SET session_replication_role = origin;");
        await using (var copy = new NpgsqlCommand(sql.ToString(), connection))
        {
            await copy.ExecuteNonQueryAsync();
        }
        return targetCs;
    }

    private protected static NullStringLocalizer<ErrorMessages> L => new();

    private protected static readonly Pako.Api.Services.Fiscal.FiscalKeyProtector Keys = Pako.Api.Services.Fiscal.FiscalKeyProtector.From(
        new ConfigurationBuilder().Build(), allowDevFallback: true);

    private protected static readonly Microsoft.AspNetCore.DataProtection.IDataProtectionProvider Protection =
        new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider();

    private protected sealed class OfflineAtk : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("ATK is offline in tests");
    }

    private protected sealed class FixedClock(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }

    private protected static T As<T>(T controller, Guid userId) where T : ControllerBase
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

    internal static PosController Pos(StockCo c) =>
        As(new PosController(c.Db, new PosService(c.Db, new StockService(c.Db, L), L,
                new AtkFiscalClient(new HttpClient(new OfflineAtk()) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) }), NullLogger<PosService>.Instance,
                new Pako.Api.Services.Fiscal.AtkOptions { ApplicationId = 77 }, Keys,
                new Pako.Api.Services.Sef.InProcessSefGateway(new Sef.Fiscal.Xk.Issuing.CouponIssuer(new Pako.Api.Services.Fiscal.EfFiscalNumbering(c.Db), SignatureEncoding.Der)),
                new FixedClock(new DateTime(2026, 10, 31, 12, 0, 0, DateTimeKind.Utc))),
            new PriceListService(c.Db, new StockService(c.Db, L), new NumberSeriesService(c.Db), L),
            L, CompanyAccessContext.Unrestricted(), new PosOperatorService(c.Db, Protection, L)), c.UserId);

    private protected sealed record Till(Guid SessionId, Guid Cash);

    private protected async Task<Till> OpenTillAsync(Site s)
    {
        var c = HomeCo(s);
        var store = (StoreResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).CreateStore(c.Id,
            new SaveStoreRequest("PR1", "Prishtina 1", "Rr. Agim Ramadani", 1, "Prishtinë", s.Main))).Result).Value!;
        var register = (RegisterResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).CreateRegister(c.Id,
            new SaveRegisterRequest(store.Id, "K1", "Arka 1", RegisterProfile.Retail, FiscalMode.Training, 1, c.Account("100100")))).Result).Value!;
        var session = (SessionSummaryResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).OpenSession(c.Id, register.Id, new OpenSessionRequest(50m))).Result).Value!;
        var cash = (await c.Db.PaymentMethods.AsNoTracking().FirstAsync(m => m.CompanyId == c.Id && m.Kind == PaymentMethodKind.Cash)).Id;
        return new Till(session.Id, cash);
    }

    private protected async Task<PosOrderResponse> SaleAsync(Site s, Till till, decimal quantity = 1m)
    {
        var c = HomeCo(s);
        return (PosOrderResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).SubmitOrder(c.Id,
            new PosOrderRequest(Guid.NewGuid(), till.SessionId, PosOrderKind.Sale, new DateTime(2026, 10, 31, 10, 0, 0, DateTimeKind.Utc),
                new List<PosOrderLineRequest> { new(c.Laptop, "Laptop", quantity, 236m, null) }, new List<PosPaymentRequest> { new(till.Cash, 236m * quantity) }))).Result).Value!;
    }
}

[Collection(SyncXminCollection.Name)]
[Trait("Category", "SyncScenario")]
public sealed class SyncScenarioTests : SyncScenarioHarness
{
    [Fact]
    public async Task TwoHomes_SalesWhileCloudDown_DrainAfter_MirrorEqualsHomes()
    {
        var tillA = await OpenTillAsync(_a);
        var tillB = await OpenTillAsync(_b);
        _a.Faults.Down = true;
        _b.Faults.TimedOut = true;

        for (var i = 0; i < 3; i++)
        {
            await SaleAsync(_a, tillA);
            await SaleAsync(_b, tillB, 2m);
        }
        await ReceiveAsync(_a, 7m, _a.Mouse);
        await WriteOffAsync(_b, 4m, _b.Mouse);
        await FailingRoundAsync(_a);
        await FailingRoundAsync(_b);
        await FailingRoundAsync(_a);
        Assert.Equal(100m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
        Assert.Equal(100m, await MirrorQuantityAsync(_b, _cloudCo.Laptop));

        _a.Faults.Down = false;
        _b.Faults.TimedOut = false;
        await DrainAsync(_b);
        await DrainAsync(_a);

        await AssertMirrorEqualsHomeAsync(_a);
        await AssertMirrorEqualsHomeAsync(_b);
        Assert.Equal(97m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
        Assert.Equal(57m, await MirrorQuantityAsync(_a, _cloudMouse));
        Assert.Equal(94m, await MirrorQuantityAsync(_b, _cloudCo.Laptop));
        Assert.Equal(46m, await MirrorQuantityAsync(_b, _cloudMouse));
        await using var cloud = CloudDb();
        Assert.Equal(3, await cloud.MirrorFiscalCoupons.CountAsync(c => c.HomeId == _a.Id));
        Assert.Equal(3, await cloud.MirrorFiscalCoupons.CountAsync(c => c.HomeId == _b.Id));
    }

    [Fact]
    public async Task DuplicateDelivery_EveryBatchTwice_MirrorUnchanged()
    {
        var till = await OpenTillAsync(_a);
        _a.Faults.Duplicate = true;

        await ReceiveAsync(_a, 5m);
        await SaleAsync(_a, till);
        await DrainAsync(_a);
        await ReceiveAsync(_a, 3m, _a.Mouse);
        await WriteOffAsync(_a, 2m, _a.C.Laptop);
        await DrainAsync(_a);
        await AssertMirrorEqualsHomeAsync(_a);
        await HomeDb(_a).SyncLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.NewEpochReason, HomeEpochs.Manual));
        await DrainAsync(_a);
        await SaleAsync(_a, till);
        await DrainAsync(_a);

        Assert.True(_a.Faults.Deliveries > _a.Faults.Calls);
        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(101m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
        Assert.Equal(53m, await MirrorQuantityAsync(_a, _cloudMouse));
        var link = await LinkAsync(_a);
        var rows = (await OutboxAsync(_a)).Where(r => r.EpochId == link.CurrentEpochId).ToList();
        await using var cloud = CloudDb();
        Assert.Equal(rows.Count, await cloud.SyncReceivedEvents.CountAsync(e => e.EpochId == link.CurrentEpochId));
        Assert.Equal(2, await cloud.MirrorFiscalCoupons.CountAsync(c => c.HomeId == _a.Id));
        var moves = await cloud.MirrorStockMoves.AsNoTracking().Where(m => m.HomeId == _a.Id).ToListAsync();
        Assert.Equal(moves.Count, moves.Select(m => (m.MoveId, m.WarehouseId, m.LotKey)).Distinct().Count());
        Assert.Empty(await cloud.SyncDiscrepancies.AsNoTracking().Where(d => d.HomeId == _a.Id).Select(d => d.Detail).ToListAsync());
    }

    [Fact]
    public async Task RestoreOlderBackup_NewEpoch_MirrorRebased_DifferencesListed()
    {
        await ReceiveAsync(_a, 10m);
        await DrainAsync(_a);
        var backup = await SnapshotAsync(_a);
        var before = (await LinkAsync(_a)).CurrentEpochId!.Value;
        await ReceiveAsync(_a, 5m);
        await ReceiveAsync(_a, 4m, _a.Mouse);
        await DrainAsync(_a);
        Assert.Equal(115m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));

        _a.Cs = backup;
        File.Delete(Witness(_a).Path);
        Assert.Equal(HomeEpochs.WitnessMissing, await new HomeEpochs(HomeDb(_a, ISyncSide.Home(_a.Id)), Witness(_a)).CheckAtStartupAsync());
        await DrainAsync(_a);

        var link = await LinkAsync(_a);
        Assert.NotEqual(before, link.CurrentEpochId);
        var opened = await CloudEpochAsync(link.CurrentEpochId!.Value);
        Assert.Equal(HomeEpochs.WitnessMissing, opened.Reason);
        Assert.Equal(before, opened.PreviousEpochId);
        Assert.NotNull((await CloudEpochAsync(before)).ClosedAt);
        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(110m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
        Assert.Equal(50m, await MirrorQuantityAsync(_a, _cloudMouse));
        var differences = await DiscrepanciesAsync(_a, DiscrepancyKind.RestoreRebase);
        Assert.Equal(2, differences.Count);
        Assert.Contains(differences, d => d.ItemId == _cloudCo.Laptop && d.WarehouseId == _a.CloudWarehouse && d.HomeQuantity == 110m && d.MirrorQuantity == 115m);
        Assert.Contains(differences, d => d.ItemId == _cloudMouse && d.HomeQuantity == 50m && d.MirrorQuantity == 54m);
        await AssertMirrorEqualsHomeAsync(_b);
    }

    [Fact]
    public async Task RestoreUndetectedByWitness_CaughtBySequenceConflict()
    {
        await ReceiveAsync(_a, 10m);
        await DrainAsync(_a);
        var backup = await SnapshotAsync(_a);
        var before = (await LinkAsync(_a)).CurrentEpochId!.Value;
        await ReceiveAsync(_a, 5m);
        await ReceiveAsync(_a, 6m);
        await DrainAsync(_a);

        _a.Cs = backup;
        var restored = await LinkAsync(_a);
        Witness(_a).Write(restored.CurrentEpochId!.Value, restored.NextSeq - 1);
        Assert.Null(await new HomeEpochs(HomeDb(_a, ISyncSide.Home(_a.Id)), Witness(_a)).CheckAtStartupAsync());
        Assert.Equal(before, (await LinkAsync(_a)).CurrentEpochId);
        await ReceiveAsync(_a, 2m);
        await DrainAsync(_a);

        var conflict = Assert.Single(await DiscrepanciesAsync(_a, DiscrepancyKind.SequenceConflict));
        Assert.Equal(before, conflict.EpochId);
        Assert.Equal(restored.NextSeq, conflict.AsOfSeq);
        var link = await LinkAsync(_a);
        Assert.NotEqual(before, link.CurrentEpochId);
        Assert.Equal(SyncUploader.SequenceConflictReason, (await CloudEpochAsync(link.CurrentEpochId!.Value)).Reason);
        await AssertMirrorEqualsHomeAsync(_a);
        Assert.Equal(112m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
    }

    [Fact]
    public async Task NightlyCheck_AfterInjectedLoss_FlagsOnlyThatItem()
    {
        await ReceiveAsync(_a, 3m);
        await ReceiveAsync(_a, 2m, _a.Mouse);
        var lost = (await OutboxAsync(_a)).Single(r => r.Seq == null && r.SupersededAt == null
            && JsonSerializer.Deserialize<StockPostedPayload>(r.Payload, Web)!.Lines.Any(l => l.ItemId == _a.C.Laptop));
        await HomeDb(_a).SyncOutbox.Where(r => r.Id == lost.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.SupersededAt, DateTimeOffset.UtcNow));
        await DrainAsync(_a);

        _clock.Now = new DateTimeOffset(_clock.Now.UtcDateTime.Date.AddDays(1).AddHours(2).AddMinutes(30), TimeSpan.Zero);
        var services = new ServiceCollection().AddScoped(_ => HomeDb(_a)).BuildServiceProvider();
        var job = new CheckpointJob(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<CheckpointJob>.Instance, _clock, TimeZoneInfo.Utc);
        Assert.True(await job.RunOnceAsync(default));
        await DrainAsync(_a);

        var mismatch = Assert.Single(await DiscrepanciesAsync(_a, DiscrepancyKind.CheckpointMismatch));
        Assert.Equal(_cloudCo.Laptop, mismatch.ItemId);
        Assert.Equal(_a.CloudWarehouse, mismatch.WarehouseId);
        Assert.Equal(103m, mismatch.HomeQuantity);
        Assert.Equal(100m, mismatch.MirrorQuantity);
        Assert.Equal(52m, await MirrorQuantityAsync(_a, _cloudMouse));
        Assert.Equal(100m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
        Assert.Empty(await DiscrepanciesAsync(_b, DiscrepancyKind.CheckpointMismatch));
    }

    [Fact]
    public async Task CouponsCopied_ViaQueue_StatusFollows()
    {
        var till = await OpenTillAsync(_a);
        var sale = await SaleAsync(_a, till);
        await DrainAsync(_a);

        var local = await HomeDb(_a).FiscalDocuments.AsNoTracking().SingleAsync(d => d.OrderId == sale.Id);
        await using (var cloud = CloudDb())
        {
            var copy = await cloud.MirrorFiscalCoupons.AsNoTracking().SingleAsync(c => c.HomeId == _a.Id);
            Assert.Equal(_cloudCo.Id, copy.CompanyId);
            Assert.Equal((local.RegisterId, local.CouponId, local.VerificationNo, local.Signature, local.QrCode, local.PosCouponDetails),
                (copy.RegisterId, copy.CouponId, copy.VerificationNo, copy.Signature, copy.QrCode, copy.PosCouponDetails));
            Assert.Equal(local.AtkStatus.ToString(), copy.AtkStatus);
            Assert.Null(copy.AtkTransactionNo);
        }

        var db = HomeDb(_a, ISyncSide.Home(_a.Id));
        var document = await db.FiscalDocuments.SingleAsync(d => d.Id == local.Id);
        document.AtkStatus = AtkStatus.Accepted;
        document.AtkTransactionNo = 4242;
        document.SentAt = new DateTime(2026, 10, 31, 10, 5, 0, DateTimeKind.Utc);
        await db.SaveChangesAsync();
        Assert.Single(await OutboxAsync(_a), r => r.Kind == SyncEventKind.CouponStatus && r.AckedAt == null);
        await DrainAsync(_a);

        await using (var cloud = CloudDb())
        {
            var copy = await cloud.MirrorFiscalCoupons.AsNoTracking().SingleAsync(c => c.HomeId == _a.Id);
            Assert.Equal(nameof(AtkStatus.Accepted), copy.AtkStatus);
            Assert.Equal(4242UL, copy.AtkTransactionNo);
            Assert.Equal(new DateTimeOffset(2026, 10, 31, 10, 5, 0, TimeSpan.Zero), copy.SentAt);
            Assert.Equal(local.Signature, copy.Signature);
        }
        Assert.Empty(await DiscrepanciesAsync(_a, DiscrepancyKind.CouponMismatch));
    }

    [Fact]
    public async Task HomeMovesWarehouseAway_OldHomeRowsNotCounted()
    {
        await ReceiveAsync(_a, 5m);
        await DrainAsync(_a);
        var network = new NetworkStockService(CloudDb());
        Assert.Equal(105m, Assert.Single((await network.PageAsync(_cloudCo.Id, _a.CloudWarehouse, null, false, 1, 100, default)).Items, r => r.ItemId == _cloudCo.Laptop).Quantity);

        await using (var cloud = CloudDb())
        {
            await cloud.WarehouseHomes.Where(h => h.WarehouseId == _a.CloudWarehouse).ExecuteUpdateAsync(s => s.SetProperty(h => h.HomeId, _b.Id));
        }
        Assert.Empty((await new NetworkStockService(CloudDb()).PageAsync(_cloudCo.Id, _a.CloudWarehouse, null, false, 1, 100, default)).Items);

        var link = HomeDb(_b);
        link.WarehouseHomes.Add(new WarehouseHome { WarehouseId = _b.Shop, CompanyId = _b.C.Id, HomeId = _b.Id, AssignedAt = DateTimeOffset.UtcNow });
        link.SyncIdMaps.Add(new SyncIdMap { EntityType = IdTranslator.WarehouseEntity, LocalId = _b.Shop, CloudId = _a.CloudWarehouse, CreatedAt = DateTimeOffset.UtcNow });
        await link.SaveChangesAsync();
        await ReceiveAsync(_b, 4m, warehouseId: _b.Shop);
        await DrainAsync(_b);

        var rows = (await new NetworkStockService(CloudDb()).PageAsync(_cloudCo.Id, _a.CloudWarehouse, null, false, 1, 100, default)).Items;
        var laptop = Assert.Single(rows, r => r.ItemId == _cloudCo.Laptop);
        Assert.Equal(4m, laptop.Quantity);
        Assert.Equal(_b.Id, laptop.HomeId);
        Assert.Equal(105m, await MirrorQuantityAsync(_a, _cloudCo.Laptop));
        await AssertMirrorEqualsHomeAsync(_b);
    }

    [Fact]
    public async Task TwoHomes_DifferentCompanyIds_MapOnIngest()
    {
        Assert.NotEqual(_cloudCo.Id, _a.C.Id);
        Assert.NotEqual(_cloudCo.Id, _b.C.Id);
        Assert.NotEqual(_a.C.Id, _b.C.Id);
        await ReceiveAsync(_a, 1m);
        await ReceiveAsync(_b, 2m, _b.Mouse);
        await DrainAsync(_a);
        await DrainAsync(_b);

        await AssertMirrorEqualsHomeAsync(_a);
        await AssertMirrorEqualsHomeAsync(_b);
        await using var cloud = CloudDb();
        var cloudItems = await cloud.Items.Where(i => i.CompanyId == _cloudCo.Id).Select(i => i.Id).ToListAsync();
        var cloudWarehouses = await cloud.Warehouses.Where(w => w.CompanyId == _cloudCo.Id).Select(w => w.Id).ToListAsync();
        var moves = await cloud.MirrorStockMoves.AsNoTracking().ToListAsync();
        Assert.NotEmpty(moves);
        Assert.All(moves, m => Assert.Equal(_cloudCo.Id, m.CompanyId));
        Assert.All(moves, m => Assert.Contains(m.ItemId, cloudItems));
        Assert.All(moves, m => Assert.Contains(m.WarehouseId, cloudWarehouses));
        Assert.All(await cloud.SyncReceivedEvents.AsNoTracking().ToListAsync(), e => Assert.Equal(_cloudCo.Id, e.CompanyId));
        Assert.All(await cloud.MirrorStockBalances.AsNoTracking().ToListAsync(), b => Assert.Contains(b.ItemId, cloudItems));
        Assert.False(await cloud.Companies.AnyAsync(c => c.Id == _a.C.Id || c.Id == _b.C.Id));
    }

    [Fact]
    public async Task CloudDown_48Events_QueueKeepsOrder_DrainsInSeqOrder()
    {
        var acked = (await OutboxAsync(_a)).Count;
        _a.Faults.Down = true;
        for (var i = 1; i <= 48; i++)
        {
            if (i % 3 == 0) await WriteOffAsync(_a, 1m, _a.Mouse);
            else await ReceiveAsync(_a, i);
            if (i == 16) await FailingRoundAsync(_a);
            if (i == 32)
            {
                _a.Faults.Down = false;
                _a.Faults.TimedOut = true;
                await FailingRoundAsync(_a);
            }
        }
        await FailingRoundAsync(_a);
        var pending = (await OutboxAsync(_a)).Skip(acked).ToList();
        Assert.Equal(48, pending.Count);
        Assert.All(pending, r => Assert.Null(r.AckedAt));

        _a.Faults.TimedOut = false;
        await DrainAsync(_a);

        var link = await LinkAsync(_a);
        var rows = (await OutboxAsync(_a)).Skip(acked).ToList();
        Assert.All(rows, r => Assert.NotNull(r.AckedAt));
        Assert.All(rows, r => Assert.Equal(link.CurrentEpochId, r.EpochId));
        Assert.Equal(rows.Select(r => r.Seq!.Value), rows.Select(r => r.Seq!.Value).Order());
        Assert.Equal(Enumerable.Range(0, 48).Select(i => rows[0].Seq!.Value + i), rows.Select(r => r.Seq!.Value));
        await using var cloud = CloudDb();
        var received = await cloud.SyncReceivedEvents.AsNoTracking().Where(e => e.EpochId == link.CurrentEpochId && e.Seq >= rows[0].Seq)
            .OrderBy(e => e.Seq).ToListAsync();
        Assert.Equal(rows.Select(r => (r.Seq!.Value, r.EventId)), received.Select(e => (e.Seq, e.EventId)));
        Assert.All(received, e => Assert.NotNull(e.AppliedAt));
        Assert.Equal(received.Select(e => e.AppliedAt!.Value), received.Select(e => e.AppliedAt!.Value).Order());
        await AssertMirrorEqualsHomeAsync(_a);
    }

    [Fact]
    public async Task Pilot_EndToEnd_PlanApplySeedRebase_MirrorEqualsHome()
    {
        var cloudCo = new StockCo
        {
            Db = Context(_cloudCs), Id = _cloudCo.Id, UserId = _cloudCo.UserId, Customer = _cloudCo.Customer, Vendor = _cloudCo.Vendor, S18 = _cloudCo.S18,
            B18 = _cloudCo.B18, Laptop = _cloudCo.Laptop, MainWarehouse = _cloudCo.MainWarehouse, ShopWarehouse = _cloudCo.ShopWarehouse,
        };
        var pilotWarehouse = ((WarehouseResponse)Assert.IsAssignableFrom<ObjectResult>((await Inventory(cloudCo).CreateWarehouse(cloudCo.Id,
            new SaveWarehouseRequest("PILOT", "Pilot shop", null))).Result).Value!).Id;
        await PostDocumentAsync(cloudCo, new SaveStockDocumentRequest(StockDocumentType.Receipt, Mar5, pilotWarehouse,
            new List<StockDocumentLineRequest> { new(_cloudCo.Laptop, 6m, 100m), new(_cloudMouse, 4m, 10m) }, PartnerId: _cloudCo.Vendor));
        PilotMigration Pilot() => new(Context(_cloudCs, ISyncSide.Cloud), TimeProvider.System);
        var request = new PilotPlanRequest(_a.Id, [pilotWarehouse]);

        var dryRun = (await Pilot().PlanAsync(_cloudCo.Id, request)).Value!;
        Assert.Equal([$"{PilotMigration.HasCloudStock}:PILOT"], dryRun.Blockers);
        var opening = Assert.Single(dryRun.OpeningDocuments);
        Assert.Equal(new[] { (_cloudCo.Laptop, 6m), (_cloudMouse, 4m) }.OrderBy(l => l.Item1), opening.Lines.Select(l => (l.ItemId, l.Quantity)).OrderBy(l => l.Item1));
        Assert.Equal(PilotMigration.HasCloudStock, (await Pilot().ApplyAsync(_cloudCo.Id, request, null)).Code);

        await PostDocumentAsync(cloudCo, new SaveStockDocumentRequest(StockDocumentType.WriteOff, Mar20, pilotWarehouse,
            new List<StockDocumentLineRequest> { new(_cloudCo.Laptop, 6m), new(_cloudMouse, 4m) }, Reason: WriteOffReason.Other, AtkNoticeDate: Mar1));
        var cleared = (await Pilot().PlanAsync(_cloudCo.Id, request)).Value!;
        Assert.Empty(cleared.Blockers);
        Assert.Empty(cleared.StockLeftBehind);
        Assert.Equal([pilotWarehouse], (await Pilot().ApplyAsync(_cloudCo.Id, request, null)).Value!.Homed);

        var homeDb = HomeDb(_a);
        var pulled = await new MasterPuller(homeDb, new SyncCloudClient(_a.Http, _a.Options), new MasterApplier(homeDb, Stock(HomeCo(_a))),
            NullLogger<MasterPuller>.Instance).RunOnceAsync();
        Assert.Null(pulled.Error);
        var maps = await HomeDb(_a).SyncIdMaps.AsNoTracking().ToListAsync();
        Guid Local(string entity, Guid cloud) => maps.Single(m => m.EntityType == entity && m.CloudId == cloud).LocalId;
        var localWarehouse = Local(IdTranslator.WarehouseEntity, pilotWarehouse);
        Assert.True(await HomeDb(_a).WarehouseHomes.AnyAsync(h => h.WarehouseId == localWarehouse && h.HomeId == _a.Id));

        await PostDocumentAsync(HomeCo(_a), opening with
        {
            WarehouseId = localWarehouse,
            Lines = opening.Lines.Select(l => l with { ItemId = Local(IdTranslator.ItemEntity, l.ItemId) }).ToList(),
        });
        var services = new ServiceCollection()
            .AddScoped(_ => new HomeEpochs(HomeDb(_a, ISyncSide.Home(_a.Id)), Witness(_a)))
            .BuildServiceProvider();
        var desktop = As(new DesktopSyncController(), _a.C.UserId);
        desktop.HttpContext.RequestServices = services;
        Assert.IsType<NoContentResult>(await desktop.Rebase(HomeDb(_a), _a.Options, services.GetRequiredService<IServiceScopeFactory>(), L));
        await DrainAsync(_a);

        await AssertMirrorEqualsHomeAsync(_a);
        await using var cloud = CloudDb();
        var mirror = await cloud.MirrorStockBalances.AsNoTracking().Where(b => b.HomeId == _a.Id && b.WarehouseId == pilotWarehouse && b.Quantity != 0)
            .Select(b => new { b.ItemId, b.Quantity }).ToListAsync();
        Assert.Equal(new[] { (_cloudCo.Laptop, 6m), (_cloudMouse, 4m) }.OrderBy(l => l.Item1), mirror.Select(m => (m.ItemId, m.Quantity)).OrderBy(l => l.Item1));
        Assert.Equal(1, await cloud.AuditEntries.CountAsync(a => a.Action == PilotMigration.AppliedAction));
        Assert.False(await cloud.StockBalances.AnyAsync(b => b.CompanyId == _cloudCo.Id && b.Quantity != 0
            && cloud.StockLocations.Any(l => l.Id == b.LocationId && l.WarehouseId == pilotWarehouse)));
    }

    [Fact]
    public async Task RevokedHome_UploadRefused_401or403()
    {
        await using (var cloud = CloudDb())
        {
            await cloud.SyncHomes.Where(h => h.Id == _b.Id).ExecuteUpdateAsync(s => s.SetProperty(h => h.RevokedAt, DateTimeOffset.UtcNow));
        }
        await ReceiveAsync(_b, 3m);
        await ReceiveAsync(_a, 3m);

        var refused = await Uploader(_b).RunOnceAsync();
        using var http = _cloud.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/sync/events")
        {
            Content = JsonContent.Create(new SyncEventsRequest(_b.Id, (await LinkAsync(_b)).CurrentEpochId!.Value, [])),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _b.Token);
        var response = await http.SendAsync(request);
        await DrainAsync(_a);

        Assert.Equal(SyncUploader.Revoked, refused.Error);
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        Assert.Contains(SyncUploader.Revoked, await response.Content.ReadAsStringAsync());
        Assert.Equal(100m, await MirrorQuantityAsync(_b, _cloudCo.Laptop));
        Assert.Single(await OutboxAsync(_b), r => r.AckedAt == null);
        await AssertMirrorEqualsHomeAsync(_a);
    }
}
