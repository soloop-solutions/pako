using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Services;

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

    private static HomeResponse Home() =>
        new(HomeId, "Prizren store", Now, false, 120, 3, Now.AddMinutes(-20), new SefOutboxBands(1, 0, 0, 0, 0),
            Guid.Parse("66660000-0000-4000-8000-000000000001"), 118, null, 24, 0);

    private static DiscrepancyResponse Discrepancy() =>
        new(DiscrepancyId, HomeId, "NegativeStock", SourceWarehouseId, ItemId, null, -2m, 3m, 118, Now.AddHours(-2), null, null, null, null);

    private static HomeTransferResponse Transfer(string state = "Requested") =>
        new(TransferId, SourceWarehouseId, "Prizren store", DestinationWarehouseId, "Central warehouse", HomeId, null, state, 1, 0m, 0m,
            Now.AddHours(-3), "Alice Berisha", null, null, null, null, "Restock");

    private static Task<ActionResult<T>> Wrap<T>(T value) => Task.FromResult<ActionResult<T>>(new OkObjectResult(value));

    [HttpGet("homes", Name = "SyncHomes")]
    [RequireCompanyAccess(adminOnly: true)]
    public Task<ActionResult<PaginatedResponse<HomeResponse>>> HomesStub(Guid companyId, [FromQuery] int page = 1, [FromQuery] int pageSize = 50) =>
        Wrap(new PaginatedResponse<HomeResponse>(new List<HomeResponse> { Home() }, 1, 1, 50));

    [HttpPost("homes", Name = "SyncCreateHome")]
    [RequireCompanyAccess(adminOnly: true)]
    public Task<ActionResult<HomeResponse>> CreateHomeStub(Guid companyId, CreateHomeRequest request) => Wrap(Home());

    [HttpPost("homes/{id:guid}/pairing-code", Name = "SyncPairingCode")]
    [RequireCompanyAccess(adminOnly: true)]
    public Task<ActionResult<PairingCodeResponse>> PairingCodeStub(Guid companyId, Guid id) =>
        Wrap(new PairingCodeResponse("ABCD-EFGH", Now.AddMinutes(15)));

    [HttpPost("homes/{id:guid}/revoke", Name = "SyncRevokeHome")]
    [RequireCompanyAccess(adminOnly: true)]
    public Task<IActionResult> RevokeHomeStub(Guid companyId, Guid id) => Task.FromResult<IActionResult>(NoContent());

    [HttpPut("homes/{id:guid}/settings", Name = "SyncHomeSettings")]
    [RequireCompanyAccess(adminOnly: true)]
    public Task<ActionResult<HomeResponse>> HomeSettingsStub(Guid companyId, Guid id, HomeSettingsRequest request) => Wrap(Home());

    [HttpPut("warehouse-homes/{warehouseId:guid}", Name = "SyncWarehouseHome")]
    [RequireCompanyAccess(adminOnly: true)]
    public Task<IActionResult> WarehouseHomeStub(Guid companyId, Guid warehouseId, WarehouseHomeRequest request) =>
        Task.FromResult<IActionResult>(NoContent());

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
