using Microsoft.EntityFrameworkCore;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Api.Services.Sync;

public static class HomeBalances
{
    public static async Task<List<CheckpointRow>> ReadAsync(PakoDbContext db, Guid homeId)
    {
        var homed = db.WarehouseHomes.Where(h => h.HomeId == homeId).Select(h => h.WarehouseId);
        var stock = db.StockLocations.Where(l => l.WarehouseId != null && homed.Contains(l.WarehouseId.Value)
            && (l.Usage == LocationUsage.Internal || l.Usage == LocationUsage.Transit));

        var totals = await (
            from b in db.StockBalances.AsNoTracking()
            join l in stock on b.LocationId equals l.Id
            group b.Quantity by new { WarehouseId = l.WarehouseId!.Value, b.ItemId } into g
            select new { g.Key.WarehouseId, g.Key.ItemId, Quantity = g.Sum() }).ToListAsync();
        var lots = await (
            from b in db.LotBalances.AsNoTracking()
            join l in stock on b.LocationId equals l.Id
            join lot in db.Lots.AsNoTracking() on b.LotId equals lot.Id
            group b.Quantity by new { WarehouseId = l.WarehouseId!.Value, b.ItemId, lot.Number } into g
            select new { g.Key.WarehouseId, g.Key.ItemId, g.Key.Number, Quantity = g.Sum() }).ToListAsync();

        var totalByKey = totals.ToDictionary(t => (t.WarehouseId, t.ItemId), t => t.Quantity);
        var lotsByKey = lots.ToLookup(l => (l.WarehouseId, l.ItemId), l => (l.Number, l.Quantity));
        return totalByKey.Keys.Union(lotsByKey.Select(g => g.Key))
            .SelectMany(key => SyncLotKey.Split(totalByKey.GetValueOrDefault(key), lotsByKey[key])
                .Select(part => new CheckpointRow(key.WarehouseId, key.ItemId, part.LotKey, part.Quantity)))
            .OrderBy(b => b.WarehouseId).ThenBy(b => b.ItemId).ThenBy(b => b.LotNumber, StringComparer.Ordinal)
            .ToList();
    }
}
