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
    private static readonly Guid TransferId = Guid.Parse("44440000-0000-4000-8000-000000000001");
    private static readonly Guid DiscrepancyId = Guid.Parse("55550000-0000-4000-8000-000000000001");
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);

    private static DiscrepancyResponse Discrepancy() =>
        new(DiscrepancyId, HomeId, "NegativeStock", SourceWarehouseId, ItemId, null, -2m, 3m, 118, Now.AddHours(-2), null, null, null, null);

    private static HomeTransferResponse Transfer(string state = "Requested") =>
        new(TransferId, SourceWarehouseId, "Prizren store", DestinationWarehouseId, "Central warehouse", HomeId, null, state, 1, 0m, 0m,
            Now.AddHours(-3), "Alice Berisha", null, null, null, null, "Restock");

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

    [HttpPut("warehouse-homes/{warehouseId:guid}", Name = "SyncWarehouseHome")]
    [RequireCompanyAccess(adminOnly: true)]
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
    [RequireCompanyAccess(adminOnly: true)]
    public Task<ActionResult<PaginatedResponse<DiscrepancyResponse>>> DiscrepanciesStub(
        Guid companyId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? state = null,
        [FromQuery] Guid? homeId = null,
        [FromQuery] string? kind = null) =>
        Wrap(new PaginatedResponse<DiscrepancyResponse>(new List<DiscrepancyResponse> { Discrepancy() }, 1, 1, 50));

    [HttpPost("discrepancies/{id:guid}/acknowledge", Name = "SyncAcknowledgeDiscrepancy")]
    [RequireCompanyAccess(adminOnly: true)]
    public Task<ActionResult<DiscrepancyResponse>> AcknowledgeStub(Guid companyId, Guid id, AcknowledgeRequest request) =>
        Wrap(Discrepancy() with { Id = id, AcknowledgedAt = Now, AcknowledgedBy = "Alice Berisha", Note = request.Note });

    [HttpGet("network-stock", Name = "SyncNetworkStock")]
    [RequireCompanyAccess]
    public Task<ActionResult<PaginatedResponse<NetworkStockRow>>> NetworkStockStub(
        Guid companyId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] Guid? warehouseId = null,
        [FromQuery] string? search = null,
        [FromQuery] bool negativeOnly = false) =>
        Wrap(new PaginatedResponse<NetworkStockRow>(
            new List<NetworkStockRow>
            {
                new(SourceWarehouseId, ItemId, "1001", "Kafe Lavazza 250g", 12m, 5m, HomeId, Now.AddMinutes(-5)),
                new(DestinationWarehouseId, ItemId, "1001", "Kafe Lavazza 250g", 240m, 0m, null, null)
            },
            2, 1, 50));

    [ProducesXlsx]
    [HttpGet("network-stock/export", Name = "SyncNetworkStockExport")]
    [RequireCompanyAccess]
    public Task<IActionResult> NetworkStockExportStub(
        Guid companyId,
        [FromQuery] Guid? warehouseId = null,
        [FromQuery] string? search = null,
        [FromQuery] bool negativeOnly = false)
    {
        using var workbook = new XLWorkbook();
        workbook.AddWorksheet("Network stock");
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return Task.FromResult<IActionResult>(File(stream.ToArray(), ExcelExportService.XlsxContentType, "network-stock.xlsx"));
    }

    [HttpGet("transfers", Name = "SyncTransfers")]
    [RequireCompanyAccess]
    public Task<ActionResult<PaginatedResponse<HomeTransferResponse>>> TransfersStub(
        Guid companyId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? state = null,
        [FromQuery] Guid? homeId = null) =>
        Wrap(new PaginatedResponse<HomeTransferResponse>(new List<HomeTransferResponse> { Transfer() }, 1, 1, 50));

    [HttpPost("transfers", Name = "SyncCreateTransfer")]
    [RequireCompanyAccess(writeAccess: true)]
    public Task<ActionResult<HomeTransferResponse>> CreateTransferStub(Guid companyId, CreateHomeTransferRequest request) => Wrap(Transfer());

    [HttpPost("transfers/{id:guid}/approve", Name = "SyncAdminApproveTransfer")]
    [RequireCompanyAccess(approve: true)]
    public Task<ActionResult<HomeTransferResponse>> ApproveTransferStub(Guid companyId, Guid id) =>
        Wrap(Transfer("Approved") with { Id = id });

    [HttpPost("transfers/{id:guid}/cancel", Name = "SyncCancelTransfer")]
    [RequireCompanyAccess(writeAccess: true)]
    public Task<ActionResult<HomeTransferResponse>> CancelTransferStub(Guid companyId, Guid id) =>
        Wrap(Transfer("Cancelled") with { Id = id });
}
