using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Api.Services.Sync;

public sealed record NetworkStockExportRow(NetworkStockRow Row, string WarehouseName, string? HomeName);

public sealed class NetworkStockService(PakoDbContext db)
{
    private sealed record Line(Guid WarehouseId, string WarehouseCode, string WarehouseName, Guid ItemId, int ItemCode, string ItemName, decimal Quantity, Guid? HomeId);

    public Task<bool> WarehouseExistsAsync(Guid companyId, Guid warehouseId, CancellationToken ct) =>
        db.Warehouses.AsNoTracking().AnyAsync(w => w.CompanyId == companyId && w.Id == warehouseId, ct);

    public async Task<(List<NetworkStockRow> Items, int Total)> PageAsync(
        Guid companyId, Guid? warehouseId, string? search, bool negativeOnly, int page, int pageSize, CancellationToken ct)
    {
        var rows = await RowsAsync(companyId, warehouseId, search, negativeOnly, ct);
        var items = rows.Skip((page - 1) * pageSize).Take(pageSize).Select(r => r.Row).ToList();
        return (items, rows.Count);
    }

    public async Task<List<NetworkStockExportRow>> ExportAsync(Guid companyId, Guid? warehouseId, string? search, bool negativeOnly, CancellationToken ct)
    {
        var rows = await RowsAsync(companyId, warehouseId, search, negativeOnly, ct);
        var homeIds = rows.Where(r => r.Row.HomeId != null).Select(r => r.Row.HomeId!.Value).Distinct().ToList();
        var names = await db.SyncHomes.AsNoTracking().Where(h => h.CompanyId == companyId && homeIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, h => h.Name, ct);
        return rows.Select(r => r with { HomeName = r.Row.HomeId is { } h ? names.GetValueOrDefault(h) : null }).ToList();
    }

    private async Task<List<NetworkStockExportRow>> RowsAsync(Guid companyId, Guid? warehouseId, string? search, bool negativeOnly, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var homeTimes = await db.SyncHomes.AsNoTracking().Where(h => h.CompanyId == companyId).ToDictionaryAsync(h => h.Id, h => h.LastAppliedAt, ct);

        var cloud = from b in db.StockBalances.AsNoTracking()
                    join l in db.StockLocations.AsNoTracking() on b.LocationId equals l.Id
                    join w in db.Warehouses.AsNoTracking() on l.WarehouseId equals w.Id
                    join i in db.Items.AsNoTracking() on b.ItemId equals i.Id
                    where b.CompanyId == companyId && l.CompanyId == companyId && l.Usage == LocationUsage.Internal && w.CompanyId == companyId
                        && !db.WarehouseHomes.Any(h => h.WarehouseId == w.Id)
                    select new Line(w.Id, w.Code, w.Name, i.Id, i.Code, i.Name, b.Quantity, null);

        var mirror = from m in db.MirrorStockBalances.AsNoTracking()
                     join h in db.WarehouseHomes.AsNoTracking() on m.WarehouseId equals h.WarehouseId
                     join w in db.Warehouses.AsNoTracking() on m.WarehouseId equals w.Id
                     join i in db.Items.AsNoTracking() on m.ItemId equals i.Id
                     where m.CompanyId == companyId && h.CompanyId == companyId && h.HomeId == m.HomeId && w.CompanyId == companyId
                     select new Line(w.Id, w.Code, w.Name, i.Id, i.Code, i.Name, m.Quantity, m.HomeId);

        var lines = await cloud.ToListAsync(ct);
        lines.AddRange(await mirror.ToListAsync(ct));

        var grouped = lines
            .GroupBy(l => (l.WarehouseId, l.ItemId))
            .Select(g => g.First() with { Quantity = g.Sum(x => x.Quantity) })
            .ToDictionary(l => (l.WarehouseId, l.ItemId));

        var shipped = await (from t in db.HomeTransfers.AsNoTracking()
                             from l in t.Lines
                             where t.CompanyId == companyId && t.State == HomeTransferState.Shipped
                             group l by new { t.SourceWarehouseId, l.ItemId } into g
                             select new { g.Key.SourceWarehouseId, g.Key.ItemId, Open = g.Sum(x => x.ShippedQuantity - x.ReceivedQuantity) })
            .ToListAsync(ct);
        var inTransit = shipped.Where(s => s.Open > 0).ToDictionary(s => (s.SourceWarehouseId, s.ItemId), s => s.Open);

        var missing = inTransit.Keys.Where(k => !grouped.ContainsKey(k)).ToList();
        if (missing.Count > 0)
        {
            var warehouseIds = missing.Select(k => k.SourceWarehouseId).Distinct().ToList();
            var itemIds = missing.Select(k => k.ItemId).Distinct().ToList();
            var warehouses = await db.Warehouses.AsNoTracking().Where(w => w.CompanyId == companyId && warehouseIds.Contains(w.Id)).ToDictionaryAsync(w => w.Id, ct);
            var items = await db.Items.AsNoTracking().Where(i => i.CompanyId == companyId && itemIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);
            var homes = await db.WarehouseHomes.AsNoTracking().Where(h => h.CompanyId == companyId && warehouseIds.Contains(h.WarehouseId)).ToDictionaryAsync(h => h.WarehouseId, h => h.HomeId, ct);
            foreach (var (w, i) in missing)
            {
                if (!warehouses.TryGetValue(w, out var warehouse) || !items.TryGetValue(i, out var item)) continue;
                grouped[(w, i)] = new Line(w, warehouse.Code, warehouse.Name, i, item.Code, item.Name, 0m, homes.TryGetValue(w, out var home) ? home : null);
            }
        }

        IEnumerable<Line> filtered = grouped.Values;
        if (warehouseId is { } wid) filtered = filtered.Where(l => l.WarehouseId == wid);
        if (search is { } s && !string.IsNullOrWhiteSpace(s))
        {
            var needle = s.Trim();
            filtered = filtered.Where(l => Contains(l.ItemName, needle) || Contains(l.ItemCode.ToString(), needle)
                || Contains(l.WarehouseName, needle) || Contains(l.WarehouseCode, needle));
        }
        if (negativeOnly) filtered = filtered.Where(l => l.Quantity < 0);

        return filtered
            .OrderBy(l => l.WarehouseCode, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.ItemCode).ThenBy(l => l.WarehouseId).ThenBy(l => l.ItemId)
            .Select(l => new NetworkStockExportRow(
                new NetworkStockRow(l.WarehouseId, l.ItemId, l.ItemCode.ToString(), l.ItemName, l.Quantity,
                    inTransit.GetValueOrDefault((l.WarehouseId, l.ItemId)), l.HomeId,
                    l.HomeId is { } h ? homeTimes.GetValueOrDefault(h) : now),
                l.WarehouseName, null))
            .ToList();
    }

    private static bool Contains(string value, string needle) => value.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
