using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Services.Sync;
using Pako.Infrastructure.Sync;

namespace Pako.Api.Controllers;

[ApiController]
[Route("api/companies/{companyId:guid}/sync/pilot")]
[Authorize]
public class SyncPilotController : ControllerBase
{
    [HttpPost("plan", Name = "SyncPilotPlan")]
    [RequireCompanyAccess(adminOnly: true)]
    public async Task<ActionResult<PilotPlanResponse>> Plan(
        Guid companyId,
        PilotPlanRequest request,
        [FromServices] PilotMigration pilot,
        [FromServices] ISyncSide side,
        [FromServices] IStringLocalizer<ErrorMessages> localizer)
    {
        if (side is not CloudSyncSide) return NotFound();
        return Result(await pilot.PlanAsync(companyId, request, HttpContext.RequestAborted), localizer);
    }

    [HttpPost("apply", Name = "SyncPilotApply")]
    [RequireCompanyAccess(adminOnly: true)]
    public async Task<ActionResult<PilotApplyResponse>> Apply(
        Guid companyId,
        PilotPlanRequest request,
        [FromServices] PilotMigration pilot,
        [FromServices] ISyncSide side,
        [FromServices] IStringLocalizer<ErrorMessages> localizer)
    {
        if (side is not CloudSyncSide) return NotFound();
        return Result(await pilot.ApplyAsync(companyId, request, CurrentUserId, HttpContext.RequestAborted), localizer);
    }

    [HttpPost("rollback", Name = "SyncPilotRollback")]
    [RequireCompanyAccess(adminOnly: true)]
    public async Task<ActionResult<PilotRollbackResponse>> Rollback(
        Guid companyId,
        PilotRollbackRequest request,
        [FromServices] PilotMigration pilot,
        [FromServices] ISyncSide side,
        [FromServices] IStringLocalizer<ErrorMessages> localizer)
    {
        if (side is not CloudSyncSide) return NotFound();
        return Result(await pilot.RollbackAsync(companyId, request, CurrentUserId, HttpContext.RequestAborted), localizer);
    }

    private string? CurrentUserId => User.FindFirstValue(ClaimTypes.NameIdentifier);

    private ActionResult<T> Result<T>(PilotOutcome<T> outcome, IStringLocalizer<ErrorMessages> localizer)
    {
        if (outcome.Value is { } value) return Ok(value);
        var problem = new ProblemDetails { Status = outcome.Status, Title = localizer[outcome.Code!].Value };
        problem.Extensions["code"] = outcome.Code;
        if (outcome.Blockers is { Count: > 0 } blockers) problem.Extensions["blockers"] = blockers;
        return StatusCode(outcome.Status, problem);
    }
}
