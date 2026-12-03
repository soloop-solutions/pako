using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Services;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Ledger;
using Pako.Domain.Tax;
using Pako.Infrastructure;
using Pako.Domain.Hr;

namespace Pako.Api.Controllers;

[ApiController]
[Route("api/companies/{companyId:guid}/items")]
[Authorize]
public class ItemsController : ControllerBase
{
    private readonly PakoDbContext _db;
    private readonly NumberSeriesService _numberSeries;
    private readonly IStringLocalizer<ErrorMessages> _localizer;

    public ItemsController(PakoDbContext db, NumberSeriesService numberSeries, IStringLocalizer<ErrorMessages> localizer)
    {
        _db = db;
        _numberSeries = numberSeries;
        _localizer = localizer;
    }

    // B7: the one paginated-list shape. ?page=1&pageSize=50&search=laptop&sort=name — sort takes
    // a field name (code|name), optionally prefixed "-" for descending (e.g. sort=-code);
    // unrecognised values fall back to the default (code, ascending).
    [HttpGet]
    [RequireCompanyAccess]
    public async Task<ActionResult<PaginatedResponse<ItemResponse>>> List(
        Guid companyId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? search = null,
        [FromQuery] string? sort = null)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var query = _db.Items.AsNoTracking()
            .Include(i => i.Barcodes)
            .Where(i => i.CompanyId == companyId);

        if (!string.IsNullOrWhiteSpace(search))
        {
            // B7 (35,000-row verify criterion): Name search goes through a trigram GIN index
            // (ix_items_name_trgm, AddItemNameTrigramIndex) rather than a sequential scan —
            // EF/Npgsql translates ILIKE '%term%' to a form the trigram index can serve. Code and
            // Barcode search stay Contains() too (both are typically short, low-cardinality-enough
            // strings that a scan across one company's own items is cheap regardless), but the
            // (CompanyId, Code) and (CompanyId, Barcode) indexes already narrow to this company
            // first before either ever has to examine the search term.
            var term = search.Trim();
            query = query.Where(i =>
                EF.Functions.ILike(i.Name, LikePattern.Contains(term), LikePattern.EscapeChar) ||
                i.Code.ToString().Contains(term) ||
                i.Barcodes.Any(b => b.Barcode.Contains(term)));
        }

        var descending = sort is not null && sort.StartsWith('-');
        var sortField = descending ? sort![1..] : sort;
        query = sortField?.ToLowerInvariant() switch
        {
            "name" => descending ? query.OrderByDescending(i => EF.Functions.Collate(i.Name, "sq-x-icu")) : query.OrderBy(i => EF.Functions.Collate(i.Name, "sq-x-icu")),
            "defaultunitprice" => descending ? query.OrderByDescending(i => i.DefaultUnitPrice) : query.OrderBy(i => i.DefaultUnitPrice),
            "unit" => descending ? query.OrderByDescending(i => i.Unit) : query.OrderBy(i => i.Unit),
            "type" => descending ? query.OrderByDescending(i => i.Type) : query.OrderBy(i => i.Type),
            _ => descending ? query.OrderByDescending(i => i.Code) : query.OrderBy(i => i.Code)
        };
        query = ((IOrderedQueryable<Item>)query).ThenBy(i => i.Id);

        var total = await query.CountAsync();
        var items = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        var itemIds = items.Select(i => i.Id).ToList();
        var costs = await _db.ItemCosts.AsNoTracking()
            .Where(c => itemIds.Contains(c.ItemId))
            .ToDictionaryAsync(c => c.ItemId, c => c.AverageCost);

        var usedOnInvoices = await _db.InvoiceLines.Where(l => l.ItemId != null && itemIds.Contains(l.ItemId.Value)).Select(l => l.ItemId!.Value).Distinct().ToListAsync();
        var usedOnBills = await _db.BillLines.Where(l => l.ItemId != null && itemIds.Contains(l.ItemId.Value)).Select(l => l.ItemId!.Value).Distinct().ToListAsync();
        var usedOnStock = await _db.StockMoves.Where(m => itemIds.Contains(m.ItemId)).Select(m => m.ItemId).Distinct().ToListAsync();
        var usedIds = new HashSet<Guid>(usedOnInvoices.Concat(usedOnBills).Concat(usedOnStock));

        return Ok(new PaginatedResponse<ItemResponse>(items.Select(i => ToResponse(i, averageCost: costs.GetValueOrDefault(i.Id), isInUse: usedIds.Contains(i.Id))).ToList(), total, page, pageSize));
    }

    [HttpGet("{itemId:guid}")]
    [RequireCompanyAccess]
    public async Task<ActionResult<ItemResponse>> Get(Guid companyId, Guid itemId)
    {
        var item = await _db.Items.AsNoTracking()
            .Include(i => i.Barcodes)
            .FirstOrDefaultAsync(i => i.Id == itemId && i.CompanyId == companyId);

        if (item == null) return NotFound();
        var cost = await _db.ItemCosts.AsNoTracking().FirstOrDefaultAsync(c => c.ItemId == itemId);
        var inUse = await _db.InvoiceLines.AnyAsync(l => l.ItemId == itemId)
            || await _db.BillLines.AnyAsync(l => l.ItemId == itemId)
            || await _db.StockMoves.AnyAsync(m => m.ItemId == itemId);
        return Ok(ToResponse(item, await _db.StockMoves.AnyAsync(m => m.ItemId == itemId), cost?.AverageCost, inUse));
    }

    [HttpPost]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Items)]
    [ProducesResponseType(typeof(ItemResponse), StatusCodes.Status201Created)]
    public async Task<ActionResult<ItemResponse>> Create(Guid companyId, CreateItemRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return BadRequest("Item name is required.");
        if (string.IsNullOrWhiteSpace(request.Unit))
            return BadRequest("Unit is required.");
        if (request.Name.Trim().Length > 256)
            return BadRequest(string.Format(_localizer["FieldTooLong"].Value, "Name", 256));
        if (request.Unit.Trim().Length > 32)
            return BadRequest(string.Format(_localizer["FieldTooLong"].Value, "Unit", 32));
        if (request.DefaultUnitPrice is < 0 or > 1_000_000_000m)
            return BadRequest(_localizer["ItemPriceNegative"].Value);

        if (request.DefaultRevenueAccountId is null || request.DefaultExpenseAccountId is null || request.DefaultInventoryAccountId is null)
            return BadRequest(_localizer["ItemDefaultAccountsRequired"].Value);
        var accountError = await ValidateDefaultAccounts(companyId, request.DefaultRevenueAccountId, request.DefaultExpenseAccountId, request.DefaultInventoryAccountId);
        if (accountError is not null) return accountError;
        var stockError = await ValidateStockFieldsAsync(companyId, null, request.Type, request.CategoryId, request.TrackInventory, request.MinimumStock)
            ?? ValidateUnits(request.Unit, request.PurchaseUnit, request.PurchaseUnitFactor, request.SalesUnit, request.SalesUnitFactor)
            ?? await ValidateTillFieldsAsync(companyId, null, request.Plu, request.MinimumAge, request.DepositItemId, request.WarrantyMonths)
            ?? await ValidateServiceFieldsAsync(companyId, null, request.IsBookable, request.DurationMinutes, request.PackageServiceItemId,
                request.PackageSessions, request.MembershipDays)
            ?? await ValidateSpecialistFieldsAsync(companyId, request.AtcCode, request.MaxRetailPrice, request.AgencyPartnerId, request.AgencyCommissionPercent)
            ?? (request.WholesalePrice is < 0 or > 1_000_000_000m ? _localizer["ItemWholesalePriceInvalid"].Value : null);
        if (stockError is not null) return BadRequest(stockError);

        // B6: auto-assign the next ordinal code from the Item number series.
        var year = DateTime.UtcNow.Year;
        var codeStr = await _numberSeries.ReserveNextAsync(companyId, "Item", year);
        var code = int.Parse(codeStr);

        var item = new Item
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            Code = code,
            Name = request.Name.Trim(),
            Description = request.Description?.Trim(),
            Unit = request.Unit.Trim(),
            Type = request.Type,
            DefaultTaxDefinitionId = request.DefaultTaxDefinitionId,
            DefaultRevenueAccountId = request.DefaultRevenueAccountId,
            DefaultExpenseAccountId = request.DefaultExpenseAccountId,
            DefaultInventoryAccountId = request.DefaultInventoryAccountId,
            DefaultUnitPrice = request.DefaultUnitPrice,
            WholesalePrice = request.WholesalePrice,
            CategoryId = request.CategoryId,
            TrackInventory = request.TrackInventory && request.Type == ItemType.Goods,
            MinimumStock = request.MinimumStock,
            TrackLots = request.TrackLots && request.TrackInventory && request.Type == ItemType.Goods,
            PurchaseUnit = Blank(request.PurchaseUnit),
            PurchaseUnitFactor = Blank(request.PurchaseUnit) is null ? null : request.PurchaseUnitFactor,
            SalesUnit = Blank(request.SalesUnit),
            SalesUnitFactor = Blank(request.SalesUnit) is null ? null : request.SalesUnitFactor,
            Plu = Blank(request.Plu),
            SellByWeight = request.SellByWeight,
            OpenPrice = request.OpenPrice,
            MinimumAge = request.MinimumAge is > 0 ? request.MinimumAge : null,
            DepositItemId = request.DepositItemId,
            TrackSerials = request.TrackSerials && request.Type == ItemType.Goods,
            WarrantyMonths = request.WarrantyMonths is > 0 ? request.WarrantyMonths : null,
            AtkCategoryCode = request.AtkCategoryCode?.Trim() ?? "TT",
        };
        ApplyServiceFields(item, request.IsBookable, request.DurationMinutes, request.BufferMinutes, request.PackageServiceItemId,
            request.PackageSessions, request.PackageValidDays, request.MembershipDays);
        ApplySpecialistFields(item, request.AtcCode, request.ActiveIngredient, request.IsPrescriptionOnly, request.IsControlled, request.MaxRetailPrice,
            request.AgencyPartnerId, request.AgencyCommissionPercent);

        _db.Items.Add(item);
        await _db.SaveChangesAsync();

        return StatusCode(StatusCodes.Status201Created, ToResponse(item));
    }

    [HttpPut("{itemId:guid}")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Items)]
    public async Task<ActionResult<ItemResponse>> Update(Guid companyId, Guid itemId, UpdateItemRequest request)
    {
        var item = await _db.Items
            .Include(i => i.Barcodes)
            .FirstOrDefaultAsync(i => i.Id == itemId && i.CompanyId == companyId);

        if (item == null) return NotFound();

        if (request.RowVersion is { } expectedVersion)
        {
            _db.Entry(item).Property(i => i.RowVersion).OriginalValue = expectedVersion;
        }

        if (string.IsNullOrWhiteSpace(request.Name))
            return BadRequest("Item name is required.");
        if (string.IsNullOrWhiteSpace(request.Unit))
            return BadRequest("Unit is required.");
        if (request.Name.Trim().Length > 256)
            return BadRequest(string.Format(_localizer["FieldTooLong"].Value, "Name", 256));
        if (request.Unit.Trim().Length > 32)
            return BadRequest(string.Format(_localizer["FieldTooLong"].Value, "Unit", 32));
        if (request.DefaultUnitPrice is < 0 or > 1_000_000_000m)
            return BadRequest(_localizer["ItemPriceNegative"].Value);

        if (request.DefaultRevenueAccountId is null || request.DefaultExpenseAccountId is null || request.DefaultInventoryAccountId is null)
            return BadRequest(_localizer["ItemDefaultAccountsRequired"].Value);
        var accountError = await ValidateDefaultAccounts(companyId, request.DefaultRevenueAccountId, request.DefaultExpenseAccountId, request.DefaultInventoryAccountId);
        if (accountError is not null) return accountError;
        var stockError = await ValidateStockFieldsAsync(companyId, item, request.Type, request.CategoryId, request.TrackInventory, request.MinimumStock)
            ?? (item.TrackLots != (request.TrackLots && request.TrackInventory) && await _db.StockMoves.AnyAsync(m => m.ItemId == item.Id)
                ? _localizer["StockLotsLocked"].Value : null)
            ?? ValidateUnits(request.Unit, request.PurchaseUnit, request.PurchaseUnitFactor, request.SalesUnit, request.SalesUnitFactor)
            ?? await ValidateTillFieldsAsync(companyId, item.Id, request.Plu, request.MinimumAge, request.DepositItemId, request.WarrantyMonths)
            ?? await ValidateServiceFieldsAsync(companyId, item.Id, request.IsBookable, request.DurationMinutes, request.PackageServiceItemId,
                request.PackageSessions, request.MembershipDays)
            ?? await ValidateSpecialistFieldsAsync(companyId, request.AtcCode, request.MaxRetailPrice, request.AgencyPartnerId, request.AgencyCommissionPercent)
            ?? (request.WholesalePrice is < 0 or > 1_000_000_000m ? _localizer["ItemWholesalePriceInvalid"].Value : null);
        if (stockError is not null) return BadRequest(stockError);
        // Moving the stock account of an item that carries stock would split its value over two
        // accounts.
        if (item.DefaultInventoryAccountId != request.DefaultInventoryAccountId && await _db.StockMoves.AnyAsync(m => m.ItemId == item.Id))
        {
            return BadRequest(_localizer["ItemInventoryAccountLocked"].Value);
        }
        // So would a new category whose stock account differs (the item takes its category's account
        // when it has none of its own).
        if (item.CategoryId != request.CategoryId && await _db.StockMoves.AnyAsync(m => m.ItemId == item.Id))
        {
            var stock = new StockService(_db, _localizer);
            var before = (await stock.InventoryAccountsForAsync(companyId, new[] { item }))[item.Id];
            var probe = new Item { Id = item.Id, CompanyId = companyId, DefaultInventoryAccountId = request.DefaultInventoryAccountId, CategoryId = request.CategoryId };
            var after = (await stock.InventoryAccountsForAsync(companyId, new[] { probe }))[item.Id];
            if (before != after) return BadRequest(_localizer["ItemInventoryAccountLocked"].Value);
        }

        item.Name = request.Name.Trim();
        item.Description = request.Description?.Trim();
        item.Unit = request.Unit.Trim();
        item.Type = request.Type;
        item.DefaultTaxDefinitionId = request.DefaultTaxDefinitionId;
        item.DefaultRevenueAccountId = request.DefaultRevenueAccountId;
        item.DefaultExpenseAccountId = request.DefaultExpenseAccountId;
        item.DefaultInventoryAccountId = request.DefaultInventoryAccountId;
        item.DefaultUnitPrice = request.DefaultUnitPrice;
        item.WholesalePrice = request.WholesalePrice;
        item.CategoryId = request.CategoryId;
        item.TrackInventory = request.TrackInventory && request.Type == ItemType.Goods;
        item.MinimumStock = request.MinimumStock;
        item.TrackLots = request.TrackLots && item.TrackInventory;
        // Lines keep the factor they were entered with, so changing a unit never rewrites history.
        item.PurchaseUnit = Blank(request.PurchaseUnit);
        item.PurchaseUnitFactor = item.PurchaseUnit is null ? null : request.PurchaseUnitFactor;
        item.SalesUnit = Blank(request.SalesUnit);
        item.SalesUnitFactor = item.SalesUnit is null ? null : request.SalesUnitFactor;
        item.Plu = Blank(request.Plu);
        item.SellByWeight = request.SellByWeight;
        item.OpenPrice = request.OpenPrice;
        item.MinimumAge = request.MinimumAge is > 0 ? request.MinimumAge : null;
        item.DepositItemId = request.DepositItemId;
        item.TrackSerials = request.TrackSerials && request.Type == ItemType.Goods;
        item.WarrantyMonths = request.WarrantyMonths is > 0 ? request.WarrantyMonths : null;
        item.AtkCategoryCode = request.AtkCategoryCode?.Trim() ?? "TT";
        ApplyServiceFields(item, request.IsBookable, request.DurationMinutes, request.BufferMinutes, request.PackageServiceItemId,
            request.PackageSessions, request.PackageValidDays, request.MembershipDays);
        ApplySpecialistFields(item, request.AtcCode, request.ActiveIngredient, request.IsPrescriptionOnly, request.IsControlled, request.MaxRetailPrice,
            request.AgencyPartnerId, request.AgencyCommissionPercent);

        await _db.SaveChangesAsync();
        return Ok(ToResponse(item, await _db.StockMoves.AnyAsync(m => m.ItemId == item.Id)));
    }

    // B6: barcode management — add/remove barcodes per item.
    [HttpPost("{itemId:guid}/barcodes")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Items)]
    [ProducesResponseType(typeof(ItemBarcodeResponse), StatusCodes.Status201Created)]
    public async Task<ActionResult<ItemBarcodeResponse>> AddBarcode(Guid companyId, Guid itemId, AddBarcodeRequest request)
    {
        var item = await _db.Items.FirstOrDefaultAsync(i => i.Id == itemId && i.CompanyId == companyId);
        if (item == null) return NotFound();

        if (string.IsNullOrWhiteSpace(request.Barcode))
            return BadRequest("Barcode is required.");

        var trimmed = request.Barcode.Trim();
        if (trimmed.Length > 64)
            return BadRequest("Barcode must be 64 characters or fewer.");

        var exists = await _db.ItemBarcodes.AnyAsync(b => b.CompanyId == companyId && b.Barcode == trimmed);
        if (exists)
            return BadRequest($"Barcode \"{trimmed}\" is already registered for another item in this company.");

        var barcode = new ItemBarcode
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            ItemId = itemId,
            Barcode = trimmed
        };

        _db.ItemBarcodes.Add(barcode);
        await _db.SaveChangesAsync();

        return StatusCode(StatusCodes.Status201Created, new ItemBarcodeResponse(barcode.Id, barcode.Barcode));
    }

    [HttpDelete("{itemId:guid}/barcodes/{barcodeId:guid}")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Items)]
    public async Task<ActionResult> RemoveBarcode(Guid companyId, Guid itemId, Guid barcodeId)
    {
        var barcode = await _db.ItemBarcodes
            .FirstOrDefaultAsync(b => b.Id == barcodeId && b.ItemId == itemId && b.CompanyId == companyId);

        if (barcode == null) return NotFound();

        _db.ItemBarcodes.Remove(barcode);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpDelete("{itemId:guid}")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Items)]
    public async Task<ActionResult> Delete(Guid companyId, Guid itemId)
    {
        var item = await _db.Items.Include(i => i.Barcodes)
            .FirstOrDefaultAsync(i => i.Id == itemId && i.CompanyId == companyId);
        if (item is null) return NotFound(_localizer["ItemNotFound"].Value);

        var inUse = await _db.InvoiceLines.AnyAsync(l => l.ItemId == itemId)
            || await _db.BillLines.AnyAsync(l => l.ItemId == itemId)
            || await _db.StockDocumentLines.AnyAsync(l => l.ItemId == itemId)
            || await _db.StockMoves.AnyAsync(m => m.ItemId == itemId)
            || await _db.PurchaseOrderLines.AnyAsync(l => l.ItemId == itemId)
            || await _db.SalesOrderLines.AnyAsync(l => l.ItemId == itemId);

        if (inUse) return BadRequest(_localizer["ItemInUse"].Value);

        _db.ItemBarcodes.RemoveRange(item.Barcodes);
        _db.Items.Remove(item);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpPost("{itemId:guid}/deactivate")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Items)]
    public async Task<ActionResult> Deactivate(Guid companyId, Guid itemId)
    {
        var item = await _db.Items.FirstOrDefaultAsync(i => i.Id == itemId && i.CompanyId == companyId);
        if (item is null) return NotFound(_localizer["ItemNotFound"].Value);
        item.IsActive = false;
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpPost("{itemId:guid}/reactivate")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Items)]
    public async Task<ActionResult> Reactivate(Guid companyId, Guid itemId)
    {
        var item = await _db.Items.FirstOrDefaultAsync(i => i.Id == itemId && i.CompanyId == companyId);
        if (item is null) return NotFound(_localizer["ItemNotFound"].Value);
        item.IsActive = true;
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // ---- Stock import ----

    [HttpGet("import/template", Name = "ItemsImportTemplate")]
    [RequireCompanyAccess]
    [ProducesXlsx]
    public IActionResult ImportTemplate([FromQuery] bool filled = false)
    {
        var language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        var service = CreateImportService();
        var bytes = service.GenerateTemplate(filled, language);
        var fileName = filled ? "stock-import-template-examples.xlsx" : "stock-import-template.xlsx";
        return File(bytes, ExcelExportService.XlsxContentType, fileName);
    }

    [HttpPost("import/preview", Name = "ItemsImportPreview")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Items)]
    public async Task<ActionResult<StockImportPreviewResponse>> ImportPreview(Guid companyId,
        IFormFile file,
        [FromForm] Guid? fallbackRevenueAccountId = null,
        [FromForm] Guid? fallbackExpenseAccountId = null,
        [FromForm] Guid? fallbackInventoryAccountId = null)
    {
        if (file is null || file.Length == 0)
            return BadRequest(_localizer["StockImportNoFile"].Value);

        if (!file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            return BadRequest(_localizer["StockImportInvalidFormat"].Value);

        try
        {
            var service = CreateImportService();
            using var stream = file.OpenReadStream();
            var result = await service.ParseAndPreviewAsync(stream, file.Length, companyId,
                fallbackRevenueAccountId, fallbackExpenseAccountId, fallbackInventoryAccountId);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpPost("import/confirm", Name = "ItemsImportConfirm")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Items)]
    public async Task<ActionResult<StockImportConfirmResponse>> ImportConfirm(Guid companyId,
        IFormFile file,
        [FromForm] Guid warehouseId,
        [FromForm] DateOnly openingDate,
        [FromForm] Guid? fallbackRevenueAccountId = null,
        [FromForm] Guid? fallbackExpenseAccountId = null,
        [FromForm] Guid? fallbackInventoryAccountId = null)
    {
        if (file is null || file.Length == 0)
            return BadRequest(_localizer["StockImportNoFile"].Value);

        if (!file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            return BadRequest(_localizer["StockImportInvalidFormat"].Value);

        try
        {
            var service = CreateImportService();
            using var stream = file.OpenReadStream();
            var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var result = await service.ConfirmAsync(stream, file.Length, companyId, warehouseId, openingDate,
                fallbackRevenueAccountId, fallbackExpenseAccountId, fallbackInventoryAccountId, userId);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    private StockImportService CreateImportService() =>
        new(_db, _numberSeries,
            new StockDocumentService(_db, new StockService(_db, _localizer), _numberSeries, _localizer, new TaxComputationService()),
            _localizer);

    private async Task<ActionResult?> ValidateDefaultAccounts(Guid companyId, Guid? revenueAccountId, Guid? expenseAccountId, Guid? inventoryAccountId)
    {
        var accountIds = new[] { revenueAccountId, expenseAccountId, inventoryAccountId }
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        if (accountIds.Count == 0) return null;

        var accounts = await _db.Accounts.AsNoTracking()
            .Where(a => accountIds.Contains(a.Id) && a.CompanyId == companyId)
            .Select(a => new { a.Id, a.AccountType })
            .ToListAsync();

        if (accounts.Count != accountIds.Count)
            return BadRequest(_localizer["ItemDefaultAccountNotBelongToCompany"].Value);

        var typeById = accounts.ToDictionary(a => a.Id, a => a.AccountType);
        if (revenueAccountId is { } revenueId && !AccountTypeDerivation.IsIncome(typeById[revenueId]))
            return BadRequest(string.Format(_localizer["ItemAccountWrongType"].Value, _localizer["ItemAccountKindRevenue"].Value, _localizer["ItemAccountTypeIncome"].Value));
        if (expenseAccountId is { } expenseId && !AccountTypeDerivation.IsExpense(typeById[expenseId]))
            return BadRequest(string.Format(_localizer["ItemAccountWrongType"].Value, _localizer["ItemAccountKindExpense"].Value, _localizer["ItemAccountTypeExpense"].Value));
        if (inventoryAccountId is { } inventoryId && !AccountTypeDerivation.IsAsset(typeById[inventoryId]))
            return BadRequest(string.Format(_localizer["ItemAccountWrongType"].Value, _localizer["ItemAccountKindInventory"].Value, _localizer["ItemAccountTypeAsset"].Value));

        return null;
    }

    // docs/INVENTORY_PLAN.md: a category of this company; stock only for Goods (D8); once stock has
    // moved, tracking stays on and the item stays Goods — its history must keep meaning something.
    private async Task<string?> ValidateStockFieldsAsync(Guid companyId, Item? item, ItemType type, Guid? categoryId, bool track, decimal? minimum)
    {
        if (categoryId is { } c && !await _db.ItemCategories.AnyAsync(k => k.Id == c && k.CompanyId == companyId))
        {
            return _localizer["ItemCategoryNotFound"].Value;
        }
        if (minimum is < 0) return _localizer["StockDocumentQuantity"].Value;
        if (track && type != ItemType.Goods) return _localizer["StockOnlyForGoods"].Value;
        if (item is not null && item.TrackInventory && (!track || type != ItemType.Goods)
            && await _db.StockMoves.AnyAsync(m => m.ItemId == item.Id))
        {
            return _localizer["StockTrackingLocked"].Value;
        }
        return null;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // §12 P7: an alternative unit needs a name different from the base unit and a factor above zero.
    private string? ValidateUnits(string baseUnit, string? purchaseUnit, decimal? purchaseFactor, string? salesUnit, decimal? salesFactor)
    {
        if (baseUnit.Trim().All(char.IsAsciiDigit))
        {
            return _localizer["ItemUnitNumeric"].Value;
        }
        foreach (var (name, factor) in new[] { (purchaseUnit, purchaseFactor), (salesUnit, salesFactor) })
        {
            if (Blank(name) is not { } unit) continue;
            if (unit.Length > 32 || string.Equals(unit, baseUnit.Trim(), StringComparison.OrdinalIgnoreCase)
                || factor is not { } f || f <= 0 || f > 1_000_000m)
            {
                return _localizer["ItemUnitInvalid"].Value;
            }
        }
        if (Blank(purchaseUnit) is { } p && Blank(salesUnit) is { } s2 && string.Equals(p, s2, StringComparison.OrdinalIgnoreCase)
            && purchaseFactor != salesFactor)
        {
            return _localizer["ItemUnitInvalid"].Value;
        }
        return null;
    }

    private static ItemResponse ToResponse(Item i, bool hasStockMoves = false, decimal? averageCost = null, bool isInUse = false) => new(
        i.Id, i.Code, i.Name, i.Description, i.Unit, i.Type,
        i.DefaultTaxDefinitionId, i.DefaultRevenueAccountId, i.DefaultExpenseAccountId, i.DefaultInventoryAccountId,
        i.DefaultUnitPrice,
        i.Barcodes.Select(b => new ItemBarcodeResponse(b.Id, b.Barcode)).ToList(),
        i.CategoryId, i.TrackInventory, i.MinimumStock, hasStockMoves, i.TrackLots,
        i.PurchaseUnit, i.PurchaseUnitFactor, i.SalesUnit, i.SalesUnitFactor, i.Plu, i.SellByWeight, i.OpenPrice, i.MinimumAge, i.DepositItemId,
        i.TrackSerials, i.WarrantyMonths, i.IsVariantTemplate, i.VariantOfItemId, null, i.IsBookable, i.DurationMinutes, i.BufferMinutes,
        i.PackageServiceItemId, i.PackageSessions, i.PackageValidDays, i.MembershipDays, i.ProductionCenterId,
        i.AtcCode, i.ActiveIngredient, i.IsPrescriptionOnly, i.IsControlled, i.MaxRetailPrice, i.AgencyPartnerId, i.AgencyCommissionPercent,
        averageCost, i.IsActive, isInUse, i.WholesalePrice, i.AtkCategoryCode, i.RowVersion);

    // P7: pharmacy and agency fields.
    private static void ApplySpecialistFields(Item item, string? atc, string? ingredient, bool rxOnly, bool controlled, decimal? cap,
        Guid? agencyPartner, decimal? commission)
    {
        item.AtcCode = Blank(atc)?.ToUpperInvariant();
        item.ActiveIngredient = Blank(ingredient);
        item.IsPrescriptionOnly = rxOnly;
        item.IsControlled = controlled;
        item.MaxRetailPrice = cap is > 0 ? cap : null;
        item.AgencyPartnerId = agencyPartner;
        item.AgencyCommissionPercent = agencyPartner is null ? null : commission ?? 0m;
    }

    private async Task<string?> ValidateSpecialistFieldsAsync(Guid companyId, string? atc, decimal? cap, Guid? agencyPartner, decimal? commission)
    {
        if (Blank(atc) is { Length: > 10 }) return _localizer["ItemSpecialistInvalid"].Value;
        if (cap is < 0) return _localizer["ItemSpecialistInvalid"].Value;
        if (commission is < 0 or > 100) return _localizer["ItemSpecialistInvalid"].Value;
        if (agencyPartner is { } partner && !await _db.Partners.AnyAsync(p => p.Id == partner && p.CompanyId == companyId && p.IsVendor))
        {
            return _localizer["ItemAgencyPartnerInvalid"].Value;
        }
        return null;
    }

    // P4: a bookable service needs a duration; a package names another item and its sessions.
    private static void ApplyServiceFields(Item item, bool bookable, int? duration, int? buffer, Guid? packageOf, int? sessions, int? validDays,
        int? membershipDays)
    {
        item.IsBookable = bookable;
        item.DurationMinutes = bookable ? duration : null;
        item.BufferMinutes = bookable && buffer is > 0 ? buffer : null;
        item.PackageServiceItemId = packageOf;
        item.PackageSessions = packageOf is null ? null : sessions;
        item.PackageValidDays = packageOf is null ? null : validDays;
        item.MembershipDays = membershipDays is > 0 ? membershipDays : null;
    }

    private async Task<string?> ValidateServiceFieldsAsync(Guid companyId, Guid? itemId, bool bookable, int? duration, Guid? packageOf, int? sessions,
        int? membershipDays)
    {
        if (bookable && duration is not (>= 5 and <= 1440)) return _localizer["ItemServiceInvalid"].Value;
        if (membershipDays is < 0 or > 3660) return _localizer["ItemServiceInvalid"].Value;
        if (packageOf is { } of)
        {
            if (of == itemId || sessions is not (> 0 and <= 1000)) return _localizer["ItemServiceInvalid"].Value;
            if (!await _db.Items.AnyAsync(i => i.Id == of && i.CompanyId == companyId && i.PackageServiceItemId == null)) return _localizer["ItemServiceInvalid"].Value;
        }
        return null;
    }

    // docs/POS_PLAN.md P2: a PLU is up to 6 digits and unique in the company (scales print it in 2x
    // barcodes); a deposit item is another item, with no deposit of its own.
    private async Task<string?> ValidateTillFieldsAsync(Guid companyId, Guid? itemId, string? plu, int? minimumAge, Guid? depositItemId,
        int? warrantyMonths = null)
    {
        if (Blank(plu) is { } code)
        {
            if (code.Length > 6 || !code.All(char.IsAsciiDigit)) return _localizer["ItemPluInvalid"].Value;
            if (await _db.Items.AnyAsync(i => i.CompanyId == companyId && i.Plu == code && i.Id != itemId)) return _localizer["ItemPluTaken"].Value;
        }
        if (minimumAge is < 0 or > 99) return _localizer["ItemMinimumAgeInvalid"].Value;
        if (warrantyMonths is < 0 or > 240) return _localizer["ItemWarrantyInvalid"].Value;
        if (depositItemId is { } deposit)
        {
            if (deposit == itemId) return _localizer["ItemDepositInvalid"].Value;
            var target = await _db.Items.AsNoTracking().FirstOrDefaultAsync(i => i.Id == deposit && i.CompanyId == companyId);
            if (target is null || target.DepositItemId != null) return _localizer["ItemDepositInvalid"].Value;
        }
        return null;
    }
}
