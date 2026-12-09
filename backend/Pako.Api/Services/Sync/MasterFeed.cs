using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Domain.Sync;
using Pako.Infrastructure;
using Pako.Infrastructure.Sync;

namespace Pako.Api.Services.Sync;

public sealed class MasterFeed(PakoDbContext db)
{
    public const int PageSize = 500;

    private sealed class ChangeRow
    {
        public long Id { get; set; }
        public string EntityType { get; set; } = string.Empty;
        public Guid EntityId { get; set; }
        public long Xid { get; set; }
    }

    public async Task<MasterDataResponse> ReadAsync(Guid companyId, Guid homeId, long cursor, CancellationToken ct = default)
    {
        var from = Math.Max(cursor, 0);
        var rows = await db.Database.SqlQuery<ChangeRow>($"""
            WITH h AS (SELECT pg_snapshot_xmin(pg_current_snapshot()) AS x),
            c AS (
                SELECT m."Id", m."EntityType", m."EntityId", m."Xid"
                FROM sync_master_changes m, h
                WHERE m."CompanyId" = {companyId} AND m."Xid" > ({from}::text)::xid8 AND m."Xid" < h.x),
            b AS (SELECT c."Xid" FROM c ORDER BY c."Xid", c."Id" OFFSET {PageSize - 1} LIMIT 1)
            SELECT c."Id", c."EntityType", c."EntityId", (c."Xid"::text)::bigint AS "Xid"
            FROM c
            WHERE NOT EXISTS (SELECT 1 FROM b) OR c."Xid" <= (SELECT b."Xid" FROM b)
            """).ToListAsync(ct);

        var next = rows.Count == 0 ? from : rows.Max(r => r.Xid);
        var hasMore = await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM sync_master_changes m
                WHERE m."CompanyId" = {companyId} AND m."Xid" > ({next}::text)::xid8 AND m."Xid" < pg_snapshot_xmin(pg_current_snapshot())) AS "Value"
            """).SingleAsync(ct);

        var latest = rows.GroupBy(r => (r.EntityType, r.EntityId)).ToDictionary(g => g.Key, g => g.Max(r => r.Id));
        Dictionary<Guid, long> Versions(string type) => latest.Where(l => l.Key.EntityType == type).ToDictionary(l => l.Key.EntityId, l => l.Value);

        return new MasterDataResponse(
            next,
            await ItemsAsync(companyId, Versions(MasterChangeCapture.Item), ct),
            await PriceListsAsync(companyId, Versions(MasterChangeCapture.PriceList), ct),
            await TaxesAsync(companyId, Versions(MasterChangeCapture.Tax), ct),
            await WarehousesAsync(companyId, Versions(MasterChangeCapture.Warehouse), ct),
            await InboxAsync(companyId, homeId, ct),
            hasMore);
    }

    private async Task<List<MasterItemDto>> ItemsAsync(Guid companyId, Dictionary<Guid, long> versions, CancellationToken ct)
    {
        if (versions.Count == 0) return [];
        var ids = versions.Keys.ToList();
        var items = await db.Items.AsNoTracking().Where(i => i.CompanyId == companyId && ids.Contains(i.Id)).ToListAsync(ct);
        var accountIds = items.SelectMany(i => new[] { i.DefaultRevenueAccountId, i.DefaultExpenseAccountId, i.DefaultInventoryAccountId })
            .OfType<Guid>().Distinct().ToList();
        var accounts = await db.Accounts.AsNoTracking().Where(a => accountIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Code, ct);
        var taxIds = items.Select(i => i.DefaultTaxDefinitionId).OfType<Guid>().Distinct().ToList();
        var taxes = await db.TaxDefinitions.AsNoTracking().Where(t => taxIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Code, ct);
        string? Code(Dictionary<Guid, string> map, Guid? id) => id is { } v && map.TryGetValue(v, out var code) ? code : null;
        string? TaxCode(Guid? id) => id is { } v && taxes.TryGetValue(v, out var code) ? code : null;

        return items.Select(i => new MasterItemDto(
                i.Id, i.Code, i.Name, i.Unit, i.Type.ToString(), i.TrackInventory, i.TrackLots,
                Code(accounts, i.DefaultRevenueAccountId), Code(accounts, i.DefaultExpenseAccountId), Code(accounts, i.DefaultInventoryAccountId),
                TaxCode(i.DefaultTaxDefinitionId), i.DefaultUnitPrice, i.IsActive, versions[i.Id]))
            .OrderBy(i => i.Version).ToList();
    }

    private async Task<List<MasterPriceListDto>> PriceListsAsync(Guid companyId, Dictionary<Guid, long> versions, CancellationToken ct)
    {
        if (versions.Count == 0) return [];
        var ids = versions.Keys.ToList();
        var lists = await db.PriceLists.AsNoTracking().Where(p => p.CompanyId == companyId && ids.Contains(p.Id)).ToListAsync(ct);
        var prices = await db.PriceListPrices.AsNoTracking().Where(p => ids.Contains(p.PriceListId)).ToListAsync(ct);
        var lines = prices
            .GroupBy(p => (p.PriceListId, p.ItemId, p.MinQuantity, p.ValidFrom))
            .Select(g => g.OrderByDescending(p => p.CreatedAt).First())
            .GroupBy(p => p.PriceListId)
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p.ItemId).ThenBy(p => p.MinQuantity).ThenBy(p => p.ValidFrom)
                .Select(p => new MasterPriceListLineDto(p.ItemId, p.Price, p.MinQuantity, p.ValidFrom)).ToList());

        return lists.Select(p => new MasterPriceListDto(p.Id, p.Name, p.WarehouseId, p.IsCustomerList, p.IsActive, versions[p.Id],
                lines.GetValueOrDefault(p.Id) ?? new List<MasterPriceListLineDto>()))
            .OrderBy(p => p.Version).ToList();
    }

    private async Task<List<MasterTaxDto>> TaxesAsync(Guid companyId, Dictionary<Guid, long> versions, CancellationToken ct)
    {
        if (versions.Count == 0) return [];
        var ids = versions.Keys.ToList();
        var taxes = await db.TaxDefinitions.AsNoTracking().Where(t => t.CompanyId == companyId && ids.Contains(t.Id) && t.Code != null).ToListAsync(ct);
        return taxes.Select(t => new MasterTaxDto(t.Code!, t.Name, t.Rate, t.Type.ToString(), t.IsActive, versions[t.Id]))
            .OrderBy(t => t.Version).ToList();
    }

    private async Task<List<MasterWarehouseDto>> WarehousesAsync(Guid companyId, Dictionary<Guid, long> versions, CancellationToken ct)
    {
        if (versions.Count == 0) return [];
        var ids = versions.Keys.ToList();
        var warehouses = await db.Warehouses.AsNoTracking().Where(w => w.CompanyId == companyId && ids.Contains(w.Id)).ToListAsync(ct);
        var homes = await db.WarehouseHomes.AsNoTracking().Where(h => ids.Contains(h.WarehouseId)).ToDictionaryAsync(h => h.WarehouseId, h => h.HomeId, ct);
        return warehouses.Select(w => new MasterWarehouseDto(w.Id, w.Code, w.Name, w.IsActive,
                homes.TryGetValue(w.Id, out var home) ? home : null, versions[w.Id]))
            .OrderBy(w => w.Version).ToList();
    }

    private async Task<List<HomeTransferDto>> InboxAsync(Guid companyId, Guid homeId, CancellationToken ct)
    {
        var transfers = await db.HomeTransfers.AsNoTracking().Include(t => t.Lines)
            .Where(t => t.CompanyId == companyId
                && ((t.SourceHomeId == homeId && (t.State == HomeTransferState.Requested || t.State == HomeTransferState.Approved))
                    || (t.DestinationHomeId == homeId && t.State == HomeTransferState.Shipped)))
            .OrderBy(t => t.RequestedAt).ThenBy(t => t.Id)
            .ToListAsync(ct);
        return transfers.Select(t => new HomeTransferDto(t.Id, t.SourceWarehouseId, t.DestinationWarehouseId, t.SourceHomeId, t.DestinationHomeId,
                t.State.ToString(), t.RequestedAt, t.Note,
                t.Lines.Select(l => new HomeTransferLineDto(l.ItemId, l.LotNumber, l.Quantity)).ToList()))
            .ToList();
    }
}
