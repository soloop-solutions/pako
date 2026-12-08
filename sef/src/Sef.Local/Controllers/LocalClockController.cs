using Microsoft.AspNetCore.Mvc;
using Sef.Contracts;
using Sef.Core;
using Sef.Core.Signing;
using Sef.Core.Store;
using Sef.Hosting;
using Sef.Local.Data;

namespace Sef.Local.Controllers;

[ApiController]
[Route("v1/local/clock")]
public class LocalClockController(LocalDbContext db, ICredentialScope credential, ClockGuard guard, TimeProvider clock) : ControllerBase
{
    [HttpPost("acknowledge")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Acknowledge(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var tx = await db.Dialect.BeginWriteAsync(db, ct);
        db.AuditEvents.Add(new SefAuditEvent
        {
            Id = Guid.NewGuid(), TenantId = credential.TenantId, CredentialId = credential.CredentialId, Kind = AuditKinds.ClockAcknowledged,
            At = now.UtcDateTime, Detail = $"Operator acknowledged the computer clock as correct at {now:yyyy-MM-dd HH:mm:ss} UTC.",
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        guard.Acknowledge(credential.TenantId);
        return NoContent();
    }
}
