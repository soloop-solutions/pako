using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Api.Services.Sync;

public sealed record Translation(IReadOnlyList<SyncEventDto> Events, string? Blocked);

public sealed class IdTranslator(PakoDbContext db)
{
    public const string ItemEntity = "Item";
    public const string WarehouseEntity = "Warehouse";
    public const string UnmappedItem = "UnmappedItem:";
    public const string UnmappedWarehouse = "UnmappedWarehouse:";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<Translation> TranslateAsync(IReadOnlyList<SyncOutboxRow> rows, CancellationToken ct)
    {
        var parsed = rows.Select(Parse).ToList();
        var items = parsed.SelectMany(p => p.Items).Distinct().ToList();
        var warehouses = parsed.SelectMany(p => p.Warehouses).Distinct().ToList();
        var itemMap = await MapAsync(ItemEntity, items, ct);
        var warehouseMap = await MapAsync(WarehouseEntity, warehouses, ct);

        var events = new List<SyncEventDto>();
        foreach (var (row, p) in rows.Zip(parsed))
        {
            var missingItem = p.Items.FirstOrDefault(id => !itemMap.ContainsKey(id));
            if (missingItem != Guid.Empty) return new Translation(events, UnmappedItem + await ItemCodeAsync(missingItem, ct));
            var missingWarehouse = p.Warehouses.FirstOrDefault(id => !warehouseMap.ContainsKey(id));
            if (missingWarehouse != Guid.Empty) return new Translation(events, UnmappedWarehouse + await WarehouseCodeAsync(missingWarehouse, ct));

            var payload = p.Payload switch
            {
                StockPostedPayload s => JsonSerializer.SerializeToElement(s with
                {
                    Lines = s.Lines.Select(l => l with { ItemId = itemMap[l.ItemId], WarehouseId = warehouseMap[l.WarehouseId] }).ToList()
                }, Json),
                RebasePayload r => JsonSerializer.SerializeToElement(r with
                {
                    Balances = r.Balances.Select(b => b with { ItemId = itemMap[b.ItemId], WarehouseId = warehouseMap[b.WarehouseId] }).ToList()
                }, Json),
                CheckpointPayload c => JsonSerializer.SerializeToElement(c with
                {
                    Rows = c.Rows.Select(b => b with { ItemId = itemMap[b.ItemId], WarehouseId = warehouseMap[b.WarehouseId] }).ToList()
                }, Json),
                TransferEventPayload t => JsonSerializer.SerializeToElement(t with
                {
                    Lines = t.Lines.Select(l => l with { ItemId = itemMap[l.ItemId] }).ToList()
                }, Json),
                _ => JsonDocument.Parse(row.Payload).RootElement.Clone(),
            };
            events.Add(new SyncEventDto(row.EventId, row.Seq!.Value, row.Kind.ToString(), row.CreatedAt, payload));
        }
        return new Translation(events, null);
    }

    private sealed record Parsed(object? Payload, IReadOnlyList<Guid> Items, IReadOnlyList<Guid> Warehouses);

    private static Parsed Parse(SyncOutboxRow row)
    {
        switch (row.Kind)
        {
            case SyncEventKind.StockPosted:
                var stock = JsonSerializer.Deserialize<StockPostedPayload>(row.Payload, Json)!;
                return new Parsed(stock, stock.Lines.Select(l => l.ItemId).ToList(), stock.Lines.Select(l => l.WarehouseId).ToList());
            case SyncEventKind.Rebase:
                var rebase = JsonSerializer.Deserialize<RebasePayload>(row.Payload, Json)!;
                return new Parsed(rebase, rebase.Balances.Select(b => b.ItemId).ToList(), rebase.Balances.Select(b => b.WarehouseId).ToList());
            case SyncEventKind.Checkpoint:
                var checkpoint = JsonSerializer.Deserialize<CheckpointPayload>(row.Payload, Json)!;
                return new Parsed(checkpoint, checkpoint.Rows.Select(b => b.ItemId).ToList(), checkpoint.Rows.Select(b => b.WarehouseId).ToList());
            case SyncEventKind.TransferEvent:
                var transfer = JsonSerializer.Deserialize<TransferEventPayload>(row.Payload, Json)!;
                return new Parsed(transfer, transfer.Lines.Select(l => l.ItemId).ToList(), []);
            default:
                return new Parsed(null, [], []);
        }
    }

    private async Task<Dictionary<Guid, Guid>> MapAsync(string entity, List<Guid> localIds, CancellationToken ct) =>
        localIds.Count == 0
            ? new Dictionary<Guid, Guid>()
            : await db.SyncIdMaps.AsNoTracking()
                .Where(m => m.EntityType == entity && localIds.Contains(m.LocalId))
                .ToDictionaryAsync(m => m.LocalId, m => m.CloudId, ct);

    private async Task<string> ItemCodeAsync(Guid id, CancellationToken ct) =>
        (await db.Items.AsNoTracking().Where(i => i.Id == id).Select(i => (int?)i.Code).SingleOrDefaultAsync(ct))?.ToString() ?? id.ToString();

    private async Task<string> WarehouseCodeAsync(Guid id, CancellationToken ct) =>
        await db.Warehouses.AsNoTracking().Where(w => w.Id == id).Select(w => w.Code).SingleOrDefaultAsync(ct) ?? id.ToString();
}
