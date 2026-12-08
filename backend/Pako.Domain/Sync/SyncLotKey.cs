namespace Pako.Domain.Sync;

public static class SyncLotKey
{
    public const string None = "";

    public static string Of(string? lotNumber) => lotNumber ?? None;

    public static IReadOnlyList<(string LotKey, decimal Quantity)> Split(decimal total, IEnumerable<(string LotNumber, decimal Quantity)> lots)
    {
        var parts = lots
            .GroupBy(l => Of(l.LotNumber))
            .Select(g => (LotKey: g.Key, Quantity: g.Sum(l => l.Quantity)))
            .ToList();
        var remainder = total - parts.Sum(p => p.Quantity);
        return parts.Append((LotKey: None, Quantity: remainder))
            .GroupBy(p => p.LotKey)
            .Select(g => (LotKey: g.Key, Quantity: g.Sum(p => p.Quantity)))
            .Where(p => p.Quantity != 0)
            .ToList();
    }
}
