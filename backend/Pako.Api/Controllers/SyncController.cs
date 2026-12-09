using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Pako.Api.Auth;
using Pako.Api.Contracts;
using Pako.Api.Services.Sync;
using Pako.Api.Sync;
using Pako.Domain.Sync;

namespace Pako.Api.Controllers;

[ApiController]
[Route("api/sync")]
[Authorize(AuthenticationSchemes = HomeTokenAuthenticationHandler.SchemeName, Policy = HomeTokenAuthenticationHandler.Policy)]
[HomeScope]
public class SyncController : ControllerBase
{
    [AllowAnonymous]
    [EnableRateLimiting(AuthRateLimit.Policy)]
    [HttpPost("pair", Name = "SyncPair")]
    public async Task<ActionResult<PairHomeResponse>> Pair(
        PairHomeRequest request, [FromServices] HomeRegistry registry, [FromServices] IStringLocalizer<ErrorMessages> localizer)
    {
        var paired = await registry.PairAsync(request.Code, request.MachineName);
        if (paired is not null) return Ok(paired);
        var problem = new ProblemDetails { Status = StatusCodes.Status400BadRequest, Title = localizer["SyncPairingCodeInvalid"].Value };
        problem.Extensions["code"] = "SyncPairingCodeInvalid";
        return BadRequest(problem);
    }

    [HttpPost("events", Name = "SyncPostEvents")]
    [RequestSizeLimit(SyncIngest.MaxBodyBytes)]
    [RequestBodyLimit(SyncIngest.MaxBodyBytes)]
    public async Task<ActionResult<SyncEventsResponse>> Events(
        SyncEventsRequest request, [FromServices] SyncIngest ingest, [FromServices] IStringLocalizer<ErrorMessages> localizer)
    {
        try
        {
            return Ok(await ingest.ApplyAsync(CurrentHomeId, request, HttpContext.RequestAborted));
        }
        catch (SyncBatchInvalidException e)
        {
            return BadRequest(Refusal(StatusCodes.Status400BadRequest, e.Code, localizer));
        }
    }

    [HttpPost("epochs", Name = "SyncOpenEpoch")]
    public async Task<IActionResult> OpenEpoch(
        OpenEpochRequest request, [FromServices] SyncIngest ingest, [FromServices] IStringLocalizer<ErrorMessages> localizer)
    {
        try
        {
            if (await ingest.OpenEpochAsync(CurrentHomeId, request, HttpContext.RequestAborted)) return NoContent();
            return Conflict(Refusal(StatusCodes.Status409Conflict, "SyncEpochClosed", localizer));
        }
        catch (SyncBatchInvalidException e)
        {
            return BadRequest(Refusal(StatusCodes.Status400BadRequest, e.Code, localizer));
        }
    }

    private Guid CurrentHomeId => Guid.Parse(User.FindFirstValue(HomeTokenAuthenticationHandler.HomeIdClaim)!);

    private static ProblemDetails Refusal(int status, string code, IStringLocalizer<ErrorMessages> localizer)
    {
        var problem = new ProblemDetails { Status = status, Title = localizer[code].Value };
        problem.Extensions["code"] = code;
        return problem;
    }

    public const long MaxHeartbeatBytes = 64 * 1024;

    [HttpPost("heartbeat", Name = "SyncHeartbeat")]
    [RequestSizeLimit(MaxHeartbeatBytes)]
    [RequestBodyLimit(MaxHeartbeatBytes)]
    public async Task<IActionResult> Heartbeat(HeartbeatRequest request, [FromServices] HomeRegistry registry)
    {
        await registry.HeartbeatAsync(
            Guid.Parse(User.FindFirstValue(HomeTokenAuthenticationHandler.CompanyIdClaim)!), CurrentHomeId, request, HttpContext.RequestAborted);
        return NoContent();
    }

    [HttpGet("master", Name = "SyncMaster")]
    public async Task<ActionResult<MasterDataResponse>> Master([FromServices] MasterFeed feed, [FromQuery] long? cursor = null) =>
        Ok(await feed.ReadAsync(
            Guid.Parse(User.FindFirstValue(HomeTokenAuthenticationHandler.CompanyIdClaim)!), CurrentHomeId, cursor ?? 0, HttpContext.RequestAborted));

    [HttpPost("transfers/{id:guid}/approve", Name = "SyncApproveTransfer")]
    public async Task<ActionResult<HomeTransferDto>> ApproveTransfer(
        Guid id, [FromServices] HomeTransfers transfers, [FromServices] IStringLocalizer<ErrorMessages> localizer)
    {
        var outcome = await transfers.ApproveByHomeAsync(CurrentCompanyId, CurrentHomeId, id, HttpContext.RequestAborted);
        return outcome.Transfer is { } t ? Ok(HomeTransfers.Dto(t)) : Failed(outcome, localizer);
    }

    [HttpPost("transfers/{id:guid}/ship", Name = "SyncShipTransfer")]
    public async Task<ActionResult<HomeTransferDto>> ShipTransfer(
        Guid id, [FromServices] HomeTransfers transfers, [FromServices] IInterHomeStockPoster poster, [FromServices] IStringLocalizer<ErrorMessages> localizer)
    {
        var transfer = await transfers.FindAsync(CurrentCompanyId, id, HttpContext.RequestAborted);
        if (transfer is null) return NotFound();
        if (transfer.SourceHomeId != CurrentHomeId) return StatusCode(StatusCodes.Status403Forbidden, Refusal(StatusCodes.Status403Forbidden, HomeTransfers.NotYourHome, localizer));
        if (transfer.State != HomeTransferState.Approved) return Conflict(Refusal(StatusCodes.Status409Conflict, HomeTransfers.StateInvalid, localizer));
        try
        {
            await poster.PostOutAsync(CurrentCompanyId, transfer, HttpContext.RequestAborted);
        }
        catch (InterHomeTransferUnavailableException)
        {
            return Conflict(Refusal(StatusCodes.Status409Conflict, UnavailableInterHomeStockPoster.Code, localizer));
        }
        return Ok(HomeTransfers.Dto(transfer));
    }

    [HttpPost("transfers/{id:guid}/receive", Name = "SyncReceiveTransfer")]
    public async Task<ActionResult<HomeTransferDto>> ReceiveTransfer(
        Guid id,
        ReceiveHomeTransferRequest request,
        [FromServices] HomeTransfers transfers,
        [FromServices] IInterHomeStockPoster poster,
        [FromServices] IStringLocalizer<ErrorMessages> localizer)
    {
        var transfer = await transfers.FindAsync(CurrentCompanyId, id, HttpContext.RequestAborted);
        if (transfer is null) return NotFound();
        if (transfer.DestinationHomeId != CurrentHomeId) return StatusCode(StatusCodes.Status403Forbidden, Refusal(StatusCodes.Status403Forbidden, HomeTransfers.NotYourHome, localizer));
        if (transfer.State != HomeTransferState.Shipped) return Conflict(Refusal(StatusCodes.Status409Conflict, HomeTransfers.StateInvalid, localizer));
        var lines = request.Lines ?? [];
        if (lines.Count is 0 or > HomeTransfers.MaxLines
            || lines.Any(l => l is null || l.ItemId == Guid.Empty || !HomeTransfers.ValidQuantity(l.Quantity, true) || HomeTransfers.Lot(l.LotNumber) is { Length: > 64 }))
        {
            return BadRequest(Refusal(StatusCodes.Status400BadRequest, HomeTransfers.LinesInvalid, localizer));
        }
        var received = lines.Select(l => new HomeTransferLine
        {
            Id = Guid.CreateVersion7(), TransferId = transfer.Id, ItemId = l.ItemId, LotNumber = HomeTransfers.Lot(l.LotNumber), Quantity = l.Quantity,
        }).ToList();
        try
        {
            await poster.PostInAsync(CurrentCompanyId, transfer, received, HttpContext.RequestAborted);
        }
        catch (InterHomeTransferUnavailableException)
        {
            return Conflict(Refusal(StatusCodes.Status409Conflict, UnavailableInterHomeStockPoster.Code, localizer));
        }
        return Ok(HomeTransfers.Dto(transfer));
    }

    private Guid CurrentCompanyId => Guid.Parse(User.FindFirstValue(HomeTokenAuthenticationHandler.CompanyIdClaim)!);

    private ActionResult Failed(TransferOutcome outcome, IStringLocalizer<ErrorMessages> localizer) =>
        outcome.Code is null ? StatusCode(outcome.Status) : StatusCode(outcome.Status, Refusal(outcome.Status, outcome.Code, localizer));
}
