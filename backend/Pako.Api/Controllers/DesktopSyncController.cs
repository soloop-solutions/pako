using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Api.Services.Sync;
using Pako.Api.Sync;
using Pako.Domain.Inventory;
using Pako.Infrastructure;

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
    public IActionResult CheckpointStub() => NoContent();

    [HttpPost("rebase", Name = "DesktopSyncRebase")]
    public IActionResult RebaseStub() => NoContent();
}
