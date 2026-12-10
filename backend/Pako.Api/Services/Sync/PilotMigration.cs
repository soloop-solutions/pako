using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Domain.Inventory;
using Pako.Domain.Pos;
using Pako.Domain.Sync;
using Pako.Infrastructure;
using Pako.Infrastructure.Sync;

namespace Pako.Api.Services.Sync;

public sealed record PilotOutcome<T>(T? Value, int Status, string? Code, IReadOnlyList<string>? Blockers = null);

public sealed class PilotMigration(PakoDbContext db, TimeProvider clock)
{
    public const string HasCloudStock = "PilotWarehouseHasCloudStock";
    public const string HomedElsewhere = "PilotWarehouseHomedElsewhere";
    public const string OpenTransfers = "PilotOpenTransfers";
    public const string DraftDocuments = "PilotDraftStockDocuments";
    public const string HomeNotDrained = "PilotHomeNotDrained";
    public const string HomeHeartbeatStale = "PilotHomeHeartbeatStale";
    public const string WarehouseUnknown = "PilotWarehouseUnknown";
    public const string HomeUnknown = "SyncHomeUnknown";
    public const string NotInMasterFeed = "NotInMasterFeed";
    public const string ReportedByHome = "ReportedUnmappedByHome";
    public const string Ready = "Ready";
    public const string AlreadyHomed = "AlreadyHomed";
    public const string Blocked = "Blocked";
    public const string AppliedAction = "PilotMigrationApplied";
    public const string RolledBackAction = "PilotMigrationRolledBack";
    public const string AuditEntity = "SyncHome";
    public const string OpeningNote = "Pilot migration";

    public static readonly TimeSpan HeartbeatFreshness = TimeSpan.FromMinutes(10);

    private static readonly HomeTransferState[] OpenStates = [HomeTransferState.Requested, HomeTransferState.Approved, HomeTransferState.Shipped];

    private sealed record Target(Guid Id, string Code, string Name);

    private sealed record Balance(Guid WarehouseId, Guid ItemId, string LotKey, decimal Quantity, DateOnly? Expiry);

    public async Task<PilotOutcome<PilotPlanResponse>> PlanAsync(Guid companyId, PilotPlanRequest request, CancellationToken ct = default)
    {
        var (targets, code) = await ValidateAsync(companyId, request.HomeId, request.WarehouseIds, false, ct);
        if (code is not null) return new(null, StatusCodes.Status400BadRequest, code);
        return new(await BuildAsync(companyId, request.HomeId, targets!, true, ct), StatusCodes.Status200OK, null);
    }

    public async Task<PilotOutcome<PilotApplyResponse>> ApplyAsync(Guid companyId, PilotPlanRequest request, string? userId, CancellationToken ct = default)
    {
        var (targets, code) = await ValidateAsync(companyId, request.HomeId, request.WarehouseIds, false, ct);
        if (code is not null) return new(null, StatusCodes.Status400BadRequest, code);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(companyId, ct);
        var plan = await BuildAsync(companyId, request.HomeId, targets!, false, ct);
        if (plan.Blockers.Count > 0)
        {
            return new(null, StatusCodes.Status409Conflict, plan.Blockers[0].Split(':')[0], plan.Blockers);
        }

        var already = plan.Warehouses.Where(w => w.Status == AlreadyHomed).Select(w => w.WarehouseId).ToList();
        var homed = plan.Warehouses.Where(w => w.Status == Ready).Select(w => w.WarehouseId).ToList();
        if (homed.Count > 0)
        {
            var now = clock.GetUtcNow();
            foreach (var warehouseId in homed)
            {
                db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = warehouseId, CompanyId = companyId, HomeId = request.HomeId, AssignedAt = now });
            }
            AuditController.Stage(db, companyId, AuditEntity, request.HomeId.ToString(), AppliedAction, userId,
                JsonSerializer.Serialize(new { warehouses = homed }));
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return new(new PilotApplyResponse(homed, already), StatusCodes.Status200OK, null);
    }

    public async Task<PilotOutcome<PilotRollbackResponse>> RollbackAsync(Guid companyId, PilotRollbackRequest request, string? userId, CancellationToken ct = default)
    {
        var (targets, code) = await ValidateAsync(companyId, request.HomeId, request.WarehouseIds, true, ct);
        if (code is not null) return new(null, StatusCodes.Status400BadRequest, code);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(companyId, ct);
        var ids = targets!.Select(t => t.Id).ToList();
        var rows = await db.WarehouseHomes
            .Where(h => h.CompanyId == companyId && h.HomeId == request.HomeId && ids.Contains(h.WarehouseId))
            .ToListAsync(ct);
        var unhomed = ids.Where(id => rows.Any(r => r.WarehouseId == id)).ToList();
        var notHere = ids.Except(unhomed).ToList();
        if (rows.Count > 0)
        {
            var home = await db.SyncHomes.AsNoTracking().SingleAsync(h => h.Id == request.HomeId, ct);
            if (home.RevokedAt is null && !Fresh(home, clock.GetUtcNow()))
            {
                return new(null, StatusCodes.Status409Conflict, HomeHeartbeatStale);
            }
            if (home.RevokedAt is null && !Drained(home))
            {
                return new(null, StatusCodes.Status409Conflict, HomeNotDrained);
            }
            db.WarehouseHomes.RemoveRange(rows);
            AuditController.Stage(db, companyId, AuditEntity, request.HomeId.ToString(), RolledBackAction, userId,
                JsonSerializer.Serialize(new { warehouses = unhomed }));
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return new(new PilotRollbackResponse(unhomed, notHere), StatusCodes.Status200OK, null);
    }

    public static bool Fresh(SyncHome home, DateTimeOffset now) =>
        home.LastSeenAt is { } seen && now - seen <= HeartbeatFreshness;

    public static bool Drained(SyncHome home) =>
        home.UnsentEvents == 0 && (home.LastAppliedAt is not { } applied || home.LastSeenAt is { } seen && seen >= applied);

    private Task LockAsync(Guid companyId, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({SyncLockKeys.Pilot(companyId)}, 0))", ct);

    private async Task<(List<Target>? Targets, string? Code)> ValidateAsync(
        Guid companyId, Guid homeId, List<Guid>? warehouseIds, bool allowRevoked, CancellationToken ct)
    {
        if (!await db.SyncHomes.AnyAsync(h => h.Id == homeId && h.CompanyId == companyId && (allowRevoked || h.RevokedAt == null), ct))
        {
            return (null, HomeUnknown);
        }
        var ids = (warehouseIds ?? []).Distinct().ToList();
        if (ids.Count == 0) return (null, WarehouseUnknown);
        var targets = await db.Warehouses.AsNoTracking()
            .Where(w => w.CompanyId == companyId && ids.Contains(w.Id))
            .Select(w => new Target(w.Id, w.Code, w.Name))
            .ToListAsync(ct);
        if (targets.Count != ids.Count) return (null, WarehouseUnknown);
        return (targets.OrderBy(t => t.Code, StringComparer.Ordinal).ThenBy(t => t.Id).ToList(), null);
    }

    private async Task<PilotPlanResponse> BuildAsync(Guid companyId, Guid homeId, List<Target> targets, bool withCoupons, CancellationToken ct)
    {
        var ids = targets.Select(t => t.Id).ToList();
        var homes = await db.WarehouseHomes.AsNoTracking()
            .Where(h => ids.Contains(h.WarehouseId))
            .ToDictionaryAsync(h => h.WarehouseId, h => h.HomeId, ct);
        var balances = await BalancesAsync(companyId, ids, ct);

        var itemIds = balances.Select(b => b.ItemId).Distinct().ToList();
        var items = await db.Items.AsNoTracking()
            .Where(i => i.CompanyId == companyId && itemIds.Contains(i.Id))
            .Select(i => new { i.Id, i.Code, i.Name })
            .ToDictionaryAsync(i => i.Id, ct);
        var costs = await db.ItemCosts.AsNoTracking()
            .Where(c => c.CompanyId == companyId && itemIds.Contains(c.ItemId))
            .ToDictionaryAsync(c => c.ItemId, c => c.AverageCost, ct);
        decimal Value(Balance b) => Math.Round(b.Quantity * costs.GetValueOrDefault(b.ItemId), 2, MidpointRounding.AwayFromZero);

        var ordered = balances
            .OrderBy(b => targets.FindIndex(t => t.Id == b.WarehouseId))
            .ThenBy(b => items[b.ItemId].Code)
            .ThenBy(b => b.LotKey, StringComparer.Ordinal)
            .ToList();
        var left = ordered.Select(b => new PilotStockLeftLine(b.WarehouseId, b.ItemId, items[b.ItemId].Code, items[b.ItemId].Name,
            b.LotKey == SyncLotKey.None ? null : b.LotKey, b.Quantity, Value(b))).ToList();

        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var opening = targets
            .Select(t => (Target: t, Lines: ordered.Where(b => b.WarehouseId == t.Id && b.Quantity > 0)
                .Select(b => new StockDocumentLineRequest(b.ItemId, b.Quantity, costs.TryGetValue(b.ItemId, out var cost) ? cost : null,
                    LotNumber: b.LotKey == SyncLotKey.None ? null : b.LotKey, ExpiryDate: b.Expiry))
                .ToList()))
            .Where(d => d.Lines.Count > 0)
            .Select(d => new SaveStockDocumentRequest(StockDocumentType.Opening, today, d.Target.Id, d.Lines, Notes: OpeningNote))
            .ToList();

        var drafts = await db.StockDocuments.AsNoTracking()
            .Where(d => d.CompanyId == companyId && d.State == StockDocumentState.Draft
                && (ids.Contains(d.WarehouseId) || (d.DestinationWarehouseId != null && ids.Contains(d.DestinationWarehouseId.Value))))
            .Select(d => new { d.WarehouseId, d.DestinationWarehouseId })
            .ToListAsync(ct);
        var transfers = await db.HomeTransfers.AsNoTracking()
            .Where(t => t.CompanyId == companyId && OpenStates.Contains(t.State)
                && (ids.Contains(t.SourceWarehouseId) || ids.Contains(t.DestinationWarehouseId)))
            .Select(t => new { t.SourceWarehouseId, t.DestinationWarehouseId })
            .ToListAsync(ct);

        var lines = new List<PilotWarehouseLine>();
        var blockers = new List<string>();
        foreach (var t in targets)
        {
            var home = homes.TryGetValue(t.Id, out var h) ? h : (Guid?)null;
            var stock = ordered.Where(b => b.WarehouseId == t.Id).ToList();
            var draftCount = drafts.Count(d => d.WarehouseId == t.Id || d.DestinationWarehouseId == t.Id);
            var transferCount = transfers.Count(x => x.SourceWarehouseId == t.Id || x.DestinationWarehouseId == t.Id);
            var own = new List<string>();
            if (home != homeId)
            {
                if (home is not null) own.Add(HomedElsewhere);
                if (stock.Count > 0) own.Add(HasCloudStock);
                if (draftCount > 0) own.Add(DraftDocuments);
                if (transferCount > 0) own.Add(OpenTransfers);
            }
            blockers.AddRange(own.Select(code => $"{code}:{t.Code}"));
            var status = home == homeId ? AlreadyHomed : own.Count > 0 ? Blocked : Ready;
            lines.Add(new PilotWarehouseLine(t.Id, t.Code, t.Name, home, status, stock.Sum(b => b.Quantity), stock.Sum(Value), draftCount, transferCount));
        }

        return new PilotPlanResponse(lines, left, await UnmappedAsync(companyId, homeId, left, ct),
            withCoupons ? await CouponsAsync(companyId, ids, ct) : [], opening, blockers);
    }

    private async Task<List<Balance>> BalancesAsync(Guid companyId, List<Guid> ids, CancellationToken ct)
    {
        var locations = db.StockLocations.Where(l => l.CompanyId == companyId && l.WarehouseId != null && ids.Contains(l.WarehouseId.Value)
            && (l.Usage == LocationUsage.Internal || l.Usage == LocationUsage.Transit));
        var totals = await (
            from b in db.StockBalances.AsNoTracking()
            join l in locations on b.LocationId equals l.Id
            group b.Quantity by new { WarehouseId = l.WarehouseId!.Value, b.ItemId } into g
            select new { g.Key.WarehouseId, g.Key.ItemId, Quantity = g.Sum() }).ToListAsync(ct);
        var lots = await (
            from b in db.LotBalances.AsNoTracking()
            join l in locations on b.LocationId equals l.Id
            join lot in db.Lots.AsNoTracking() on b.LotId equals lot.Id
            group new { b.Quantity, lot.ExpiryDate } by new { WarehouseId = l.WarehouseId!.Value, b.ItemId, lot.Number } into g
            select new { g.Key.WarehouseId, g.Key.ItemId, g.Key.Number, Quantity = g.Sum(x => x.Quantity), Expiry = g.Max(x => x.ExpiryDate) })
            .ToListAsync(ct);

        var totalByKey = totals.ToDictionary(t => (t.WarehouseId, t.ItemId), t => t.Quantity);
        var lotsByKey = lots.ToLookup(l => (l.WarehouseId, l.ItemId));
        return totalByKey.Keys.Union(lotsByKey.Select(g => g.Key))
            .SelectMany(key => SyncLotKey.Split(totalByKey.GetValueOrDefault(key), lotsByKey[key].Select(l => (l.Number, l.Quantity)))
                .Select(part => new Balance(key.WarehouseId, key.ItemId, part.LotKey, part.Quantity,
                    lotsByKey[key].FirstOrDefault(l => l.Number == part.LotKey)?.Expiry)))
            .ToList();
    }

    private async Task<List<PilotUnmappedItem>> UnmappedAsync(Guid companyId, Guid homeId, List<PilotStockLeftLine> left, CancellationToken ct)
    {
        var items = left.GroupBy(l => l.ItemId).Select(g => g.First()).OrderBy(l => l.ItemCode).ToList();
        if (items.Count == 0) return [];
        var ids = items.Select(i => i.ItemId).ToList();
        var fed = (await db.SyncMasterChanges.AsNoTracking()
            .Where(m => m.CompanyId == companyId && m.EntityType == MasterChangeCapture.Item && ids.Contains(m.EntityId))
            .Select(m => m.EntityId).Distinct().ToListAsync(ct)).ToHashSet();
        var reported = (await db.SyncDiscrepancies.AsNoTracking()
            .Where(d => d.CompanyId == companyId && d.HomeId == homeId && d.Kind == DiscrepancyKind.UnmappedItem && d.AcknowledgedAt == null
                && d.ItemId != null && ids.Contains(d.ItemId.Value))
            .Select(d => d.ItemId!.Value).Distinct().ToListAsync(ct)).ToHashSet();
        return items
            .Where(i => reported.Contains(i.ItemId) || !fed.Contains(i.ItemId))
            .Select(i => new PilotUnmappedItem(i.ItemId, i.ItemCode, i.ItemName, reported.Contains(i.ItemId) ? ReportedByHome : NotInMasterFeed))
            .ToList();
    }

    private async Task<List<PilotRegisterCoupons>> CouponsAsync(Guid companyId, List<Guid> ids, CancellationToken ct)
    {
        var stores = await db.PosStores.AsNoTracking()
            .Where(s => s.CompanyId == companyId && ids.Contains(s.WarehouseId))
            .Select(s => new { s.Id, s.WarehouseId })
            .ToDictionaryAsync(s => s.Id, s => s.WarehouseId, ct);
        var storeIds = stores.Keys.ToList();
        var registers = await db.PosRegisters.AsNoTracking()
            .Where(r => r.CompanyId == companyId && storeIds.Contains(r.StoreId))
            .Select(r => new { r.Id, r.Code, r.Name, r.StoreId })
            .ToListAsync(ct);
        var registerIds = registers.Select(r => r.Id).ToList();
        var stats = await db.FiscalDocuments.AsNoTracking()
            .Where(d => d.CompanyId == companyId && registerIds.Contains(d.RegisterId))
            .GroupBy(d => d.RegisterId)
            .Select(g => new
            {
                RegisterId = g.Key,
                Count = g.Count(),
                Unsent = g.Count(d => d.AtkStatus == AtkStatus.Pending),
                Rejected = g.Count(d => d.AtkStatus == AtkStatus.Rejected),
                Last = g.Max(d => (long?)d.CouponId),
            })
            .ToDictionaryAsync(s => s.RegisterId, ct);
        return registers
            .OrderBy(r => r.Code, StringComparer.Ordinal).ThenBy(r => r.Id)
            .Select(r =>
            {
                var s = stats.GetValueOrDefault(r.Id);
                return new PilotRegisterCoupons(r.Id, r.Code, r.Name, stores[r.StoreId], s?.Count ?? 0, s?.Unsent ?? 0, s?.Rejected ?? 0, s?.Last);
            })
            .ToList();
    }
}
