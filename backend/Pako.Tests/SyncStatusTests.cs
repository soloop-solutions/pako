using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Desktop;
using Pako.Api.Services;
using Pako.Api.Services.Notifications;
using Pako.Api.Services.Sef;
using Pako.Api.Services.Sync;
using Pako.Api.Sync;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Notifications;
using Pako.Domain.Sync;
using Pako.Infrastructure;
using Pako.Infrastructure.Identity;
using Pako.Infrastructure.Sync;
using static Pako.Tests.StockReportTestSupport;

namespace Pako.Tests;

public sealed class SyncStatusTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);

    private readonly List<PakoDbContext> _contexts = new();
    private readonly Guid _home = Guid.NewGuid();
    private string _cloudCs = null!;
    private StockCo _c = null!;
    private Guid _main;
    private string _token = null!;

    public async Task InitializeAsync()
    {
        var cloud = await PostgresTestDatabase.CreateAsync();
        _contexts.Add(cloud);
        _cloudCs = cloud.Database.GetConnectionString()!;
        _c = await SeedAsync(cloud);
        _main = (await Stock(_c).DefaultWarehouseAsync(_c.Id)).Id;
        await cloud.SaveChangesAsync();

        var (token, hash) = HomeTokens.Generate();
        _token = token;
        cloud.Users.Add(new AppUser
        {
            Id = _c.UserId, Email = "owner@x.test", UserName = "owner@x.test", NormalizedEmail = "OWNER@X.TEST", NormalizedUserName = "OWNER@X.TEST",
        });
        cloud.SyncHomes.Add(new SyncHome { Id = _home, CompanyId = _c.Id, Name = "Prizren", CreatedAt = T0.AddDays(-1), PairedAt = T0.AddDays(-1) });
        cloud.SyncHomeCredentials.Add(new SyncHomeCredential
        {
            Id = HomeTokens.CredentialId(token), CompanyId = _c.Id, HomeId = _home, TokenHash = hash, CreatedAt = DateTimeOffset.UtcNow
        });
        await cloud.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var db in _contexts) await db.DisposeAsync();
    }

    private PakoDbContext CloudDb()
    {
        var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_cloudCs).Options);
        _contexts.Add(db);
        return db;
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static HeartbeatRequest Beat(
        DateTimeOffset clock, int unsent = 0, DateTimeOffset? oldest = null, SefOutboxBands? fiscal = null, int held = 0, IReadOnlyList<string>? codes = null) =>
        new(clock, unsent, oldest, fiscal, "1.4.2", held, codes);

    private Task HeartbeatAsync(HeartbeatRequest request, DateTimeOffset now, Guid? homeId = null) =>
        new HomeRegistry(CloudDb(), new ManualClock(now)).HeartbeatAsync(_c.Id, homeId ?? _home, request);

    private async Task<SyncHome> HomeAsync(Guid? id = null) => await CloudDb().SyncHomes.AsNoTracking().SingleAsync(h => h.Id == (id ?? _home));

    private async Task<List<SyncDiscrepancy>> DiscrepanciesAsync(DiscrepancyKind kind) =>
        await CloudDb().SyncDiscrepancies.AsNoTracking().Where(d => d.HomeId == _home && d.Kind == kind).OrderBy(d => d.DetectedAt).ToListAsync();

    private WebApplicationFactory<Program> CloudHost(string? connectionString = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", connectionString ?? _cloudCs);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("Platform:AllowSelfRegistration", "true");
            b.UseSetting("BackgroundJobs:Enabled", "false");
        });

    [Fact]
    public async Task Heartbeat_UpdatesLastSeenAndStatus()
    {
        using var host = CloudHost();
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var homeClock = DateTimeOffset.UtcNow.AddDays(-3);
        homeClock = homeClock.AddTicks(-(homeClock.Ticks % 10));

        var before = DateTimeOffset.UtcNow;
        var request = Beat(homeClock, 4, homeClock.AddMinutes(-30), new SefOutboxBands(2, 1, 0, 0, 0));
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/sync/heartbeat", request)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/sync/heartbeat", request)).StatusCode);
        var after = DateTimeOffset.UtcNow;

        var home = await HomeAsync();
        Assert.InRange(home.LastSeenAt!.Value, before.AddSeconds(-1), after.AddSeconds(1));
        Assert.Equal(homeClock, home.LastClockUtc);
        Assert.InRange(home.ClockSkewMs!.Value, (long)(homeClock - after).TotalMilliseconds - 1000, (long)(homeClock - before).TotalMilliseconds + 1000);
        Assert.Equal(4, home.UnsentEvents);
        Assert.Equal(homeClock.AddMinutes(-30), home.OldestUnsentAt);
        Assert.Equal((2, 1, 0, 0, 0), (home.FiscalPending, home.FiscalPast24h, home.FiscalPast36h, home.FiscalOverdue, home.FiscalRejected));
        Assert.Equal("1.4.2", home.AppVersion);

        var flags = HomeStatus.Evaluate(home, DateTimeOffset.UtcNow);
        Assert.Equal(new HomeFlags(false, true, false, true), flags);

        await HeartbeatAsync(Beat(T0), T0.AddSeconds(2));
        var plain = await HomeAsync();
        Assert.Equal(T0.AddSeconds(2), plain.LastSeenAt);
        Assert.Equal(-2000, plain.ClockSkewMs);
        Assert.Null(plain.FiscalPending);
        Assert.Null(plain.FiscalRejected);
        Assert.Equal(0, plain.UnsentEvents);
    }

    [Fact]
    public async Task Heartbeat_OversizedBody_413_NothingStored()
    {
        using var host = CloudHost();
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var codes = Enumerable.Range(0, 20_000).Select(i => "code-" + i).ToList();

        var body = new StringContent(JsonSerializer.Serialize(Beat(DateTimeOffset.UtcNow, codes: codes), Web), Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/sync/heartbeat", body);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Null((await HomeAsync()).LastSeenAt);
    }

    [Fact]
    public async Task Heartbeat_StoresHeldMasterRows()
    {
        await HeartbeatAsync(Beat(T0, held: 3), T0);
        Assert.Equal(3, (await HomeAsync()).HeldMasterRows);

        await HeartbeatAsync(Beat(T0, held: 0), T0.AddMinutes(1));
        Assert.Equal(0, (await HomeAsync()).HeldMasterRows);
    }

    [Fact]
    public async Task Heartbeat_UnmappedItemCodes_OneOpenDiscrepancyPerItem()
    {
        var coffee = await AddItemAsync(_c, 1001, "Kafe");
        var tea = await AddItemAsync(_c, 1002, "Caj");
        var strangerDb = await PostgresTestDatabase.CreateAsync();
        _contexts.Add(strangerDb);

        await HeartbeatAsync(Beat(T0, codes: ["1001", "1002", "1002"]), T0);
        await HeartbeatAsync(Beat(T0, codes: ["1002", "1001"]), T0.AddMinutes(1));

        var open = (await DiscrepanciesAsync(DiscrepancyKind.UnmappedItem)).Where(d => d.AcknowledgedAt == null).ToList();
        Assert.Equal(2, open.Count);
        Assert.Equal(new HashSet<Guid?> { coffee.Id, tea.Id }, open.Select(d => d.ItemId).ToHashSet());
        Assert.All(open, d => Assert.Equal(_c.Id, d.CompanyId));

        await HeartbeatAsync(Beat(T0, codes: ["1002"]), T0.AddMinutes(2));
        var rows = await DiscrepanciesAsync(DiscrepancyKind.UnmappedItem);
        Assert.Equal(2, rows.Count);
        var closed = rows.Single(d => d.ItemId == coffee.Id);
        Assert.Equal(T0.AddMinutes(2), closed.AcknowledgedAt);
        Assert.Null(closed.AcknowledgedByUserId);
        Assert.NotNull(closed.Note);
        Assert.Null(rows.Single(d => d.ItemId == tea.Id).AcknowledgedAt);

        await HeartbeatAsync(Beat(T0, codes: ["1002", "1001", "77777"]), T0.AddMinutes(3));
        rows = await DiscrepanciesAsync(DiscrepancyKind.UnmappedItem);
        Assert.Equal(4, rows.Count);
        Assert.Equal(3, rows.Count(d => d.AcknowledgedAt == null));
        var unknown = rows.Single(d => d.AcknowledgedAt == null && d.ItemId == null);
        Assert.Contains("77777", unknown.Detail);

        await HeartbeatAsync(Beat(T0, codes: null), T0.AddMinutes(4));
        Assert.All(await DiscrepanciesAsync(DiscrepancyKind.UnmappedItem), d => Assert.NotNull(d.AcknowledgedAt));
    }

    [Fact]
    public async Task Heartbeat_UnmappedItem_AcknowledgedByUser_NotReopenedWhileStillReported()
    {
        await AddItemAsync(_c, 3001, "Kafe");
        await HeartbeatAsync(Beat(T0, codes: ["3001"]), T0);
        await CloudDb().SyncDiscrepancies.Where(d => d.HomeId == _home)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.AcknowledgedAt, T0.AddMinutes(1)).SetProperty(d => d.AcknowledgedByUserId, _c.UserId));

        await HeartbeatAsync(Beat(T0, codes: ["3001"]), T0.AddMinutes(2));

        var row = Assert.Single(await DiscrepanciesAsync(DiscrepancyKind.UnmappedItem));
        Assert.Equal(_c.UserId, row.AcknowledgedByUserId);
    }

    [Fact]
    public async Task Heartbeat_UnmappedItemCode_ResolvedInOwnCompanyOnly()
    {
        var mine = await AddItemAsync(_c, 2001, "Mine");
        var otherDb = CloudDb();
        var otherCompany = new Company { Id = Guid.NewGuid(), Name = "Other Co" };
        otherDb.Companies.Add(otherCompany);
        await otherDb.SaveChangesAsync();
        otherDb.Items.Add(new Item { Id = Guid.NewGuid(), CompanyId = otherCompany.Id, Code = 2002, Name = "Theirs", Unit = "pc", Type = ItemType.Goods });
        await otherDb.SaveChangesAsync();

        await HeartbeatAsync(Beat(T0, codes: ["2001", "2002"]), T0);

        var rows = await DiscrepanciesAsync(DiscrepancyKind.UnmappedItem);
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, d => d.ItemId == mine.Id);
        Assert.Contains(rows, d => d.ItemId == null && d.Detail!.Contains("2002"));
    }

    [Fact]
    public async Task Heartbeat_CloudMovesInHomedWarehouse_FlaggedOnce()
    {
        await HeartbeatAsync(Beat(T0), T0);
        Assert.Empty(await DiscrepanciesAsync(DiscrepancyKind.WarehouseNotHomedHere));

        await BillAsync(_c, _c.Laptop, Mar1, 5, 118m);
        var db = CloudDb();
        db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = _main, CompanyId = _c.Id, HomeId = _home, AssignedAt = T0 });
        db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = _c.ShopWarehouse == _main ? _c.MainWarehouse : _c.ShopWarehouse, CompanyId = _c.Id, HomeId = _home, AssignedAt = T0 });
        await db.SaveChangesAsync();

        await HeartbeatAsync(Beat(T0), T0.AddMinutes(1));
        await HeartbeatAsync(Beat(T0), T0.AddMinutes(2));

        var flag = Assert.Single(await DiscrepanciesAsync(DiscrepancyKind.WarehouseNotHomedHere));
        Assert.Equal(_main, flag.WarehouseId);
        Assert.Null(flag.AcknowledgedAt);
        Assert.StartsWith(HomeRegistry.CloudMovesInHomedWarehouse, flag.Detail);

        await CloudDb().SyncDiscrepancies.Where(d => d.Id == flag.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.AcknowledgedAt, T0.AddMinutes(3)));
        await HeartbeatAsync(Beat(T0), T0.AddMinutes(4));
        Assert.Single(await DiscrepanciesAsync(DiscrepancyKind.WarehouseNotHomedHere));
    }

    [Fact]
    public async Task Heartbeat_RaceCheck_ThrottledUntilIntervalOrHomedSetChanges()
    {
        var db = CloudDb();
        db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = _main, CompanyId = _c.Id, HomeId = _home, AssignedAt = T0 });
        await db.SaveChangesAsync();
        await HeartbeatAsync(Beat(T0), T0);

        await BillAsync(_c, _c.Laptop, Mar1, 5, 118m);
        await HeartbeatAsync(Beat(T0), T0.AddMinutes(1));
        Assert.Empty(await DiscrepanciesAsync(DiscrepancyKind.WarehouseNotHomedHere));

        await HeartbeatAsync(Beat(T0), T0 + HomeRegistry.RaceCheckInterval);
        Assert.Equal(_main, Assert.Single(await DiscrepanciesAsync(DiscrepancyKind.WarehouseNotHomedHere)).WarehouseId);
    }

    private sealed class FailStockMovesOnce : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Failures;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("stock_moves") && Interlocked.Increment(ref Failures) == 1) throw new TimeoutException("race check timed out");
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task Heartbeat_RaceCheckQueryFails_NotThrottled_NextBeatChecks()
    {
        var db = CloudDb();
        db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = _main, CompanyId = _c.Id, HomeId = _home, AssignedAt = T0 });
        await db.SaveChangesAsync();
        await BillAsync(_c, _c.Laptop, Mar1, 5, 118m);
        var failing = new FailStockMovesOnce();
        var flaky = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_cloudCs).AddInterceptors(failing).Options);
        _contexts.Add(flaky);

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => new HomeRegistry(flaky, new ManualClock(T0)).HeartbeatAsync(_c.Id, _home, Beat(T0)));
        await HeartbeatAsync(Beat(T0), T0.AddMinutes(1));

        Assert.Contains("race check timed out", thrown.ToString());
        Assert.Equal(1, failing.Failures);
        Assert.Equal(_main, Assert.Single(await DiscrepanciesAsync(DiscrepancyKind.WarehouseNotHomedHere)).WarehouseId);
    }

    [Fact]
    public void Flags_OfflineAfterConfiguredHours()
    {
        var home = new SyncHome { PairedAt = T0.AddDays(-2), LastSeenAt = T0.AddHours(-5), OfflineAfterHours = 6 };
        Assert.False(HomeStatus.Evaluate(home, T0).Offline);
        Assert.True(HomeStatus.Evaluate(home, T0.AddHours(1).AddMinutes(1)).Offline);
        home.OfflineAfterHours = 24;
        Assert.False(HomeStatus.Evaluate(home, T0.AddHours(2)).Offline);
        Assert.True(HomeStatus.Evaluate(home, T0.AddHours(20)).Offline);

        Assert.False(HomeStatus.Evaluate(new SyncHome { OfflineAfterHours = 6 }, T0).Offline);
        Assert.True(HomeStatus.Evaluate(new SyncHome { PairedAt = T0.AddHours(-7), OfflineAfterHours = 6 }, T0).Offline);
        Assert.Equal(new HomeFlags(false, false, false, false),
            HomeStatus.Evaluate(new SyncHome { PairedAt = T0.AddDays(-9), LastSeenAt = T0.AddDays(-8), ClockSkewMs = 3_600_000, RevokedAt = T0 }, T0));
    }

    [Fact]
    public void Flags_SkewOverFiveMinutes()
    {
        SyncHome Seen(long? skew) => new() { PairedAt = T0, LastSeenAt = T0, ClockSkewMs = skew };
        Assert.False(HomeStatus.Evaluate(Seen(null), T0).ClockSkew);
        Assert.False(HomeStatus.Evaluate(Seen(300_000), T0).ClockSkew);
        Assert.True(HomeStatus.Evaluate(Seen(300_001), T0).ClockSkew);
        Assert.True(HomeStatus.Evaluate(Seen(-300_001), T0).ClockSkew);
    }

    [Fact]
    public void Flags_UnsentOlderThanOneHour_OnServerTime()
    {
        SyncHome Unsent(DateTimeOffset? oldest, long skew = 0) => new() { PairedAt = T0, LastSeenAt = T0, UnsentEvents = 1, OldestUnsentAt = oldest, ClockSkewMs = skew };
        Assert.False(HomeStatus.Evaluate(Unsent(null), T0).UnsentOld);
        Assert.False(HomeStatus.Evaluate(Unsent(T0.AddMinutes(-59)), T0).UnsentOld);
        Assert.True(HomeStatus.Evaluate(Unsent(T0.AddMinutes(-61)), T0).UnsentOld);
        Assert.True(HomeStatus.Evaluate(Unsent(T0.AddMinutes(15 - 61), 15 * 60_000), T0).UnsentOld);
        Assert.False(HomeStatus.Evaluate(Unsent(T0.AddMinutes(15 - 59), 15 * 60_000), T0).UnsentOld);
    }

    [Fact]
    public void Flags_FiscalBandsNonZero()
    {
        SyncHome Bands(int? pending, int? past24, int? past36, int? overdue, int? rejected) => new()
        {
            PairedAt = T0, LastSeenAt = T0, FiscalPending = pending, FiscalPast24h = past24, FiscalPast36h = past36, FiscalOverdue = overdue, FiscalRejected = rejected,
        };
        Assert.False(HomeStatus.Evaluate(Bands(null, null, null, null, null), T0).FiscalAttention);
        Assert.False(HomeStatus.Evaluate(Bands(9, 0, 0, 0, 0), T0).FiscalAttention);
        Assert.True(HomeStatus.Evaluate(Bands(0, 1, 0, 0, 0), T0).FiscalAttention);
        Assert.True(HomeStatus.Evaluate(Bands(0, 0, 1, 0, 0), T0).FiscalAttention);
        Assert.True(HomeStatus.Evaluate(Bands(0, 0, 0, 1, 0), T0).FiscalAttention);
        Assert.True(HomeStatus.Evaluate(Bands(0, 0, 0, 0, 1), T0).FiscalAttention);
    }

    private async Task<int> RunStatusJobAsync(DateTimeOffset now)
    {
        var db = CloudDb();
        return await SyncHomeStatusJob.RunOnceAsync(db, new NotificationOutbox(db), now);
    }

    private async Task<List<Pako.Domain.Notifications.Notification>> NotificationsAsync() =>
        await CloudDb().Notifications.AsNoTracking().Where(n => n.CompanyId == _c.Id).OrderBy(n => n.CreatedAt).ToListAsync();

    [Fact]
    public async Task Notification_OncePerTransition()
    {
        var revoked = Guid.NewGuid();
        var db = CloudDb();
        db.SyncHomes.Add(new SyncHome { Id = revoked, CompanyId = _c.Id, Name = "Peja", CreatedAt = T0, PairedAt = T0, LastSeenAt = T0, RevokedAt = T0 });
        await db.SaveChangesAsync();
        await HeartbeatAsync(Beat(T0), T0);

        await RunStatusJobAsync(T0.AddHours(1));
        Assert.Empty(await NotificationsAsync());

        await RunStatusJobAsync(T0.AddHours(7));
        await RunStatusJobAsync(T0.AddHours(7).AddMinutes(10));
        var offline = Assert.Single(await NotificationsAsync());
        Assert.Equal(NotificationTemplates.SyncHomeOffline, offline.Template);
        Assert.Equal("owner@x.test", offline.RecipientEmail);
        Assert.Contains("Prizren", offline.PayloadJson);
        Assert.True((await HomeAsync()).NotifiedOffline);
        Assert.False((await HomeAsync(revoked)).NotifiedOffline);

        await HeartbeatAsync(Beat(T0.AddHours(8)), T0.AddHours(8));
        await RunStatusJobAsync(T0.AddHours(8).AddMinutes(1));
        Assert.False((await HomeAsync()).NotifiedOffline);
        Assert.Single(await NotificationsAsync());

        await HeartbeatAsync(Beat(T0.AddHours(9), 2, T0.AddHours(7), new SefOutboxBands(1, 0, 0, 1, 0)), T0.AddHours(9).AddMinutes(10));
        await RunStatusJobAsync(T0.AddHours(9).AddMinutes(11));
        await RunStatusJobAsync(T0.AddHours(9).AddMinutes(21));
        await RunStatusJobAsync(T0.AddHours(16));
        var templates = (await NotificationsAsync()).Select(n => n.Template).ToList();
        Assert.Equal(1, templates.Count(t => t == NotificationTemplates.SyncHomeClockSkew));
        Assert.Equal(1, templates.Count(t => t == NotificationTemplates.SyncHomeUnsentEvents));
        Assert.Equal(1, templates.Count(t => t == NotificationTemplates.SyncHomeFiscalPending));
        Assert.Equal(2, templates.Count(t => t == NotificationTemplates.SyncHomeOffline));
        Assert.Equal(5, templates.Count);
        Assert.DoesNotContain(await NotificationsAsync(), n => n.PayloadJson.Contains("Peja"));
    }

    [Theory]
    [InlineData("SyncHomeOffline")]
    [InlineData("SyncHomeClockSkew")]
    [InlineData("SyncHomeUnsentEvents")]
    [InlineData("SyncHomeFiscalPending")]
    public void Notification_TextsInEnglishAndAlbanian(string template)
    {
        foreach (var part in new[] { "Subject", "Body" })
        {
            var key = $"Email_{template}_{part}";
            var en = NotificationRenderer.Text(key, "en");
            var sq = NotificationRenderer.Text(key, "sq");
            Assert.NotEqual(key, en);
            Assert.NotEqual(key, sq);
            Assert.NotEqual(en, sq);
            Assert.Contains("{home}", en);
            Assert.Contains("{home}", sq);
        }
    }

    private static WebApplicationFactory<Program> JobHost(string connectionString, bool desktop, bool jobs, bool cloud) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", connectionString);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("BackgroundJobs:Enabled", jobs ? "true" : "false");
            b.UseSetting("Sync:CloudEnabled", cloud ? "true" : "false");
            if (desktop)
            {
                b.UseSetting("Desktop:Enabled", "true");
                b.UseSetting("Desktop:LaunchSecret", "s3cret");
                b.UseSetting("Desktop:DataDirectory", Path.Combine(Path.GetTempPath(), "pako-status-" + Guid.NewGuid().ToString("N")));
            }
        });

    [Fact]
    public async Task StatusJob_RegisteredOnlyOnCloud()
    {
        await using var scratch = await PostgresTestDatabase.CreateAsync();
        var cs = scratch.Database.GetConnectionString()!;

        bool Registered(bool desktop, bool jobs, bool cloud)
        {
            using var host = JobHost(cs, desktop, jobs, cloud);
            return host.Services.GetServices<IHostedService>().Any(s => s is SyncHomeStatusJob);
        }

        Assert.True(Registered(desktop: false, jobs: true, cloud: true));
        Assert.False(Registered(desktop: false, jobs: false, cloud: true));
        Assert.False(Registered(desktop: false, jobs: true, cloud: false));
        Assert.False(Registered(desktop: true, jobs: true, cloud: true));
        Assert.Equal(TimeSpan.FromMinutes(10), SyncHomeStatusJob.Interval);
    }

    private static async Task<HttpClient> OwnerAsync(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        var registered = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest($"owner-{Guid.NewGuid():N}@example.com", "Passw0rd!x"));
        registered.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await registered.Content.ReadFromJsonAsync<AuthResponse>())!.Token);
        return client;
    }

    [Fact]
    public async Task Homes_ListsRealStatus_SettingsStored_InventoryApprove()
    {
        await using var scratch = await PostgresTestDatabase.CreateAsync();
        var cs = scratch.Database.GetConnectionString()!;
        using var host = CloudHost(cs);
        var owner = await OwnerAsync(host);
        var companyId = (await (await owner.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Sync Co"))).Content.ReadFromJsonAsync<CompanyResponse>())!.Id;
        var home = (await (await owner.PostAsJsonAsync($"/api/companies/{companyId}/sync/homes", new CreateHomeRequest("Prizren"))).Content.ReadFromJsonAsync<HomeResponse>())!;
        var epoch = Guid.NewGuid();
        await using (var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(cs).Options))
        {
            db.SyncHomeEpochs.Add(new SyncHomeEpoch { EpochId = epoch, CompanyId = companyId, HomeId = home.Id, Reason = "install", OpenedAt = T0, AppliedThroughSeq = 42 });
            await db.SaveChangesAsync();
            await db.SyncHomes.Where(h => h.Id == home.Id).ExecuteUpdateAsync(s => s
                .SetProperty(h => h.CurrentEpochId, epoch)
                .SetProperty(h => h.PairedAt, T0)
                .SetProperty(h => h.LastSeenAt, DateTimeOffset.UtcNow.AddHours(-7))
                .SetProperty(h => h.FiscalPending, 1).SetProperty(h => h.FiscalPast24h, 0).SetProperty(h => h.FiscalPast36h, 0)
                .SetProperty(h => h.FiscalOverdue, 0).SetProperty(h => h.FiscalRejected, 2)
                .SetProperty(h => h.HeldMasterRows, 5));
        }

        var list = (await owner.GetFromJsonAsync<PaginatedResponse<HomeResponse>>($"/api/companies/{companyId}/sync/homes?page=1&pageSize=10", Web))!;
        var row = Assert.Single(list.Items);
        Assert.Equal((1, 1, 10), (list.Total, list.Page, list.PageSize));
        Assert.Equal(home.Id, row.Id);
        Assert.True(row.Offline);
        Assert.Equal(new SefOutboxBands(1, 0, 0, 0, 2), row.Fiscal);
        Assert.Equal(epoch, row.CurrentEpochId);
        Assert.Equal(42, row.AppliedThrough);
        Assert.Equal(5, row.HeldMasterRows);
        Assert.False(row.ClockSkew);
        Assert.False(row.UnsentOld);
        Assert.True(row.FiscalAttention);
        Assert.Null(row.AppVersion);

        var put = await owner.PutAsJsonAsync($"/api/companies/{companyId}/sync/homes/{home.Id}/settings", new HomeSettingsRequest(48));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var updated = (await put.Content.ReadFromJsonAsync<HomeResponse>(Web))!;
        Assert.Equal(48, updated.OfflineAfterHours);
        Assert.False(updated.Offline);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await owner.PutAsJsonAsync($"/api/companies/{companyId}/sync/homes/{home.Id}/settings", new HomeSettingsRequest(0))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await owner.PutAsJsonAsync($"/api/companies/{companyId}/sync/homes/{Guid.NewGuid()}/settings", new HomeSettingsRequest(12))).StatusCode);

        var stranger = await OwnerAsync(host);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync($"/api/companies/{companyId}/sync/homes")).StatusCode);

        foreach (var name in new[] { nameof(SyncAdminController.Homes), nameof(SyncAdminController.HomeSettings) })
        {
            var attribute = typeof(SyncAdminController).GetMethod(name)!
                .GetCustomAttributes(typeof(RequireCompanyAccessAttribute), false).Cast<RequireCompanyAccessAttribute>().Single();
            Assert.Equal(new object[] { false, false, Pako.Domain.Hr.AccessModule.Inventory, true }, attribute.Arguments);
        }
    }

    [Fact]
    public void Fixtures_HomeStatus_MatchRecord()
    {
        foreach (var (name, single) in new[] { ("sync-home-status.json", true), ("sync-homes.json", false) })
        {
            var json = File.ReadAllText(Path.Combine(MocksDirectory(), name));
            using var raw = JsonDocument.Parse(json);
            var element = single ? raw.RootElement : raw.RootElement.GetProperty("items")[0];
            var parsed = element.Deserialize<HomeResponse>(Web)!;
            using var shaped = JsonDocument.Parse(JsonSerializer.Serialize(parsed, Web));
            Assert.Equal(element.EnumerateObject().Select(p => p.Name), shaped.RootElement.EnumerateObject().Select(p => p.Name));
            Assert.NotNull(parsed.Fiscal);
        }
    }

    [Fact]
    public async Task Homes_ServerFlagsAndVersion_FromHomeStatus()
    {
        await using var scratch = await PostgresTestDatabase.CreateAsync();
        var cs = scratch.Database.GetConnectionString()!;
        using var host = CloudHost(cs);
        var owner = await OwnerAsync(host);
        var companyId = (await (await owner.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Sync Co"))).Content.ReadFromJsonAsync<CompanyResponse>())!.Id;
        var home = (await (await owner.PostAsJsonAsync($"/api/companies/{companyId}/sync/homes", new CreateHomeRequest("Prizren"))).Content.ReadFromJsonAsync<HomeResponse>())!;
        await using (var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(cs).Options))
        {
            await db.SyncHomes.Where(h => h.Id == home.Id).ExecuteUpdateAsync(s => s
                .SetProperty(h => h.PairedAt, T0)
                .SetProperty(h => h.LastSeenAt, DateTimeOffset.UtcNow)
                .SetProperty(h => h.ClockSkewMs, 10L * 60_000)
                .SetProperty(h => h.OldestUnsentAt, DateTimeOffset.UtcNow.AddHours(-3))
                .SetProperty(h => h.AppVersion, "1.4.2"));
        }

        var row = Assert.Single((await owner.GetFromJsonAsync<PaginatedResponse<HomeResponse>>($"/api/companies/{companyId}/sync/homes", Web))!.Items);

        Assert.True(row.ClockSkew);
        Assert.True(row.UnsentOld);
        Assert.False(row.FiscalAttention);
        Assert.False(row.Offline);
        Assert.Equal("1.4.2", row.AppVersion);
    }

    [Fact]
    public void Fixtures_WarehouseHomes_MatchRecord()
    {
        var json = File.ReadAllText(Path.Combine(MocksDirectory(), "sync-warehouse-homes.json"));
        var parsed = JsonSerializer.Deserialize<List<WarehouseHomeResponse>>(json, Web)!;
        Assert.NotEmpty(parsed);
        Assert.All(parsed, p => Assert.NotEqual(Guid.Empty, p.HomeId));
        using var raw = JsonDocument.Parse(json);
        using var shaped = JsonDocument.Parse(JsonSerializer.Serialize(parsed, Web));
        Assert.Equal(raw.RootElement[0].EnumerateObject().Select(p => p.Name), shaped.RootElement[0].EnumerateObject().Select(p => p.Name));
    }

    private static string MocksDirectory([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
        Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "apps", "web", "src", "mocks");

    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(string Path, string? Body, string? Authorization)> Calls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Calls) Calls.Add((request.Method + " " + request.RequestUri!.AbsolutePath, body, request.Headers.Authorization?.ToString()));
            return answer(request);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false) { BaseAddress = new Uri("http://127.0.0.1:5399/") };
    }

    private static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body, Web), Encoding.UTF8, "application/json") };

    private sealed record Desk(PakoDbContext Db, StockCo C, Guid Main, Guid Other, SyncOptions Options);

    private async Task<Desk> DesktopAsync()
    {
        var db = await PostgresTestDatabase.CreateAsync();
        _contexts.Add(db);
        var c = await SeedAsync(db);
        var main = (await Stock(c).DefaultWarehouseAsync(c.Id)).Id;
        await db.SaveChangesAsync();
        var other = main == c.MainWarehouse ? c.ShopWarehouse : c.MainWarehouse;
        db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = main, CompanyId = c.Id, HomeId = _home, AssignedAt = T0 });
        db.SyncLinks.Add(new SyncLink { HomeId = _home, LocalCompanyId = c.Id, CloudCompanyId = _c.Id, CloudUrl = "http://localhost/", PairedAt = T0.AddDays(-30) });
        await db.SaveChangesAsync();
        var options = SyncOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sync:CloudUrl"] = "http://localhost/",
            ["Sync:HomeId"] = _home.ToString(),
            ["Sync:HomeToken"] = _token,
            ["Sync:LocalCompanyId"] = c.Id.ToString(),
            ["Sync:CloudCompanyId"] = _c.Id.ToString(),
            ["Sync:PairedAt"] = T0.AddDays(-30).ToString("O"),
        }).Build(), new DesktopOptions { Enabled = true });
        return new Desk(db, c, main, other, options);
    }

    private static SyncOutboxRow Row(Guid companyId, DateTimeOffset created, Guid? epoch = null, long? seq = null, DateTimeOffset? acked = null, DateTimeOffset? superseded = null) => new()
    {
        EventId = Guid.NewGuid(), CompanyId = companyId, Kind = SyncEventKind.StockPosted, Payload = "{}", CreatedAt = created,
        EpochId = epoch, Seq = seq, AckedAt = acked, SupersededAt = superseded,
    };

    private static SyncHeartbeat Sender(Desk d, Fake cloud, SefModeOptions? mode = null, Fake? sef = null, TimeProvider? clock = null)
    {
        var http = new HttpClient(cloud) { BaseAddress = new Uri("http://localhost/") };
        var factory = sef is null ? null : new SefClientFactory(new Factory(sef), null!, mode);
        return new SyncHeartbeat(d.Db, new SyncCloudClient(http, d.Options), mode ?? new SefModeOptions { Mode = SefMode.InProcess },
            NullLogger<SyncHeartbeat>.Instance, factory, clock);
    }

    private static SefModeOptions LocalMode => new() { Mode = SefMode.Local, BaseUrl = new Uri("http://127.0.0.1:5399/"), LocalToken = "sef-local-token" };

    [Fact]
    public async Task DesktopHeartbeat_SendsQueueFiscalHeldAndUnmappedCodes()
    {
        var d = await DesktopAsync();
        var epoch = Guid.NewGuid();
        d.Db.SyncOutbox.AddRange(
            Row(d.C.Id, T0.AddHours(-3), epoch, 1, T0.AddHours(-2)),
            Row(d.C.Id, T0.AddHours(-2), superseded: T0),
            Row(d.C.Id, T0.AddMinutes(-90), epoch, 2),
            Row(d.C.Id, T0.AddMinutes(-10)));
        await d.Db.SaveChangesAsync();
        var held = JsonSerializer.Serialize(new[]
        {
            new HeldMasterRow(MasterChangeCapture.Item, Guid.NewGuid(), 3, "MissingAccount",
                Item: new MasterItemDto(Guid.NewGuid(), 1007, "Held", "pc", "Goods", true, false, null, null, null, null, null, true, 3)),
        }, Web);
        await d.Db.SyncLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.HeldMasterItems, held).SetProperty(l => l.LastError, IdTranslator.UnmappedItem + "1005"));
        var cloud = new Fake(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var sef = new Fake(_ => Json(new Sef.Contracts.OutboxStatusResponse(3, T0.AddHours(-30), 1, 0, 2, 1)));

        var error = await Sender(d, cloud, LocalMode, sef, new ManualClock(T0)).SendAsync();

        Assert.Null(error);
        var call = Assert.Single(cloud.Calls);
        Assert.Equal("POST /api/sync/heartbeat", call.Path);
        Assert.Equal("Bearer " + _token, call.Authorization);
        var sent = JsonSerializer.Deserialize<HeartbeatRequest>(call.Body!, Web)!;
        Assert.Equal(T0, sent.ClockUtc);
        Assert.Equal(2, sent.UnsentEvents);
        Assert.Equal(T0.AddMinutes(-90), sent.OldestUnsentAt);
        Assert.Equal(new SefOutboxBands(3, 1, 0, 2, 1), sent.Fiscal);
        Assert.Equal(1, sent.HeldMasterRows);
        Assert.Equal(new[] { "1005", "1007" }, sent.UnmappedItemCodes!.Order().ToArray());
        Assert.False(string.IsNullOrWhiteSpace(sent.AppVersion));
        Assert.Equal("GET /v1/outbox/status", Assert.Single(sef.Calls).Path);
        Assert.Equal("Bearer sef-local-token", sef.Calls[0].Authorization);
        Assert.Equal(T0, (await d.Db.SyncLinks.AsNoTracking().SingleAsync()).LastHeartbeatAt);
        Assert.DoesNotContain(_token, call.Body!);
    }

    [Fact]
    public async Task DesktopHeartbeat_FiscalUnknown_InProcessOrSefDown_StillSends()
    {
        var d = await DesktopAsync();
        var cloud = new Fake(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        Assert.Null(await Sender(d, cloud).SendAsync());
        var down = new Fake(_ => throw new HttpRequestException("refused"));
        Assert.Null(await Sender(d, cloud, LocalMode, down).SendAsync());
        var broken = new Fake(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        Assert.Null(await Sender(d, cloud, LocalMode, broken).SendAsync());

        Assert.Equal(3, cloud.Calls.Count);
        Assert.All(cloud.Calls, c => Assert.Null(JsonSerializer.Deserialize<HeartbeatRequest>(c.Body!, Web)!.Fiscal));
        Assert.All(cloud.Calls, c => Assert.Empty(JsonSerializer.Deserialize<HeartbeatRequest>(c.Body!, Web)!.UnmappedItemCodes ?? []));
    }

    [Fact]
    public async Task DesktopHeartbeat_Revoked401_StopsHeartbeats()
    {
        var d = await DesktopAsync();
        var cloud = new Fake(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        Assert.Equal(SyncUploader.Revoked, await Sender(d, cloud).SendAsync());
        Assert.Equal(SyncUploader.Revoked, (await d.Db.SyncLinks.AsNoTracking().SingleAsync()).LastError);
        Assert.Equal(SyncUploader.Revoked, await Sender(d, cloud).SendAsync());
        Assert.Single(cloud.Calls);
    }

    [Fact]
    public async Task DesktopHeartbeat_CloudDown_ReportsUnreachable_LinkUntouched()
    {
        var d = await DesktopAsync();
        var cloud = new Fake(_ => throw new HttpRequestException("down"));

        Assert.Equal(SyncUploader.Unreachable, await Sender(d, cloud).SendAsync());
        var link = await d.Db.SyncLinks.AsNoTracking().SingleAsync();
        Assert.Null(link.LastError);
        Assert.Null(link.LastHeartbeatAt);
        Assert.Equal(0, link.FailureCount);
    }

    [Fact]
    public async Task UploadJob_HeartbeatEachTick_FailureDoesNotStopUploads()
    {
        var calls = new List<string>();
        var services = new ServiceCollection();
        services.AddScoped<IHeartbeatSender>(_ => new ThrowingSender(calls));
        services.AddScoped<IUploadRound>(_ => new CountingRound(calls));
        await using var provider = services.BuildServiceProvider();
        var clock = new ManualClock(T0);
        var job = new SyncUploadJob(provider.GetRequiredService<IServiceScopeFactory>(), new SyncCaptureSignal(), new MasterPullSignal(new SyncCaptureSignal()),
            NullLogger<SyncUploadJob>.Instance, clock);

        await job.TickAsync(CancellationToken.None);
        clock.Now = T0.AddSeconds(10);
        await job.TickAsync(CancellationToken.None);
        clock.Now = T0.AddSeconds(61);
        await job.TickAsync(CancellationToken.None);

        Assert.Equal(new[] { "upload", "heartbeat", "upload", "upload", "heartbeat" }, calls);
    }

    private sealed class ThrowingSender(List<string> calls) : IHeartbeatSender
    {
        public Task<string?> SendAsync(CancellationToken ct = default)
        {
            calls.Add("heartbeat");
            throw new InvalidOperationException("boom");
        }
    }

    private sealed class CountingRound(List<string> calls) : IUploadRound
    {
        public Task<UploadResult> RunOnceAsync(CancellationToken ct = default)
        {
            calls.Add("upload");
            return Task.FromResult(new UploadResult(0, 0, null));
        }
    }

    private async Task<DesktopSyncStatusResponse> DesktopStatusAsync(Desk d)
    {
        var result = await new DesktopSyncController().Status(d.Db, d.Options);
        return (DesktopSyncStatusResponse)Assert.IsType<OkObjectResult>(result.Result).Value!;
    }

    [Fact]
    public async Task DesktopStatus_ShowsUnsentAndLastAck()
    {
        var d = await DesktopAsync();
        var epoch = Guid.NewGuid();
        d.Db.SyncOutbox.AddRange(
            Row(d.C.Id, T0.AddHours(-3), epoch, 1, T0.AddHours(-2)),
            Row(d.C.Id, T0.AddHours(-3), epoch, 2, T0.AddHours(-2)),
            Row(d.C.Id, T0.AddHours(-4), superseded: T0),
            Row(d.C.Id, T0.AddMinutes(-45), epoch, 3),
            Row(d.C.Id, T0.AddMinutes(-5)));
        await d.Db.SaveChangesAsync();
        await d.Db.SyncLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.CurrentEpochId, epoch).SetProperty(l => l.LastAckAt, T0.AddHours(-2)));

        var status = await DesktopStatusAsync(d);

        Assert.True(status.Paired);
        Assert.Equal(2, status.Unsent);
        Assert.Equal(T0.AddMinutes(-45), status.OldestUnsentAt);
        Assert.Equal(2, status.LastAckedSeq);
        Assert.Equal(T0.AddHours(-2), status.LastAckAt);
    }

    [Fact]
    public async Task DesktopStatus_CountsMovesInWarehousesNotHomedHere()
    {
        var d = await DesktopAsync();
        await PostDocumentAsync(d.C, new SaveStockDocumentRequest(StockDocumentType.Receipt, Mar5, d.Other,
            new List<StockDocumentLineRequest> { new(d.C.Laptop, 1m, 100m) }, PartnerId: d.C.Vendor));
        await d.Db.SyncLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.PairedAt, DateTimeOffset.UtcNow.AddSeconds(1)));
        var options = d.Options;
        await Task.Delay(1100);
        Assert.Equal(0, (await DesktopStatusAsync(d)).MovesInUnhomedWarehouses);

        await PostDocumentAsync(d.C, new SaveStockDocumentRequest(StockDocumentType.Receipt, Mar5, d.Other,
            new List<StockDocumentLineRequest> { new(d.C.Laptop, 2m, 100m) }, PartnerId: d.C.Vendor));
        await PostDocumentAsync(d.C, new SaveStockDocumentRequest(StockDocumentType.Receipt, Mar5, d.Main,
            new List<StockDocumentLineRequest> { new(d.C.Laptop, 3m, 100m) }, PartnerId: d.C.Vendor));
        await PostDocumentAsync(d.C, new SaveStockDocumentRequest(StockDocumentType.Receipt, Mar5, d.Other,
            new List<StockDocumentLineRequest> { new(d.C.Laptop, 4m, 100m) }, PartnerId: d.C.Vendor));

        var status = await DesktopStatusAsync(d with { Options = options });

        Assert.Equal(2, status.MovesInUnhomedWarehouses);
    }
}
