using System.Security.Claims;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Services;
using Pako.Api.Services.Sync;
using Pako.Domain.Hr;
using Pako.Domain.Sync;
using Pako.Infrastructure;
using Pako.Infrastructure.Sync;

namespace Pako.Api.Controllers;

[ApiController]
[Route("api/companies/{companyId:guid}/sync")]
[Authorize]
public class SyncAdminController : ControllerBase
{
    private static readonly Guid HomeId = Guid.Parse("5e7f0000-0000-4000-8000-000000000001");
    private static readonly Guid SourceWarehouseId = Guid.Parse("22220000-0000-4000-8000-000000000001");
    private static readonly Guid DestinationWarehouseId = Guid.Parse("22220000-0000-4000-8000-000000000002");
    private static readonly Guid ItemId = Guid.Parse("11110000-0000-4000-8000-000000000001");
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);

    private static Task<ActionResult<T>> Wrap<T>(T value) => Task.FromResult<ActionResult<T>>(new OkObjectResult(value));

    [HttpGet("homes", Name = "SyncHomes")]
    [RequireCompanyAccess(module: AccessModule.Inventory, approve: true)]
    public async Task<ActionResult<PaginatedResponse<HomeResponse>>> Homes(
        Guid companyId, [FromServices] HomeRegistry registry, [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var (items, total) = await registry.ListAsync(companyId, page, pageSize, HttpContext.RequestAborted);
        return Ok(new PaginatedResponse<HomeResponse>(items, total, page, pageSize));
    }

    [HttpPost("homes", Name = "SyncCreateHome")]
    [RequireCompanyAccess(module: AccessModule.Inventory, approve: true)]
    public async Task<ActionResult<HomeResponse>> CreateHome(Guid companyId, CreateHomeRequest request, [FromServices] HomeRegistry registry)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) return BadRequest();
        return Ok(await registry.ResponseAsync(await registry.CreateAsync(companyId, request.Name)));
    }

    [HttpPost("homes/{id:guid}/pairing-code", Name = "SyncPairingCode")]
    [RequireCompanyAccess(module: AccessModule.Inventory, approve: true)]
    public async Task<ActionResult<PairingCodeResponse>> PairingCode(Guid companyId, Guid id, [FromServices] HomeRegistry registry)
    {
        if (await registry.IssuePairingCodeAsync(companyId, id) is not { } issued) return NotFound();
        return Ok(new PairingCodeResponse(issued.Code, issued.ExpiresAt));
    }

    [HttpPost("homes/{id:guid}/revoke", Name = "SyncRevokeHome")]
    [RequireCompanyAccess(module: AccessModule.Inventory, approve: true)]
    public async Task<IActionResult> RevokeHome(Guid companyId, Guid id, [FromServices] HomeRegistry registry) =>
        await registry.RevokeAsync(companyId, id) ? NoContent() : NotFound();

    [HttpPut("homes/{id:guid}/settings", Name = "SyncHomeSettings")]
    [RequireCompanyAccess(module: AccessModule.Inventory, approve: true)]
    public async Task<ActionResult<HomeResponse>> HomeSettings(
        Guid companyId, Guid id, HomeSettingsRequest request, [FromServices] HomeRegistry registry, [FromServices] IStringLocalizer<ErrorMessages> localizer)
    {
        if (request.OfflineAfterHours is < HomeRegistry.MinOfflineAfterHours or > HomeRegistry.MaxOfflineAfterHours)
        {
            return Coded(localizer, StatusCodes.Status400BadRequest, "SyncOfflineAfterHoursInvalid");
        }
        return await registry.UpdateSettingsAsync(companyId, id, request.OfflineAfterHours, HttpContext.RequestAborted) is { } home ? Ok(home) : NotFound();
    }

    [HttpGet("warehouse-homes", Name = "SyncWarehouseHomes")]
    [RequireCompanyAccess(module: AccessModule.Inventory, approve: true)]
    public async Task<ActionResult<List<WarehouseHomeResponse>>> WarehouseHomes(Guid companyId, [FromServices] PakoDbContext db) =>
        Ok(await db.WarehouseHomes.AsNoTracking()
            .Where(w => w.CompanyId == companyId)
            .OrderBy(w => w.WarehouseId)
            .Select(w => new WarehouseHomeResponse(w.WarehouseId, w.HomeId))
            .ToListAsync(HttpContext.RequestAborted));

    [HttpPut("warehouse-homes/{warehouseId:guid}", Name = "SyncWarehouseHome")]
    [RequireCompanyAccess(module: AccessModule.Inventory, approve: true)]
    public async Task<IActionResult> WarehouseHome(
        Guid companyId,
        Guid warehouseId,
        WarehouseHomeRequest request,
        [FromServices] PakoDbContext db,
        [FromServices] ISyncSide side,
        [FromServices] IStringLocalizer<ErrorMessages> localizer)
    {
        if (side is not CloudSyncSide) return Coded(localizer, StatusCodes.Status409Conflict, "SyncNotEnabledHere");
        if (!await db.Warehouses.AnyAsync(w => w.Id == warehouseId && w.CompanyId == companyId)) return NotFound();

        var current = await db.WarehouseHomes.SingleOrDefaultAsync(w => w.WarehouseId == warehouseId);
        if (request.HomeId is not { } homeId)
        {
            if (current is not null)
            {
                db.WarehouseHomes.Remove(current);
                await db.SaveChangesAsync();
            }
            return NoContent();
        }

        if (!await db.SyncHomes.AnyAsync(h => h.Id == homeId && h.CompanyId == companyId && h.RevokedAt == null))
        {
            return Coded(localizer, StatusCodes.Status400BadRequest, "SyncHomeUnknown");
        }

        var hasMoves = await db.StockMoves.AnyAsync(m => m.CompanyId == companyId && db.StockLocations.Any(l =>
            l.WarehouseId == warehouseId && (l.Id == m.FromLocationId || l.Id == m.ToLocationId)));
        if (hasMoves) return Coded(localizer, StatusCodes.Status409Conflict, "WarehouseHasCloudStock");

        if (current is null)
        {
            db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = warehouseId, CompanyId = companyId, HomeId = homeId, AssignedAt = DateTimeOffset.UtcNow });
        }
        else if (current.HomeId != homeId)
        {
            current.HomeId = homeId;
            current.AssignedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync();
        return NoContent();
    }

    private ObjectResult Coded(IStringLocalizer<ErrorMessages> localizer, int status, string code)
    {
        var problem = new ProblemDetails { Status = status, Title = localizer[code].Value };
        problem.Extensions["code"] = code;
        return StatusCode(status, problem);
    }

    [HttpGet("discrepancies", Name = "SyncDiscrepancies")]
    [RequireCompanyAccess(module: AccessModule.Inventory, approve: true)]
    public async Task<ActionResult<PaginatedResponse<DiscrepancyResponse>>> Discrepancies(
        Guid companyId,
        [FromServices] PakoDbContext db,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? state = null,
        [FromQuery] Guid? homeId = null,
        [FromQuery] string? kind = null)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var query = db.SyncDiscrepancies.AsNoTracking().Where(d => d.CompanyId == companyId);
        if (homeId is { } home) query = query.Where(d => d.HomeId == home);
        if (!string.IsNullOrEmpty(kind))
        {
            if (!Enum.TryParse<DiscrepancyKind>(kind, false, out var parsed) || !Enum.IsDefined(parsed)) return BadRequest();
            query = query.Where(d => d.Kind == parsed);
        }
        switch (state)
        {
            case null or "":
                break;
            case "open":
                query = query.Where(d => d.AcknowledgedAt == null);
                break;
            case "acknowledged":
                query = query.Where(d => d.AcknowledgedAt != null);
                break;
            default:
                return BadRequest();
        }

        var total = await query.CountAsync();
        var rows = await query.OrderByDescending(d => d.DetectedAt).ThenByDescending(d => d.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        return Ok(new PaginatedResponse<DiscrepancyResponse>(await ResponsesAsync(db, rows), total, page, pageSize));
    }

    [HttpPost("discrepancies/{id:guid}/acknowledge", Name = "SyncAcknowledgeDiscrepancy")]
    [RequireCompanyAccess(module: AccessModule.Inventory, approve: true)]
    public async Task<ActionResult<DiscrepancyResponse>> Acknowledge(Guid companyId, Guid id, AcknowledgeRequest request, [FromServices] PakoDbContext db)
    {
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is { Length: > 1000 }) return BadRequest();
        var row = await db.SyncDiscrepancies.SingleOrDefaultAsync(d => d.Id == id && d.CompanyId == companyId);
        if (row is null) return NotFound();
        if (row.AcknowledgedAt is null)
        {
            row.AcknowledgedAt = DateTimeOffset.UtcNow;
            row.AcknowledgedByUserId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ? userId : null;
            row.Note = note;
            await db.SaveChangesAsync();
        }
        return Ok((await ResponsesAsync(db, [row]))[0]);
    }

    private static async Task<List<DiscrepancyResponse>> ResponsesAsync(PakoDbContext db, IReadOnlyList<SyncDiscrepancy> rows)
    {
        var userIds = rows.Where(r => r.AcknowledgedByUserId != null).Select(r => r.AcknowledgedByUserId!.Value).Distinct().ToList();
        var names = userIds.Count == 0
            ? new Dictionary<Guid, string?>()
            : await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => string.IsNullOrWhiteSpace(u.FullName) ? u.Email : u.FullName);
        return rows.Select(r => new DiscrepancyResponse(
            r.Id, r.HomeId, r.Kind.ToString(), r.WarehouseId, r.ItemId, r.LotNumber, r.HomeQuantity, r.MirrorQuantity, r.AsOfSeq, r.DetectedAt,
            r.AcknowledgedAt, r.AcknowledgedByUserId is { } u ? names.GetValueOrDefault(u) : null, r.Note, r.TransferId)).ToList();
    }

    [HttpGet("network-stock", Name = "SyncNetworkStock")]
    [RequireCompanyAccess(module: AccessModule.Inventory)]
    public async Task<ActionResult<PaginatedResponse<NetworkStockRow>>> NetworkStock(
        Guid companyId,
        [FromServices] NetworkStockService service,
        [FromServices] IStringLocalizer<ErrorMessages> localizer,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] Guid? warehouseId = null,
        [FromQuery] string? search = null,
        [FromQuery] bool negativeOnly = false)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        if (warehouseId is { } w && !await service.WarehouseExistsAsync(companyId, w, HttpContext.RequestAborted))
        {
            return Coded(localizer, StatusCodes.Status400BadRequest, "SyncNetworkStockWarehouseUnknown");
        }
        var (items, total) = await service.PageAsync(companyId, warehouseId, search, negativeOnly, page, pageSize, HttpContext.RequestAborted);
        return Ok(new PaginatedResponse<NetworkStockRow>(items, total, page, pageSize));
    }

    [ProducesXlsx]
    [HttpGet("network-stock/export", Name = "SyncNetworkStockExport")]
    [RequireCompanyAccess(module: AccessModule.Inventory)]
    public async Task<IActionResult> NetworkStockExport(
        Guid companyId,
        [FromServices] NetworkStockService service,
        [FromServices] ExportLabels labels,
        [FromServices] IStringLocalizer<ErrorMessages> localizer,
        [FromQuery] Guid? warehouseId = null,
        [FromQuery] string? search = null,
        [FromQuery] bool negativeOnly = false)
    {
        if (warehouseId is { } w && !await service.WarehouseExistsAsync(companyId, w, HttpContext.RequestAborted))
        {
            return Coded(localizer, StatusCodes.Status400BadRequest, "SyncNetworkStockWarehouseUnknown");
        }
        var rows = await service.ExportAsync(companyId, warehouseId, search, negativeOnly, HttpContext.RequestAborted);
        var headers = new[]
        {
            labels["NetworkStock_Warehouse"], labels["Stock_Col_Code"], labels["Stock_Col_Name"], labels["Stock_Col_Quantity"],
            labels["NetworkStock_InTransit"], labels["NetworkStock_Home"], labels["Stock_Col_AsOf"],
        };
        var data = rows.Select(r => (IReadOnlyList<object?>)new object?[]
        {
            r.WarehouseName, r.Row.ItemCode, r.Row.ItemName, r.Row.Quantity, r.Row.InTransit,
            r.Row.HomeId == null ? labels["NetworkStock_Cloud"] : r.HomeName, r.Row.AsOf?.UtcDateTime,
        }).ToList();
        var bytes = ExcelExportService.BuildWorkbook(labels["NetworkStock_Sheet"], headers, data);
        return File(bytes, ExcelExportService.XlsxContentType, $"network-stock-{DateTime.UtcNow:yyyy-MM-dd}.xlsx");
    }

    [HttpGet("transfers", Name = "SyncTransfers")]
    [RequireCompanyAccess(module: AccessModule.Inventory)]
    public async Task<ActionResult<PaginatedResponse<HomeTransferResponse>>> Transfers(
        Guid companyId,
        [FromServices] HomeTransfers transfers,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? state = null,
        [FromQuery] Guid? homeId = null)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        HomeTransferState? parsed = null;
        if (!string.IsNullOrEmpty(state))
        {
            if (!Enum.TryParse<HomeTransferState>(state, false, out var value) || !Enum.IsDefined(value)) return BadRequest();
            parsed = value;
        }
        var (items, total) = await transfers.ListAsync(companyId, page, pageSize, parsed, homeId, HttpContext.RequestAborted);
        return Ok(new PaginatedResponse<HomeTransferResponse>(items, total, page, pageSize));
    }

    [HttpPost("transfers", Name = "SyncCreateTransfer")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Inventory)]
    public async Task<ActionResult<HomeTransferResponse>> CreateTransfer(
        Guid companyId, CreateHomeTransferRequest request, [FromServices] HomeTransfers transfers, [FromServices] IStringLocalizer<ErrorMessages> localizer) =>
        await TransferResultAsync(await transfers.CreateAsync(companyId, CurrentUserId, request, HttpContext.RequestAborted), transfers, localizer);

    [HttpPost("transfers/{id:guid}/approve", Name = "SyncAdminApproveTransfer")]
    [RequireCompanyAccess(module: AccessModule.Inventory, approve: true)]
    public async Task<ActionResult<HomeTransferResponse>> ApproveTransfer(
        Guid companyId, Guid id, [FromServices] HomeTransfers transfers, [FromServices] IStringLocalizer<ErrorMessages> localizer) =>
        await TransferResultAsync(await transfers.ApproveByUserAsync(companyId, CurrentUserId, id, HttpContext.RequestAborted), transfers, localizer);

    [HttpPost("transfers/{id:guid}/cancel", Name = "SyncCancelTransfer")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Inventory)]
    public async Task<ActionResult<HomeTransferResponse>> CancelTransfer(
        Guid companyId, Guid id, [FromServices] HomeTransfers transfers, [FromServices] IStringLocalizer<ErrorMessages> localizer) =>
        await TransferResultAsync(await transfers.CancelAsync(companyId, CurrentUserId, id, HttpContext.RequestAborted), transfers, localizer);

    private Guid? CurrentUserId => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ? userId : null;

    private async Task<ActionResult<HomeTransferResponse>> TransferResultAsync(
        TransferOutcome outcome, HomeTransfers transfers, IStringLocalizer<ErrorMessages> localizer)
    {
        if (outcome.Transfer is { } t) return Ok(await transfers.ResponseAsync(t, HttpContext.RequestAborted));
        if (outcome.Code is null) return StatusCode(outcome.Status);
        return Coded(localizer, outcome.Status, outcome.Code);
    }
}
