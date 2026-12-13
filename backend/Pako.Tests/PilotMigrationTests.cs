using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Pako.Api;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Services.Sync;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Pos;
using Pako.Domain.Sync;
using Pako.Infrastructure;
using Pako.Infrastructure.Sync;
using static Pako.Tests.StockReportTestSupport;

namespace Pako.Tests;

public sealed class PilotMigrationTests : IAsyncLifetime
{
    private readonly List<PakoDbContext> _contexts = new();
    private PakoDbContext _db = null!;
    private string _cs = null!;
    private StockCo _c = null!;
    private Guid _home;
    private Guid _pilot;
    private Guid _pilot2;

    public async Task InitializeAsync()
    {
        _db = await PostgresTestDatabase.CreateAsync();
        _contexts.Add(_db);
        _cs = _db.Database.GetConnectionString()!;
        _c = await SeedAsync(_db);
        _home = await HomeAsync("Prizren");
        _pilot = await WarehouseAsync("PILOT");
        _pilot2 = await WarehouseAsync("PILOT2");
    }

    public async Task DisposeAsync()
    {
        foreach (var db in _contexts) await db.DisposeAsync();
    }

    private PakoDbContext Cloud(params IInterceptor[] interceptors)
    {
        var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_cs).AddInterceptors(interceptors).Options, null, ISyncSide.Cloud);
        _contexts.Add(db);
        return db;
    }

    private PilotMigration Pilot(params IInterceptor[] interceptors) => new(Cloud(interceptors), TimeProvider.System);

    private async Task<Guid> HomeAsync(string name)
    {
        var id = Guid.NewGuid();
        _db.SyncHomes.Add(new SyncHome { Id = id, CompanyId = _c.Id, Name = name, CreatedAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow });
        await _db.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> WarehouseAsync(string code) =>
        ((WarehouseResponse)Assert.IsAssignableFrom<ObjectResult>((await Inventory(_c).CreateWarehouse(_c.Id, new SaveWarehouseRequest(code, code, null))).Result).Value!).Id;

    private Task ReceiveAsync(Guid warehouse, Guid item, decimal quantity, decimal cost, string? lot = null, DateOnly? expiry = null) =>
        PostDocumentAsync(_c, new SaveStockDocumentRequest(StockDocumentType.Receipt, Mar5, warehouse,
            new List<StockDocumentLineRequest> { new(item, quantity, cost, LotNumber: lot, ExpiryDate: expiry) }, PartnerId: _c.Vendor));

    private Task WriteOffAsync(Guid warehouse, Guid item, decimal quantity, string? lot = null) =>
        PostDocumentAsync(_c, new SaveStockDocumentRequest(StockDocumentType.WriteOff, Mar20, warehouse,
            new List<StockDocumentLineRequest> { new(item, quantity, LotNumber: lot) }, Reason: WriteOffReason.Other, AtkNoticeDate: Mar1));

    private static PilotPlanRequest Request(Guid home, params Guid[] warehouses) => new(home, warehouses.ToList());

    private async Task<int> AuditsAsync(string action) =>
        await Cloud().AuditEntries.AsNoTracking().CountAsync(a => a.CompanyId == _c.Id && a.Action == action);

    private async Task<List<(Guid Warehouse, Guid Home)>> HomesAsync() =>
        (await Cloud().WarehouseHomes.AsNoTracking().Where(h => h.CompanyId == _c.Id).ToListAsync())
        .Select(h => (h.WarehouseId, h.HomeId)).OrderBy(h => h.WarehouseId).ToList();

    private async Task<List<FiscalDocument>> CouponsAsync(Guid warehouse, int sales)
    {
        await ReceiveAsync(warehouse, _c.Laptop, 10m, 100m);
        var pos = SyncScenarioHarness.Pos(_c);
        var store = (StoreResponse)Assert.IsAssignableFrom<ObjectResult>((await pos.CreateStore(_c.Id,
            new SaveStoreRequest("PR1", "Prishtina 1", "Rr. Agim Ramadani", 1, "Prishtinë", warehouse))).Result).Value!;
        var register = (RegisterResponse)Assert.IsAssignableFrom<ObjectResult>((await SyncScenarioHarness.Pos(_c).CreateRegister(_c.Id,
            new SaveRegisterRequest(store.Id, "K1", "Arka 1", RegisterProfile.Retail, FiscalMode.Training, 1, _c.Account("100100")))).Result).Value!;
        var session = (SessionSummaryResponse)Assert.IsAssignableFrom<ObjectResult>((await SyncScenarioHarness.Pos(_c).OpenSession(_c.Id, register.Id, new OpenSessionRequest(50m))).Result).Value!;
        var cash = (await _db.PaymentMethods.AsNoTracking().FirstAsync(m => m.CompanyId == _c.Id && m.Kind == PaymentMethodKind.Cash)).Id;
        for (var i = 0; i < sales; i++)
        {
            Assert.IsAssignableFrom<ObjectResult>((await SyncScenarioHarness.Pos(_c).SubmitOrder(_c.Id,
                new PosOrderRequest(Guid.NewGuid(), session.Id, PosOrderKind.Sale, new DateTime(2026, 10, 31, 10, 0, 0, DateTimeKind.Utc),
                    new List<PosOrderLineRequest> { new(_c.Laptop, "Laptop", 1m, 236m, null) }, new List<PosPaymentRequest> { new(cash, 236m) }))).Result);
        }
        var documents = await _db.FiscalDocuments.AsNoTracking().Where(d => d.RegisterId == register.Id).OrderBy(d => d.CouponId).ToListAsync();
        await _db.Database.ExecuteSqlInterpolatedAsync($"UPDATE pos_registers SET \"EncryptedPrivateKeyPem\" = 'fk1.test.n.c.t' WHERE \"Id\" = {register.Id}");
        return documents;
    }

    private async Task<Dictionary<string, long>> RowCountsAsync()
    {
        var schema = new NpgsqlConnectionStringBuilder(_cs).SearchPath!;
        await using var connection = new NpgsqlConnection(_cs);
        await connection.OpenAsync();
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand("SELECT table_name FROM information_schema.tables WHERE table_schema = @s AND table_type = 'BASE TABLE' ORDER BY 1", connection))
        {
            list.Parameters.AddWithValue("s", schema);
            await using var reader = await list.ExecuteReaderAsync();
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        }
        var counts = new Dictionary<string, long>();
        foreach (var table in tables)
        {
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM \"{schema}\".\"{table}\"", connection);
            counts[table] = (long)(await count.ExecuteScalarAsync())!;
        }
        return counts;
    }

    private async Task<string> FiscalHashAsync()
    {
        await using var connection = new NpgsqlConnection(_cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT coalesce((SELECT md5(string_agg(f::text, '|' ORDER BY f."Id")) FROM fiscal_documents f), '')
                || ':' || coalesce((SELECT md5(string_agg(r::text, '|' ORDER BY r."Id")) FROM pos_registers r), '')
            """, connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private sealed class CommandLog : DbCommandInterceptor
    {
        public readonly List<string> Sql = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            lock (Sql) Sql.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            lock (Sql) Sql.Add(command.CommandText);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            lock (Sql) Sql.Add(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class FailFirstSave : SaveChangesInterceptor
    {
        public int Failures = 1;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Decrement(ref Failures) >= 0) throw new DbUpdateException("injected failure midway through apply");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task Plan_ReportsStockLeftUnmappedAndCoupons_WritesNothing()
    {
        var coupons = await CouponsAsync(_pilot, 2);
        await _db.FiscalDocuments.Where(d => d.Id == coupons[1].Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.AtkStatus, AtkStatus.Pending));
        var before = await RowCountsAsync();

        var outcome = await Pilot().PlanAsync(_c.Id, Request(_home, _pilot, _pilot2));

        Assert.Equal(StatusCodes.Status200OK, outcome.Status);
        var plan = outcome.Value!;
        var left = Assert.Single(plan.StockLeftBehind);
        Assert.Equal((_pilot, _c.Laptop, 1, "Laptop", (string?)null, 8m, 800m), (left.WarehouseId, left.ItemId, left.ItemCode, left.ItemName, left.LotNumber, left.Quantity, left.Value));
        var unmapped = Assert.Single(plan.UnmappedItems);
        Assert.Equal((_c.Laptop, PilotMigration.NotInMasterFeed), (unmapped.ItemId, unmapped.Reason));
        var register = Assert.Single(plan.Coupons);
        Assert.Equal((_pilot, "K1", 2, 1, 0, coupons[^1].CouponId), (register.WarehouseId, register.RegisterCode, register.Coupons, register.Unsent, register.Rejected, register.LastCouponId));
        Assert.Equal([$"{PilotMigration.HasCloudStock}:PILOT"], plan.Blockers);
        Assert.Equal(["Blocked", "Ready"], plan.Warehouses.OrderBy(w => w.Code).Select(w => w.Status));
        Assert.Equal(8m, plan.Warehouses.Single(w => w.WarehouseId == _pilot).CloudQuantity);
        Assert.Equal(before, await RowCountsAsync());
    }

    [Fact]
    public async Task Plan_NeverReadsKeyColumns()
    {
        await CouponsAsync(_pilot, 1);
        var log = new CommandLog();

        var outcome = await Pilot(log).PlanAsync(_c.Id, Request(_home, _pilot));
        Assert.Single(outcome.Value!.Coupons);
        await Pilot(log).ApplyAsync(_c.Id, Request(_home, _pilot2), null);
        await Pilot(log).RollbackAsync(_c.Id, new PilotRollbackRequest(_home, [_pilot2]), null);

        Assert.Contains(log.Sql, s => s.Contains("fiscal_documents"));
        Assert.Contains(log.Sql, s => s.Contains("pos_registers"));
        Assert.DoesNotContain(log.Sql, s => s.Contains("EncryptedPrivateKeyPem", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Plan_OpeningDocuments_MatchCloudBalancesPerLot()
    {
        var serum = await AddItemAsync(_c, 7, "Serum");
        await _db.Items.Where(i => i.Id == serum.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.TrackLots, true));
        await ReceiveAsync(_pilot, serum.Id, 10m, 20m, "L1", new DateOnly(2027, 6, 30));
        await ReceiveAsync(_pilot, serum.Id, 4m, 26m, "L2");
        await ReceiveAsync(_pilot, _c.Laptop, 3m, 100m);
        await WriteOffAsync(_pilot, serum.Id, 1m, "L1");

        var plan = (await Pilot().PlanAsync(_c.Id, Request(_home, _pilot))).Value!;

        var document = Assert.Single(plan.OpeningDocuments);
        Assert.Equal((StockDocumentType.Opening, _pilot), (document.Type, document.WarehouseId));
        var cost = await _db.ItemCosts.AsNoTracking().Where(i => i.CompanyId == _c.Id).ToDictionaryAsync(i => i.ItemId, i => i.AverageCost);
        Assert.Equal(
            new[]
            {
                (_c.Laptop, (string?)null, 3m, (DateOnly?)null, (decimal?)cost[_c.Laptop]),
                (serum.Id, "L1", 9m, new DateOnly(2027, 6, 30), cost[serum.Id]),
                (serum.Id, "L2", 4m, null, cost[serum.Id]),
            }.OrderBy(l => l.Item1).ThenBy(l => l.Item2, StringComparer.Ordinal),
            document.Lines.Select(l => (l.ItemId, l.LotNumber, l.Quantity, l.ExpiryDate, l.UnitCost)).OrderBy(l => l.ItemId).ThenBy(l => l.LotNumber, StringComparer.Ordinal));
        Assert.Equal(
            plan.StockLeftBehind.Select(l => (l.ItemId, l.LotNumber, l.Quantity)).OrderBy(l => l.ItemId).ThenBy(l => l.LotNumber, StringComparer.Ordinal),
            document.Lines.Select(l => (l.ItemId, l.LotNumber, l.Quantity)).OrderBy(l => l.ItemId).ThenBy(l => l.LotNumber, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Apply_WarehouseWithCloudStock_Refused()
    {
        await ReceiveAsync(_pilot, _c.Laptop, 5m, 100m);

        var refused = await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot), null);

        Assert.Equal((StatusCodes.Status409Conflict, PilotMigration.HasCloudStock), (refused.Status, refused.Code));
        Assert.Empty(await HomesAsync());
        Assert.Equal(0, await AuditsAsync(PilotMigration.AppliedAction));

        await WriteOffAsync(_pilot, _c.Laptop, 5m);
        var applied = await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot), null);
        Assert.Equal([_pilot], applied.Value!.Homed);
        Assert.Equal([(_pilot, _home)], await HomesAsync());
    }

    [Fact]
    public async Task Apply_WarehouseHomedElsewhere_Refused()
    {
        var other = await HomeAsync("Peja");
        _db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = _pilot, CompanyId = _c.Id, HomeId = other, AssignedAt = DateTimeOffset.UtcNow });
        await _db.SaveChangesAsync();

        var refused = await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot2, _pilot), null);

        Assert.Equal((StatusCodes.Status409Conflict, PilotMigration.HomedElsewhere), (refused.Status, refused.Code));
        Assert.Equal([(_pilot, other)], await HomesAsync());
    }

    [Fact]
    public async Task Apply_OpenHomeTransfer_Refused()
    {
        var other = await HomeAsync("Peja");
        var shop = Cloud();
        shop.HomeTransfers.Add(new HomeTransfer
        {
            Id = Guid.NewGuid(), CompanyId = _c.Id, SourceWarehouseId = _c.ShopWarehouse, DestinationWarehouseId = _pilot, SourceHomeId = other,
            State = HomeTransferState.Shipped, RequestedAt = DateTimeOffset.UtcNow,
        });
        shop.HomeTransfers.Add(new HomeTransfer
        {
            Id = Guid.NewGuid(), CompanyId = _c.Id, SourceWarehouseId = _pilot2, DestinationWarehouseId = _c.ShopWarehouse,
            State = HomeTransferState.Received, RequestedAt = DateTimeOffset.UtcNow,
        });
        await shop.SaveChangesAsync();

        var refused = await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot, _pilot2), null);
        var plan = (await Pilot().PlanAsync(_c.Id, Request(_home, _pilot, _pilot2))).Value!;

        Assert.Equal((StatusCodes.Status409Conflict, PilotMigration.OpenTransfers), (refused.Status, refused.Code));
        Assert.Equal([$"{PilotMigration.OpenTransfers}:PILOT"], plan.Blockers);
        Assert.Empty(await HomesAsync());
    }

    [Fact]
    public async Task Apply_DraftStockDocumentInWarehouse_Refused()
    {
        _db.StockDocuments.Add(new StockDocument
        {
            Id = Guid.NewGuid(), CompanyId = _c.Id, Type = StockDocumentType.Transfer, State = StockDocumentState.Draft, Date = Mar5,
            WarehouseId = _c.ShopWarehouse, DestinationWarehouseId = _pilot,
        });
        await _db.SaveChangesAsync();

        var refused = await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot), null);

        Assert.Equal((StatusCodes.Status409Conflict, PilotMigration.DraftDocuments), (refused.Status, refused.Code));
        Assert.Equal(1, (await Pilot().PlanAsync(_c.Id, Request(_home, _pilot))).Value!.Warehouses.Single().DraftDocuments);
        Assert.Empty(await HomesAsync());
    }

    [Fact]
    public async Task Apply_Twice_SecondIsNoOp_NoDuplicateAudit()
    {
        var first = await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot, _pilot2), "user-1");
        var changesAfterFirst = await Cloud().SyncMasterChanges.AsNoTracking().CountAsync(m => m.CompanyId == _c.Id && m.EntityType == MasterChangeCapture.Warehouse);
        var second = await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot2, _pilot), "user-1");

        Assert.Equal(new[] { _pilot, _pilot2 }.Order(), first.Value!.Homed.Order());
        Assert.Empty(first.Value.AlreadyHomed);
        Assert.Empty(second.Value!.Homed);
        Assert.Equal(new[] { _pilot, _pilot2 }.Order(), second.Value.AlreadyHomed.Order());
        Assert.Equal(1, await AuditsAsync(PilotMigration.AppliedAction));
        Assert.Equal(2, changesAfterFirst);
        Assert.Equal(changesAfterFirst, await Cloud().SyncMasterChanges.AsNoTracking().CountAsync(m => m.CompanyId == _c.Id && m.EntityType == MasterChangeCapture.Warehouse));
        var audit = await Cloud().AuditEntries.AsNoTracking().SingleAsync(a => a.Action == PilotMigration.AppliedAction);
        Assert.Equal(("SyncHome", _home.ToString(), "user-1"), (audit.EntityType, audit.EntityId, audit.UserId));
    }

    [Fact]
    public async Task Apply_FailsMidway_RerunCompletes()
    {
        await Assert.ThrowsAnyAsync<DbUpdateException>(() => Pilot(new FailFirstSave()).ApplyAsync(_c.Id, Request(_home, _pilot, _pilot2), null));
        Assert.Empty(await HomesAsync());
        Assert.Equal(0, await AuditsAsync(PilotMigration.AppliedAction));

        _db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = _pilot, CompanyId = _c.Id, HomeId = _home, AssignedAt = DateTimeOffset.UtcNow });
        await _db.SaveChangesAsync();
        var rerun = await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot, _pilot2), null);

        Assert.Equal([_pilot2], rerun.Value!.Homed);
        Assert.Equal([_pilot], rerun.Value.AlreadyHomed);
        Assert.Equal(new[] { (_pilot, _home), (_pilot2, _home) }.OrderBy(h => h.Item1), await HomesAsync());
        Assert.Equal(1, await AuditsAsync(PilotMigration.AppliedAction));
    }

    [Fact]
    public async Task Rollback_HomeHasUnackedEvents_Refused()
    {
        await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot), null);
        var now = DateTimeOffset.UtcNow;
        await _db.SyncHomes.Where(h => h.Id == _home).ExecuteUpdateAsync(s => s.SetProperty(h => h.UnsentEvents, 4).SetProperty(h => h.LastSeenAt, now));

        var pending = await Pilot().RollbackAsync(_c.Id, new PilotRollbackRequest(_home, [_pilot]), null);

        await _db.SyncHomes.Where(h => h.Id == _home).ExecuteUpdateAsync(s => s.SetProperty(h => h.UnsentEvents, 0).SetProperty(h => h.LastAppliedAt, now.AddSeconds(5)));
        var stale = await Pilot().RollbackAsync(_c.Id, new PilotRollbackRequest(_home, [_pilot]), null);

        Assert.Equal((StatusCodes.Status409Conflict, PilotMigration.HomeNotDrained), (pending.Status, pending.Code));
        Assert.Equal((StatusCodes.Status409Conflict, PilotMigration.HomeNotDrained), (stale.Status, stale.Code));
        Assert.Equal([(_pilot, _home)], await HomesAsync());
        Assert.Equal(0, await AuditsAsync(PilotMigration.RolledBackAction));

        await _db.SyncHomes.Where(h => h.Id == _home).ExecuteUpdateAsync(s => s.SetProperty(h => h.LastSeenAt, now.AddSeconds(10)));
        var drained = await Pilot().RollbackAsync(_c.Id, new PilotRollbackRequest(_home, [_pilot]), null);
        Assert.Equal([_pilot], drained.Value!.Unhomed);
        Assert.Empty(await HomesAsync());
    }

    [Fact]
    public async Task Rollback_DrainedButHeartbeatStale_Refused()
    {
        await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot), null);
        var twoDaysAgo = DateTimeOffset.UtcNow.AddDays(-2);
        await _db.SyncHomes.Where(h => h.Id == _home).ExecuteUpdateAsync(s => s.SetProperty(h => h.UnsentEvents, 0)
            .SetProperty(h => h.LastAppliedAt, twoDaysAgo).SetProperty(h => h.LastSeenAt, twoDaysAgo.AddSeconds(5)));

        var stale = await Pilot().RollbackAsync(_c.Id, new PilotRollbackRequest(_home, [_pilot]), null);

        Assert.Equal((StatusCodes.Status409Conflict, PilotMigration.HomeHeartbeatStale), (stale.Status, stale.Code));
        Assert.Equal([(_pilot, _home)], await HomesAsync());
        Assert.Equal(0, await AuditsAsync(PilotMigration.RolledBackAction));

        await _db.SyncHomes.Where(h => h.Id == _home).ExecuteUpdateAsync(s => s.SetProperty(h => h.LastSeenAt, DateTimeOffset.UtcNow.Add(-PilotMigration.HeartbeatFreshness).AddMinutes(1)));
        var fresh = await Pilot().RollbackAsync(_c.Id, new PilotRollbackRequest(_home, [_pilot]), null);
        Assert.Equal([_pilot], fresh.Value!.Unhomed);
    }

    [Fact]
    public async Task Rollback_RevokedHome_Allowed()
    {
        await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot), null);
        await _db.SyncHomes.Where(h => h.Id == _home).ExecuteUpdateAsync(s => s.SetProperty(h => h.UnsentEvents, 9).SetProperty(h => h.RevokedAt, DateTimeOffset.UtcNow));

        var rollback = await Pilot().RollbackAsync(_c.Id, new PilotRollbackRequest(_home, [_pilot]), "user-2");

        Assert.Equal([_pilot], rollback.Value!.Unhomed);
        Assert.Empty(await HomesAsync());
        Assert.Equal(1, await AuditsAsync(PilotMigration.RolledBackAction));
        var apply = await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot), null);
        Assert.Equal((StatusCodes.Status400BadRequest, "SyncHomeUnknown"), (apply.Status, apply.Code));
    }

    [Fact]
    public async Task Rollback_ThenApply_RestoresSameHomes()
    {
        var other = await HomeAsync("Peja");
        await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot, _pilot2), null);
        var applied = await HomesAsync();

        var rollback = await Pilot().RollbackAsync(_c.Id, new PilotRollbackRequest(_home, [_pilot, _pilot2, _c.ShopWarehouse]), null);
        Assert.Equal(new[] { _pilot, _pilot2 }.Order(), rollback.Value!.Unhomed.Order());
        Assert.Equal([_c.ShopWarehouse], rollback.Value.NotHomedHere);
        Assert.Empty(await HomesAsync());
        var again = await Pilot().RollbackAsync(_c.Id, new PilotRollbackRequest(_home, [_pilot, _pilot2]), null);
        Assert.Empty(again.Value!.Unhomed);

        var reapplied = await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot, _pilot2), null);

        Assert.Equal(new[] { _pilot, _pilot2 }.Order(), reapplied.Value!.Homed.Order());
        Assert.Equal(applied, await HomesAsync());
        Assert.Equal(2, await AuditsAsync(PilotMigration.AppliedAction));
        Assert.Equal(1, await AuditsAsync(PilotMigration.RolledBackAction));
        var foreign = await Pilot().RollbackAsync(_c.Id, new PilotRollbackRequest(other, [_pilot]), null);
        Assert.Equal([_pilot], foreign.Value!.NotHomedHere);
        Assert.Equal(applied, await HomesAsync());
    }

    [Fact]
    public async Task Pilot_NonAdmin_403()
    {
        using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", _cs);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("Platform:AllowSelfRegistration", "true");
            b.UseSetting("BackgroundJobs:Enabled", "false");
            b.UseSetting("Sync:CloudEnabled", "true");
        });
        var (owner, _) = await UserAsync(host);
        var created = await owner.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Pilot Co"));
        created.EnsureSuccessStatusCode();
        var companyId = (await created.Content.ReadFromJsonAsync<CompanyResponse>())!.Id;
        var (viewer, viewerEmail) = await UserAsync(host);
        var viewerId = await _db.Users.AsNoTracking().Where(u => u.Email == viewerEmail).Select(u => u.Id).SingleAsync();
        _db.Memberships.Add(Membership.ForCompany(viewerId, companyId, MembershipRole.ClientViewer));
        await _db.SaveChangesAsync();
        var body = new PilotPlanRequest(Guid.NewGuid(), [Guid.NewGuid()]);
        var rollback = new PilotRollbackRequest(Guid.NewGuid(), [Guid.NewGuid()]);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"/api/companies/{companyId}/sync/pilot/plan", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"/api/companies/{companyId}/sync/pilot/apply", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"/api/companies/{companyId}/sync/pilot/rollback", rollback)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync($"/api/companies/{companyId}/sync/pilot/plan", body)).StatusCode);
    }

    private static async Task<(HttpClient Client, string Email)> UserAsync(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        var email = $"user-{Guid.NewGuid():N}@example.com";
        var registered = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(email, "Passw0rd!x"));
        registered.EnsureSuccessStatusCode();
        var auth = (await registered.Content.ReadFromJsonAsync<AuthResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        return (client, email);
    }

    [Fact]
    public async Task Pilot_HiddenOnDesktop_404()
    {
        var request = Request(_home, _pilot);
        var rollback = new PilotRollbackRequest(_home, [_pilot]);
        foreach (var side in new[] { ISyncSide.Home(_home, _c.Id), ISyncSide.Off })
        {
            Assert.IsType<NotFoundResult>((await Controller().Plan(_c.Id, request, Pilot(), side, new NullStringLocalizer<ErrorMessages>())).Result);
            Assert.IsType<NotFoundResult>((await Controller().Apply(_c.Id, request, Pilot(), side, new NullStringLocalizer<ErrorMessages>())).Result);
            Assert.IsType<NotFoundResult>((await Controller().Rollback(_c.Id, rollback, Pilot(), side, new NullStringLocalizer<ErrorMessages>())).Result);
        }
        Assert.Empty(await HomesAsync());

        var plan = Assert.IsType<OkObjectResult>((await Controller().Plan(_c.Id, request, Pilot(), ISyncSide.Cloud, new NullStringLocalizer<ErrorMessages>())).Result);
        Assert.IsType<PilotPlanResponse>(plan.Value);
        Assert.IsType<OkObjectResult>((await Controller().Apply(_c.Id, request, Pilot(), ISyncSide.Cloud, new NullStringLocalizer<ErrorMessages>())).Result);
        Assert.Equal([(_pilot, _home)], await HomesAsync());
    }

    private SyncPilotController Controller() => new()
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, _c.UserId.ToString()) }, "TestAuth")),
            },
        },
    };

    [Fact]
    public async Task Pilot_FiscalTablesUntouched()
    {
        var coupons = await CouponsAsync(_pilot, 2);
        await WriteOffAsync(_pilot, _c.Laptop, 8m);
        var before = await FiscalHashAsync();

        var applied = await Pilot().ApplyAsync(_c.Id, Request(_home, _pilot), null);
        var afterApply = await FiscalHashAsync();
        var rolledBack = await Pilot().RollbackAsync(_c.Id, new PilotRollbackRequest(_home, [_pilot]), null);
        var afterRollback = await FiscalHashAsync();

        Assert.Equal([_pilot], applied.Value!.Homed);
        Assert.Equal([_pilot], rolledBack.Value!.Unhomed);
        Assert.Equal(2, coupons.Count);
        Assert.Equal(before, afterApply);
        Assert.Equal(before, afterRollback);
        Assert.Equal(2, await Cloud().FiscalDocuments.CountAsync(d => d.CompanyId == _c.Id));
        Assert.Equal(1, await Cloud().PosRegisters.CountAsync(r => r.CompanyId == _c.Id && r.EncryptedPrivateKeyPem == "fk1.test.n.c.t"));
    }
}
