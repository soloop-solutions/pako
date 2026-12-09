using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pako.Domain.Inventory;
using Pako.Domain.Pos;
using Pako.Domain.Sync;

namespace Pako.Infrastructure.Sync;

public static class SyncCapture
{
    private const int Version = 1;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly string[] CouponStatusFields =
    [
        nameof(FiscalDocument.AtkStatus), nameof(FiscalDocument.AtkTransactionNo), nameof(FiscalDocument.AtkError), nameof(FiscalDocument.SentAt),
    ];

    private interface IRunner
    {
        Task<List<T>> List<T>(IQueryable<T> query);
    }

    private sealed class SyncRunner : IRunner
    {
        public Task<List<T>> List<T>(IQueryable<T> query) => Task.FromResult(query.ToList());
    }

    private sealed class AsyncRunner(CancellationToken cancellationToken) : IRunner
    {
        public Task<List<T>> List<T>(IQueryable<T> query) => query.ToListAsync(cancellationToken);
    }

    private sealed record Location(Guid? WarehouseId, bool IsStock);

    private sealed class Pending
    {
        public List<StockMove> Moves { get; } = new();
        public List<StockMoveLot> MoveLots { get; } = new();
        public Dictionary<Guid, string> LotNumbers { get; } = new();
        public Dictionary<Guid, Location> Locations { get; } = new();
        public List<FiscalDocument> Issued { get; } = new();
        public List<FiscalDocument> StatusChanged { get; } = new();
        public Dictionary<Guid, PosRegister> Registers { get; } = new();
        public Dictionary<Guid, Store> Stores { get; } = new();
    }

    public static List<SyncOutboxRow> Capture(PakoDbContext db, ISyncSide side) =>
        CaptureAsync(db, side, new SyncRunner()).GetAwaiter().GetResult();

    public static Task<List<SyncOutboxRow>> CaptureAsync(PakoDbContext db, ISyncSide side, CancellationToken cancellationToken) =>
        CaptureAsync(db, side, new AsyncRunner(cancellationToken));

    public static void Discard(PakoDbContext db, List<SyncOutboxRow> rows)
    {
        foreach (var row in rows)
        {
            var entry = db.Entry(row);
            if (entry.State == EntityState.Added) entry.State = EntityState.Detached;
        }
    }

    private static async Task<List<SyncOutboxRow>> CaptureAsync(PakoDbContext db, ISyncSide side, IRunner runner)
    {
        if (side is not HomeSyncSide home) return [];
        var tracker = db.ChangeTracker;
        var autoDetect = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            var pending = Collect(db, home);
            var rows = new List<SyncOutboxRow>();
            if (pending.Moves.Count > 0) rows.AddRange(await StockRowsAsync(db, home.HomeId, pending, runner));
            if (pending.Issued.Count > 0 || pending.StatusChanged.Count > 0) rows.AddRange(await CouponRowsAsync(db, pending, runner));
            db.SyncOutbox.AddRange(rows);
            return rows;
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = autoDetect;
        }
    }

    private static Pending Collect(PakoDbContext db, HomeSyncSide home)
    {
        var pending = new Pending();
        foreach (var entry in db.ChangeTracker.Entries())
        {
            switch (entry.Entity)
            {
                case StockMove move when entry.State == EntityState.Added && home.Covers(move.CompanyId)
                    && move.Kind != StockMoveKind.Revaluation && move.Quantity != 0:
                    pending.Moves.Add(move);
                    break;
                case StockMoveLot moveLot when entry.State == EntityState.Added:
                    pending.MoveLots.Add(moveLot);
                    break;
                case Lot lot:
                    pending.LotNumbers[lot.Id] = lot.Number;
                    break;
                case StockLocation location:
                    pending.Locations[location.Id] = new Location(location.WarehouseId, location.IsStock);
                    break;
                case PosRegister register:
                    pending.Registers[register.Id] = register;
                    break;
                case Store store:
                    pending.Stores[store.Id] = store;
                    break;
                case FiscalDocument document when entry.State == EntityState.Added && home.Covers(document.CompanyId):
                    pending.Issued.Add(document);
                    break;
                case FiscalDocument document when entry.State == EntityState.Modified && home.Covers(document.CompanyId)
                    && CouponStatusFields.Any(f => entry.Property(f).IsModified):
                    pending.StatusChanged.Add(document);
                    break;
            }
        }
        return pending;
    }

    private static async Task<List<SyncOutboxRow>> StockRowsAsync(PakoDbContext db, Guid homeId, Pending pending, IRunner runner)
    {
        var locationIds = pending.Moves.SelectMany(m => new[] { m.FromLocationId, m.ToLocationId })
            .Where(id => !pending.Locations.ContainsKey(id)).Distinct().ToList();
        if (locationIds.Count > 0)
        {
            var loaded = await runner.List(db.StockLocations.AsNoTracking().Where(l => locationIds.Contains(l.Id))
                .Select(l => new { l.Id, l.WarehouseId, l.Usage }));
            foreach (var l in loaded)
            {
                pending.Locations[l.Id] = new Location(l.WarehouseId, l.Usage is LocationUsage.Internal or LocationUsage.Transit);
            }
        }

        var warehouseIds = pending.Locations.Values.Where(l => l.IsStock && l.WarehouseId is not null)
            .Select(l => l.WarehouseId!.Value).Distinct().ToList();
        if (warehouseIds.Count == 0) return [];
        var homed = (await runner.List(db.WarehouseHomes.AsNoTracking()
            .Where(h => h.HomeId == homeId && warehouseIds.Contains(h.WarehouseId)).Select(h => h.WarehouseId))).ToHashSet();
        if (homed.Count == 0) return [];

        var moveIds = pending.Moves.Select(m => m.Id).ToHashSet();
        var moveLots = pending.MoveLots.Where(l => moveIds.Contains(l.StockMoveId)).ToList();
        var lotIds = moveLots.Select(l => l.LotId).Where(id => !pending.LotNumbers.ContainsKey(id)).Distinct().ToList();
        if (lotIds.Count > 0)
        {
            foreach (var lot in await runner.List(db.Lots.AsNoTracking().Where(l => lotIds.Contains(l.Id)).Select(l => new { l.Id, l.Number })))
            {
                pending.LotNumbers[lot.Id] = lot.Number;
            }
        }
        var lotsByMove = moveLots.ToLookup(l => l.StockMoveId, l => (pending.LotNumbers[l.LotId], l.Quantity));

        var rows = new List<SyncOutboxRow>();
        foreach (var group in pending.Moves.GroupBy(m => (m.SourceType, m.SourceId)))
        {
            var lines = group.OrderBy(m => m.Id)
                .SelectMany(m => Lines(m, SyncLotKey.Split(m.Quantity, lotsByMove[m.Id]), pending.Locations, homed))
                .GroupBy(l => (l.MoveId, l.WarehouseId, l.LotNumber))
                .Select(g => g.First() with { QuantityDelta = g.Sum(l => l.QuantityDelta) })
                .Where(l => l.QuantityDelta != 0)
                .ToList();
            if (lines.Count == 0) continue;
            var first = group.First();
            rows.Add(Row(first.CompanyId, SyncEventKind.StockPosted,
                new StockPostedPayload(Version, first.SourceType.ToString(), first.SourceId, first.Reference, first.Date, lines)));
        }
        return rows;
    }

    private static IEnumerable<MoveLine> Lines(StockMove move, IReadOnlyList<(string LotKey, decimal Quantity)> split,
        Dictionary<Guid, Location> locations, HashSet<Guid> homed)
    {
        foreach (var (locationId, sign) in new[] { (move.FromLocationId, -1m), (move.ToLocationId, 1m) })
        {
            if (!locations.TryGetValue(locationId, out var location) || !location.IsStock) continue;
            if (location.WarehouseId is not { } warehouseId || !homed.Contains(warehouseId)) continue;
            foreach (var (lotKey, quantity) in split)
            {
                yield return new MoveLine(move.Id, move.ItemId, warehouseId, lotKey, sign * quantity, move.Kind.ToString());
            }
        }
    }

    private static async Task<List<SyncOutboxRow>> CouponRowsAsync(PakoDbContext db, Pending pending, IRunner runner)
    {
        var rows = new List<SyncOutboxRow>();
        if (pending.Issued.Count > 0)
        {
            var registers = pending.Registers.Values
                .Where(r => pending.Stores.ContainsKey(r.StoreId))
                .ToDictionary(r => r.Id, r => (PosNumber: r.FiscalPosNumber, BranchNumber: pending.Stores[r.StoreId].FiscalBranchNumber));
            var registerIds = pending.Issued.Select(d => d.RegisterId).Where(id => !registers.ContainsKey(id)).Distinct().ToList();
            if (registerIds.Count > 0)
            {
                var loaded = await runner.List(
                    from register in db.PosRegisters.AsNoTracking()
                    join store in db.PosStores.AsNoTracking() on register.StoreId equals store.Id
                    where registerIds.Contains(register.Id)
                    select new { register.Id, register.FiscalPosNumber, store.FiscalBranchNumber });
                foreach (var r in loaded) registers[r.Id] = (r.FiscalPosNumber, r.FiscalBranchNumber);
            }
            foreach (var d in pending.Issued)
            {
                if (!registers.TryGetValue(d.RegisterId, out var register))
                {
                    throw new InvalidOperationException($"Fiscal document {d.Id} names register {d.RegisterId}, which is neither saved nor being saved with its store.");
                }
                rows.Add(Row(d.CompanyId, SyncEventKind.CouponIssued, new CouponIssuedPayload(Version, d.RegisterId, register.BranchNumber,
                    register.PosNumber, d.CouponId, d.DailyNumber, d.Type.ToString(), d.ReferenceCouponId, d.VerificationNo, Utc(d.IssuedAt),
                    d.PosCouponDetails, d.Signature, d.QrCode, d.AtkStatus.ToString())));
                if (d.AtkTransactionNo is not null || d.AtkError is not null || d.SentAt is not null) rows.Add(StatusRow(d));
            }
        }
        rows.AddRange(pending.StatusChanged.Select(StatusRow));
        return rows;
    }

    private static SyncOutboxRow StatusRow(FiscalDocument d) =>
        Row(d.CompanyId, SyncEventKind.CouponStatus, new CouponStatusPayload(Version, d.RegisterId, d.CouponId, d.AtkStatus.ToString(),
            d.AtkTransactionNo, d.AtkError, d.SentAt is { } sent ? Utc(sent) : null));

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static SyncOutboxRow Row<T>(Guid companyId, SyncEventKind kind, T payload) => new()
    {
        EventId = Guid.CreateVersion7(),
        CompanyId = companyId,
        Kind = kind,
        Payload = JsonSerializer.Serialize(payload, Json),
        CreatedAt = DateTimeOffset.UtcNow,
    };
}
