namespace Pako.Domain.Sync;

public static class CheckpointComparer
{
    public sealed record Difference(Guid WarehouseId, Guid ItemId, string LotNumber, decimal HomeQuantity, decimal MirrorQuantity);

    public static IReadOnlyList<Difference> Compare(IEnumerable<CheckpointRow> homeRows, IEnumerable<CheckpointRow> mirrorRows)
    {
        var home = Totals(homeRows);
        var mirror = Totals(mirrorRows);
        return home.Keys.Union(mirror.Keys)
            .Select(k => new Difference(k.WarehouseId, k.ItemId, k.LotNumber, home.GetValueOrDefault(k), mirror.GetValueOrDefault(k)))
            .Where(d => d.HomeQuantity != d.MirrorQuantity)
            .OrderBy(d => d.WarehouseId).ThenBy(d => d.ItemId).ThenBy(d => d.LotNumber, StringComparer.Ordinal)
            .ToList();
    }

    private static Dictionary<(Guid WarehouseId, Guid ItemId, string LotNumber), decimal> Totals(IEnumerable<CheckpointRow> rows) =>
        rows.GroupBy(r => (r.WarehouseId, r.ItemId, LotNumber: SyncLotKey.Of(r.LotNumber)))
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Quantity));
}
