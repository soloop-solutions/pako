using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Pako.Api.Contracts;
using Pako.Api.Services.Sync;
using Pako.Api.Sync;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Infrastructure;
using Pako.Infrastructure.Sync;

namespace Pako.Api.Controllers;

[ApiController]
[Route("api/desktop/sync")]
[Authorize]
public class DesktopSyncController : ControllerBase
{
    [HttpGet("status", Name = "DesktopSyncStatus")]
    public async Task<ActionResult<DesktopSyncStatusResponse>> Status([FromServices] PakoDbContext db, [FromServices] SyncOptions options)
    {
        var link = options.Paired ? await db.SyncLinks.AsNoTracking().SingleOrDefaultAsync() : null;
        if (link is null) return Ok(new DesktopSyncStatusResponse(false, null, null, null, 0, 0, null, null, null, 0, 0));

        var unsent = db.SyncOutbox.AsNoTracking().Where(r => r.AckedAt == null && r.SupersededAt == null);
        var count = await unsent.CountAsync();
        var oldest = await unsent.MinAsync(r => (DateTimeOffset?)r.CreatedAt);
        var lastAcked = await db.SyncOutbox.AsNoTracking()
            .Where(r => r.EpochId == link.CurrentEpochId && r.AckedAt != null).MaxAsync(r => r.Seq) ?? 0;

        var homed = db.WarehouseHomes.Where(h => h.HomeId == link.HomeId).Select(h => h.WarehouseId);
        var unhomed = db.StockLocations
            .Where(l => l.WarehouseId != null && !homed.Contains(l.WarehouseId.Value)
                && (l.Usage == LocationUsage.Internal || l.Usage == LocationUsage.Transit))
            .Select(l => l.Id);
        var since = link.PairedAt.UtcDateTime;
        var movesUnhomed = await db.StockMoves.AsNoTracking()
            .CountAsync(m => m.CompanyId == link.LocalCompanyId && m.CreatedAt >= since && m.Kind != StockMoveKind.Revaluation
                && (unhomed.Contains(m.FromLocationId) || unhomed.Contains(m.ToLocationId)));

        return Ok(new DesktopSyncStatusResponse(
            true,
            link.HomeId,
            link.CloudUrl,
            link.CurrentEpochId,
            lastAcked,
            count,
            oldest,
            link.LastAckAt,
            link.LastError,
            HeldRows(link.HeldMasterItems),
            movesUnhomed));
    }

    private static int HeldRows(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.GetArrayLength() : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    [AllowAnonymous]
    [HttpPost("after-restore", Name = "DesktopSyncAfterRestore")]
    public async Task<IActionResult> AfterRestore([FromServices] PakoDbContext db)
    {
        await db.SyncLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.NewEpochReason, HomeEpochs.Restore));
        return NoContent();
    }

    [HttpPost("checkpoint", Name = "DesktopSyncCheckpoint")]
    public async Task<IActionResult> Checkpoint(
        [FromServices] PakoDbContext db, [FromServices] SyncOptions options, [FromServices] IStringLocalizer<ErrorMessages> localizer)
    {
        if (await RefuseUnlessAdminAsync(db, options, localizer) is { } refusal) return refusal;
        if (await CheckpointJob.RequestAsync(db, null, HttpContext.RequestAborted))
        {
            HttpContext.RequestServices.GetService<ISyncCaptureSignal>()?.Notify();
        }
        return NoContent();
    }

    [HttpPost("rebase", Name = "DesktopSyncRebase")]
    public async Task<IActionResult> Rebase(
        [FromServices] PakoDbContext db,
        [FromServices] SyncOptions options,
        [FromServices] IServiceScopeFactory scopes,
        [FromServices] IStringLocalizer<ErrorMessages> localizer)
    {
        if (await RefuseUnlessAdminAsync(db, options, localizer) is { } refusal) return refusal;
        await using (var gate = await SyncUploader.UploadGate.TryEnterAsync(db.Database.GetConnectionString()!, options.HomeId!.Value, HttpContext.RequestAborted))
        {
            if (gate is null)
            {
                var problem = new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = localizer[SyncUploader.Busy].Value };
                problem.Extensions["code"] = SyncUploader.Busy;
                return Conflict(problem);
            }
            using var scope = scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<HomeEpochs>().OpenAsync(HomeEpochs.Manual);
        }
        HttpContext.RequestServices.GetService<ISyncCaptureSignal>()?.Notify();
        return NoContent();
    }

    private static readonly MembershipRole[] AdminRoles = [MembershipRole.FirmAdmin, MembershipRole.ClientAdmin];

    private async Task<IActionResult?> RefuseUnlessAdminAsync(PakoDbContext db, SyncOptions options, IStringLocalizer<ErrorMessages> localizer)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Unauthorized();
        var link = options.Paired ? await db.SyncLinks.AsNoTracking().SingleOrDefaultAsync() : null;
        if (link is null)
        {
            var problem = new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = localizer["SyncNotPaired"].Value };
            problem.Extensions["code"] = "SyncNotPaired";
            return Conflict(problem);
        }

        var companyId = link.LocalCompanyId;
        var firmId = await db.Companies.AsNoTracking().Where(c => c.Id == companyId).Select(c => c.FirmId).SingleOrDefaultAsync();
        var admin = await db.Memberships.AsNoTracking().AnyAsync(m => m.UserId == userId && m.IsActive && AdminRoles.Contains(m.Role)
            && (m.CompanyId == companyId || (firmId != null && m.FirmId == firmId)));
        return admin ? null : Forbid();
    }
}
