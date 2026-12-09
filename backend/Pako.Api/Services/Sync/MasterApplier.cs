using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;
using Pako.Domain.Tax;
using Pako.Infrastructure;
using Pako.Infrastructure.Sync;

namespace Pako.Api.Services.Sync;

public sealed record HeldMasterRow(
    string Kind,
    Guid Id,
    long Version,
    string Reason,
    MasterItemDto? Item = null,
    MasterPriceListDto? PriceList = null,
    MasterWarehouseDto? Warehouse = null);

public sealed record MasterApplyResult(bool Applied, int Held, bool HomesChanged);

public sealed class MasterApplier(PakoDbContext db, StockService stock)
{
    public const string HomesChanged = "homes-changed";
    public const string PriceListEntity = "PriceList";
    public const string MissingAccount = "MissingAccount:";
    public const string MissingTax = "MissingTax:";
    public const string CodeTaken = "CodeTaken:";
    public const string NameTaken = "NameTaken:";
    public const string SlotTaken = "SlotTaken:";
    public const string SaveFailed = "SaveFailed";
    public const string CloudPriceChangeNote = "Cloud";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Dictionary<string, Dictionary<Guid, Guid>> _maps = new();
    private readonly Dictionary<string, HashSet<Guid>> _mappedLocal = new();
    private Dictionary<string, Guid> _accounts = new();
    private Dictionary<string, Guid> _taxes = new();
    private Guid _company;

    public static List<HeldMasterRow> Held(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<HeldMasterRow>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static int HeldRows(string? json) => Held(json).Count;

    public static IReadOnlyList<string> UnmappedItemCodes(string? json) =>
        Held(json).Where(h => h.Item is not null).Select(h => h.Item!.Code.ToString(CultureInfo.InvariantCulture)).Distinct().ToList();

    public async Task<MasterApplyResult> ApplyAsync(long fromCursor, MasterDataResponse page, CancellationToken ct = default)
    {
        var homeId = await db.SyncLinks.AsNoTracking().Select(l => l.HomeId).SingleAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({SyncLockKeys.Master(homeId)}, 0))", ct);
        var link = await db.SyncLinks.AsNoTracking().SingleAsync(ct);
        if (link.MasterCursor != fromCursor) return new MasterApplyResult(false, HeldRows(link.HeldMasterItems), false);

        _company = link.LocalCompanyId;
        var homedBefore = await HomedHereAsync(link.HomeId, ct);
        await LoadAsync(ct);

        var held = Held(link.HeldMasterItems);
        var stillHeld = new List<HeldMasterRow>();

        foreach (var w in Merge(held.Select(h => h.Warehouse), page.Warehouses, w => w.Id, w => w.Version))
        {
            await GuardedAsync(() => WarehouseAsync(w), r => stillHeld.Add(new HeldMasterRow(MasterChangeCapture.Warehouse, w.Id, w.Version, r, Warehouse: w)), ct);
        }
        foreach (var t in page.Taxes.OrderBy(t => t.Version))
        {
            await GuardedAsync(() => TaxAsync(t), _ => { }, ct);
        }
        foreach (var i in Merge(held.Select(h => h.Item), page.Items, i => i.Id, i => i.Version))
        {
            await GuardedAsync(() => ItemAsync(i), r => stillHeld.Add(new HeldMasterRow(MasterChangeCapture.Item, i.Id, i.Version, r, Item: i)), ct);
        }
        foreach (var p in Merge(held.Select(h => h.PriceList), page.PriceLists, p => p.Id, p => p.Version))
        {
            await GuardedAsync(() => PriceListAsync(p), r => stillHeld.Add(new HeldMasterRow(MasterChangeCapture.PriceList, p.Id, p.Version, r, PriceList: p)), ct);
        }

        var homesChanged = !homedBefore.SetEquals(await HomedHereAsync(link.HomeId, ct));
        var heldJson = JsonSerializer.Serialize(stillHeld, Json);
        await db.SyncLinks.Where(l => l.Id == link.Id).ExecuteUpdateAsync(s => s
            .SetProperty(l => l.MasterCursor, page.Cursor)
            .SetProperty(l => l.HeldMasterItems, heldJson)
            .SetProperty(l => l.NewEpochReason, l => homesChanged && (l.NewEpochReason == null || l.NewEpochReason == "") ? HomesChanged : l.NewEpochReason), ct);
        await transaction.CommitAsync(ct);
        return new MasterApplyResult(true, stillHeld.Count, homesChanged);
    }

    private static List<T> Merge<T>(IEnumerable<T?> held, IEnumerable<T> page, Func<T, Guid> id, Func<T, long> version) where T : class =>
        held.OfType<T>().Concat(page).GroupBy(id).Select(g => g.OrderByDescending(version).First()).OrderBy(version).ToList();

    private async Task<HashSet<Guid>> HomedHereAsync(Guid homeId, CancellationToken ct) =>
        (await db.WarehouseHomes.AsNoTracking().Where(h => h.HomeId == homeId).Select(h => h.WarehouseId).ToListAsync(ct)).ToHashSet();

    private async Task LoadAsync(CancellationToken ct)
    {
        _maps.Clear();
        _mappedLocal.Clear();
        foreach (var entity in new[] { IdTranslator.ItemEntity, IdTranslator.WarehouseEntity, PriceListEntity })
        {
            var rows = await db.SyncIdMaps.AsNoTracking().Where(m => m.EntityType == entity).ToListAsync(ct);
            _maps[entity] = rows.ToDictionary(m => m.CloudId, m => m.LocalId);
            _mappedLocal[entity] = rows.Select(m => m.LocalId).ToHashSet();
        }
        _accounts = (await db.Accounts.AsNoTracking().Where(a => a.CompanyId == _company).Select(a => new { a.Code, a.Id }).ToListAsync(ct))
            .GroupBy(a => a.Code).ToDictionary(g => g.Key, g => g.First().Id);
        _taxes = (await db.TaxDefinitions.AsNoTracking().Where(t => t.CompanyId == _company && t.Code != null).Select(t => new { t.Code, t.Id }).ToListAsync(ct))
            .GroupBy(t => t.Code!).ToDictionary(g => g.Key, g => g.First().Id);
    }

    private async Task GuardedAsync(Func<Task<string?>> apply, Action<string> hold, CancellationToken ct)
    {
        try
        {
            var reason = await apply();
            await db.SaveChangesAsync(ct);
            if (reason is not null) hold(reason);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            await LoadAsync(ct);
            hold(SaveFailed);
        }
        db.ChangeTracker.Clear();
    }

    private async Task<Guid?> MatchAsync(string entity, Guid cloudId, Func<Guid, Task<bool>> existsHere, Func<Task<Guid?>> byNaturalKey)
    {
        if (_maps[entity].TryGetValue(cloudId, out var mapped)) return mapped;
        Guid? local = null;
        if (!_mappedLocal[entity].Contains(cloudId) && await existsHere(cloudId)) local = cloudId;
        else if (await byNaturalKey() is { } natural && !_mappedLocal[entity].Contains(natural)) local = natural;
        if (local is { } id) Map(entity, id, cloudId);
        return local;
    }

    private void Map(string entity, Guid localId, Guid cloudId)
    {
        db.SyncIdMaps.Add(new SyncIdMap { EntityType = entity, LocalId = localId, CloudId = cloudId, CreatedAt = DateTimeOffset.UtcNow });
        _maps[entity][cloudId] = localId;
        _mappedLocal[entity].Add(localId);
    }

    private async Task<string?> WarehouseAsync(MasterWarehouseDto dto)
    {
        var localId = await MatchAsync(IdTranslator.WarehouseEntity, dto.Id,
            id => db.Warehouses.AnyAsync(w => w.Id == id && w.CompanyId == _company),
            () => db.Warehouses.Where(w => w.CompanyId == _company && w.Code == dto.Code).Select(w => (Guid?)w.Id).FirstOrDefaultAsync());
        if (await db.Warehouses.AnyAsync(w => w.CompanyId == _company && w.Code == dto.Code && w.Id != (localId ?? Guid.Empty)))
        {
            return CodeTaken + dto.Code;
        }

        Warehouse warehouse;
        if (localId is { } id)
        {
            warehouse = await db.Warehouses.SingleAsync(w => w.Id == id);
        }
        else
        {
            var newId = await db.Warehouses.AnyAsync(w => w.Id == dto.Id) ? Guid.NewGuid() : dto.Id;
            warehouse = new Warehouse { Id = newId, CompanyId = _company };
            db.Warehouses.Add(warehouse);
            await stock.StockLocationAsync(_company, newId);
            Map(IdTranslator.WarehouseEntity, newId, dto.Id);
        }
        warehouse.Code = dto.Code;
        warehouse.Name = dto.Name;
        warehouse.IsActive = dto.IsActive;

        var home = await db.WarehouseHomes.FirstOrDefaultAsync(h => h.WarehouseId == warehouse.Id);
        if (dto.HomeId is not { } homeId)
        {
            if (home is not null) db.WarehouseHomes.Remove(home);
        }
        else if (home is null)
        {
            db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = warehouse.Id, CompanyId = _company, HomeId = homeId, AssignedAt = DateTimeOffset.UtcNow });
        }
        else if (home.HomeId != homeId)
        {
            home.HomeId = homeId;
            home.AssignedAt = DateTimeOffset.UtcNow;
        }
        return null;
    }

    private async Task<string?> TaxAsync(MasterTaxDto dto)
    {
        if (!_taxes.TryGetValue(dto.Code, out var id)) return null;
        var tax = await db.TaxDefinitions.SingleAsync(t => t.Id == id);
        tax.Name = dto.Name;
        tax.Rate = dto.Rate;
        tax.IsActive = dto.IsActive;
        if (Enum.TryParse<TaxType>(dto.Type, out var type)) tax.Type = type;
        return null;
    }

    private async Task<string?> ItemAsync(MasterItemDto dto)
    {
        var localId = await MatchAsync(IdTranslator.ItemEntity, dto.Id,
            id => db.Items.AnyAsync(i => i.Id == id && i.CompanyId == _company),
            () => db.Items.Where(i => i.CompanyId == _company && i.Code == dto.Code).Select(i => (Guid?)i.Id).FirstOrDefaultAsync());

        foreach (var code in new[] { dto.RevenueAccountCode, dto.ExpenseAccountCode, dto.InventoryAccountCode })
        {
            if (code is not null && !_accounts.ContainsKey(code)) return MissingAccount + code;
        }
        if (dto.TaxCode is not null && !_taxes.ContainsKey(dto.TaxCode)) return MissingTax + dto.TaxCode;
        if (await db.Items.AnyAsync(i => i.CompanyId == _company && i.Code == dto.Code && i.Id != (localId ?? Guid.Empty)))
        {
            return CodeTaken + dto.Code.ToString(CultureInfo.InvariantCulture);
        }

        Item item;
        if (localId is { } id)
        {
            item = await db.Items.SingleAsync(i => i.Id == id);
        }
        else
        {
            var newId = await db.Items.AnyAsync(i => i.Id == dto.Id) ? Guid.NewGuid() : dto.Id;
            item = new Item { Id = newId, CompanyId = _company };
            db.Items.Add(item);
            Map(IdTranslator.ItemEntity, newId, dto.Id);
        }
        item.Code = dto.Code;
        item.Name = dto.Name;
        item.Unit = dto.Unit;
        item.Type = Enum.TryParse<ItemType>(dto.Type, out var type) ? type : item.Type;
        item.TrackInventory = dto.TrackInventory;
        item.TrackLots = dto.TrackLots;
        item.DefaultRevenueAccountId = Account(dto.RevenueAccountCode);
        item.DefaultExpenseAccountId = Account(dto.ExpenseAccountCode);
        item.DefaultInventoryAccountId = Account(dto.InventoryAccountCode);
        item.DefaultTaxDefinitionId = dto.TaxCode is null ? null : _taxes[dto.TaxCode];
        item.DefaultUnitPrice = dto.DefaultUnitPrice;
        item.IsActive = dto.IsActive;
        return null;
    }

    private Guid? Account(string? code) => code is null ? null : _accounts[code];

    private async Task<string?> PriceListAsync(MasterPriceListDto dto)
    {
        Guid? warehouseId = null;
        if (dto.WarehouseId is { } cloudWarehouse)
        {
            if (!_maps[IdTranslator.WarehouseEntity].TryGetValue(cloudWarehouse, out var w)) return IdTranslator.UnmappedWarehouse + cloudWarehouse;
            warehouseId = w;
        }
        var itemMap = _maps[IdTranslator.ItemEntity];
        if (dto.Lines.FirstOrDefault(l => !itemMap.ContainsKey(l.ItemId)) is { } unmapped) return IdTranslator.UnmappedItem + unmapped.ItemId;

        var sameSlot = !dto.IsCustomerList;
        var localId = await MatchAsync(PriceListEntity, dto.Id,
            id => db.PriceLists.AnyAsync(p => p.Id == id && p.CompanyId == _company),
            () => db.PriceLists.Where(p => p.CompanyId == _company
                    && (p.Name == dto.Name || (sameSlot && !p.IsCustomerList && p.WarehouseId == warehouseId)))
                .OrderBy(p => p.Name == dto.Name ? 0 : 1).Select(p => (Guid?)p.Id).FirstOrDefaultAsync());
        var self = localId ?? Guid.Empty;
        if (await db.PriceLists.AnyAsync(p => p.CompanyId == _company && p.Name == dto.Name && p.Id != self)) return NameTaken + dto.Name;
        if (sameSlot && await db.PriceLists.AnyAsync(p => p.CompanyId == _company && !p.IsCustomerList && p.WarehouseId == warehouseId && p.Id != self))
        {
            return SlotTaken + (dto.WarehouseId?.ToString() ?? "company");
        }

        PriceList list;
        if (localId is { } id)
        {
            list = await db.PriceLists.SingleAsync(p => p.Id == id);
        }
        else
        {
            var newId = await db.PriceLists.AnyAsync(p => p.Id == dto.Id) ? Guid.NewGuid() : dto.Id;
            list = new PriceList { Id = newId, CompanyId = _company };
            db.PriceLists.Add(list);
            Map(PriceListEntity, newId, dto.Id);
        }
        list.Name = dto.Name;
        list.WarehouseId = warehouseId;
        list.IsCustomerList = dto.IsCustomerList;
        list.IsActive = dto.IsActive;

        var current = (await db.PriceListPrices.AsNoTracking().Where(p => p.PriceListId == list.Id).ToListAsync())
            .GroupBy(p => (p.ItemId, p.MinQuantity, p.ValidFrom))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.CreatedAt).First().Price);
        var missing = dto.Lines
            .Select(l => l with { ItemId = itemMap[l.ItemId] })
            .Where(l => !current.TryGetValue((l.ItemId, l.MinQuantity, l.ValidFrom), out var price) || price != l.Price)
            .ToList();
        if (missing.Count == 0) return null;

        var now = DateTime.UtcNow;
        var change = new PriceChange
        {
            Id = Guid.NewGuid(), CompanyId = _company, PriceListId = list.Id, State = PriceChangeState.Posted, Date = missing.Min(l => l.ValidFrom),
            Notes = CloudPriceChangeNote, PostedAt = now, CreatedAt = now,
        };
        change.Lines = missing.Select(l => new PriceChangeLine
        {
            Id = Guid.NewGuid(), PriceChangeId = change.Id, ItemId = l.ItemId, MinQuantity = l.MinQuantity, NewPrice = l.Price,
        }).ToList();
        db.PriceChanges.Add(change);
        db.PriceListPrices.AddRange(missing.Select(l => new PriceListPrice
        {
            Id = Guid.NewGuid(), PriceListId = list.Id, ItemId = l.ItemId, Price = l.Price, MinQuantity = l.MinQuantity, ValidFrom = l.ValidFrom,
            PriceChangeId = change.Id, CreatedAt = now,
        }));
        return null;
    }
}
