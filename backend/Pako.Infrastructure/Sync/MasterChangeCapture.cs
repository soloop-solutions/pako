using Microsoft.EntityFrameworkCore;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;
using Pako.Domain.Tax;

namespace Pako.Infrastructure.Sync;

public static class MasterChangeCapture
{
    public const string Item = "Item";
    public const string PriceList = "PriceList";
    public const string Tax = "Tax";
    public const string Warehouse = "Warehouse";

    public static List<SyncMasterChange> Capture(PakoDbContext db, ISyncSide side) =>
        CaptureAsync(db, side, null).GetAwaiter().GetResult();

    public static Task<List<SyncMasterChange>> CaptureAsync(PakoDbContext db, ISyncSide side, CancellationToken cancellationToken) =>
        CaptureAsync(db, side, (CancellationToken?)cancellationToken);

    public static void Discard(PakoDbContext db, List<SyncMasterChange> rows)
    {
        foreach (var row in rows)
        {
            var entry = db.Entry(row);
            if (entry.State == EntityState.Added) entry.State = EntityState.Detached;
        }
    }

    private static async Task<List<SyncMasterChange>> CaptureAsync(PakoDbContext db, ISyncSide side, CancellationToken? cancellationToken)
    {
        if (side is not CloudSyncSide) return [];
        var changed = new Dictionary<(string Type, Guid Id), Guid>();
        var priceLists = new HashSet<Guid>();
        foreach (var entry in db.ChangeTracker.Entries())
        {
            var written = entry.State is EntityState.Added or EntityState.Modified;
            switch (entry.Entity)
            {
                case Item i when written:
                    changed[(Item, i.Id)] = i.CompanyId;
                    break;
                case PriceList p when written:
                    changed[(PriceList, p.Id)] = p.CompanyId;
                    break;
                case TaxDefinition t when written:
                    changed[(Tax, t.Id)] = t.CompanyId;
                    break;
                case Warehouse w when written:
                    changed[(Warehouse, w.Id)] = w.CompanyId;
                    break;
                case WarehouseHome h when written || entry.State == EntityState.Deleted:
                    changed[(Warehouse, h.WarehouseId)] = h.CompanyId;
                    break;
                case PriceListPrice p when written || entry.State == EntityState.Deleted:
                    priceLists.Add(p.PriceListId);
                    break;
            }
        }

        priceLists.ExceptWith(changed.Keys.Where(k => k.Type == PriceList).Select(k => k.Id));
        if (priceLists.Count > 0)
        {
            var query = db.PriceLists.AsNoTracking().Where(p => priceLists.Contains(p.Id)).Select(p => new { p.Id, p.CompanyId });
            var companies = cancellationToken is { } ct ? await query.ToListAsync(ct) : query.ToList();
            foreach (var p in companies) changed[(PriceList, p.Id)] = p.CompanyId;
        }
        if (changed.Count == 0) return [];

        var now = DateTimeOffset.UtcNow;
        var rows = changed.Select(c => new SyncMasterChange { CompanyId = c.Value, EntityType = c.Key.Type, EntityId = c.Key.Id, ChangedAt = now }).ToList();
        db.SyncMasterChanges.AddRange(rows);
        return rows;
    }
}
