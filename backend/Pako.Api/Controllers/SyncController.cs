using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pako.Api.Contracts;

namespace Pako.Api.Controllers;

[ApiController]
[Route("api/sync")]
[Authorize]
public class SyncController : ControllerBase
{
    private static readonly Guid HomeId = Guid.Parse("5e7f0000-0000-4000-8000-000000000001");
    private static readonly Guid CompanyId = Guid.Parse("c0a10000-0000-4000-8000-000000000001");

    [AllowAnonymous]
    [HttpPost("pair", Name = "SyncPair")]
    public Task<ActionResult<PairHomeResponse>> PairStub(PairHomeRequest request) =>
        Task.FromResult<ActionResult<PairHomeResponse>>(Ok(new PairHomeResponse(HomeId, CompanyId, "stub-home-token")));

    [HttpPost("events", Name = "SyncPostEvents")]
    public Task<ActionResult<SyncEventsResponse>> EventsStub(SyncEventsRequest request) =>
        Task.FromResult<ActionResult<SyncEventsResponse>>(Ok(new SyncEventsResponse(2, "Applied", null, null)));

    [HttpPost("epochs", Name = "SyncOpenEpoch")]
    public Task<IActionResult> OpenEpochStub(OpenEpochRequest request) =>
        Task.FromResult<IActionResult>(NoContent());

    [HttpPost("heartbeat", Name = "SyncHeartbeat")]
    public Task<IActionResult> HeartbeatStub(HeartbeatRequest request) =>
        Task.FromResult<IActionResult>(NoContent());

    [HttpGet("master", Name = "SyncMaster")]
    public Task<ActionResult<MasterDataResponse>> MasterStub([FromQuery] long? cursor = null)
    {
        var itemId = Guid.Parse("11110000-0000-4000-8000-000000000001");
        var warehouseId = Guid.Parse("22220000-0000-4000-8000-000000000001");
        var response = new MasterDataResponse(
            42,
            new List<MasterItemDto>
            {
                new(itemId, 1001, "Kafe Lavazza 250g", "pcs", "Goods", true, false, "700100", "500100", "130100", "VAT18", 4.5m, true, 41)
            },
            new List<MasterPriceListDto>
            {
                new(Guid.Parse("33330000-0000-4000-8000-000000000001"), "Retail", warehouseId, false, true, 42,
                    new List<MasterPriceListLineDto> { new(itemId, 4.5m, 1m, new DateOnly(2026, 12, 1)) })
            },
            new List<MasterTaxDto> { new("VAT18", "VAT 18%", 18m, "Vat", true, 40) },
            new List<MasterWarehouseDto> { new(warehouseId, "PRZ", "Prizren store", true, HomeId, 39) },
            new List<HomeTransferDto>());
        return Task.FromResult<ActionResult<MasterDataResponse>>(Ok(response));
    }

    [HttpPost("transfers/{id:guid}/approve", Name = "SyncApproveTransfer")]
    public Task<ActionResult<HomeTransferDto>> ApproveStub(Guid id) => Task.FromResult<ActionResult<HomeTransferDto>>(Ok(Transfer(id, "Approved")));

    [HttpPost("transfers/{id:guid}/ship", Name = "SyncShipTransfer")]
    public Task<ActionResult<HomeTransferDto>> ShipStub(Guid id) => Task.FromResult<ActionResult<HomeTransferDto>>(Ok(Transfer(id, "Shipped")));

    [HttpPost("transfers/{id:guid}/receive", Name = "SyncReceiveTransfer")]
    public Task<ActionResult<HomeTransferDto>> ReceiveStub(Guid id, ReceiveHomeTransferRequest request) =>
        Task.FromResult<ActionResult<HomeTransferDto>>(Ok(Transfer(id, "Received")));

    private static HomeTransferDto Transfer(Guid id, string state) =>
        new(id,
            Guid.Parse("22220000-0000-4000-8000-000000000001"),
            Guid.Parse("22220000-0000-4000-8000-000000000002"),
            HomeId,
            null,
            state,
            new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero),
            null,
            new List<HomeTransferLineDto> { new(Guid.Parse("11110000-0000-4000-8000-000000000001"), null, 5m) });
}
