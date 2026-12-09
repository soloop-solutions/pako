using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Pako.Api.Auth;
using Pako.Api.Contracts;
using Pako.Api.Services.Sync;
using Pako.Api.Sync;

namespace Pako.Api.Controllers;

[ApiController]
[Route("api/sync")]
[Authorize(AuthenticationSchemes = HomeTokenAuthenticationHandler.SchemeName, Policy = HomeTokenAuthenticationHandler.Policy)]
[HomeScope]
public class SyncController : ControllerBase
{
    private static readonly Guid HomeId = Guid.Parse("5e7f0000-0000-4000-8000-000000000001");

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
