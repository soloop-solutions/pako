using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Api.Services.Sync;
using Pako.Infrastructure;

namespace Pako.Api.Controllers;

[ApiController]
[Route("api/desktop/sync")]
[Authorize]
public class DesktopSyncController : ControllerBase
{
    [HttpGet("status", Name = "DesktopSyncStatus")]
    public Task<ActionResult<DesktopSyncStatusResponse>> StatusStub() =>
        Task.FromResult<ActionResult<DesktopSyncStatusResponse>>(Ok(new DesktopSyncStatusResponse(
            true,
            Guid.Parse("5e7f0000-0000-4000-8000-000000000001"),
            "https://app.pako.example",
            Guid.Parse("66660000-0000-4000-8000-000000000001"),
            118,
            3,
            new DateTimeOffset(2026, 12, 9, 7, 40, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 9, 7, 59, 0, TimeSpan.Zero),
            null,
            0,
            0)));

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
