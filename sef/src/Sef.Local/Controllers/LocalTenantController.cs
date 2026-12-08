using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sef.Contracts;
using Sef.Core;
using Sef.Core.Store;
using Sef.Hosting;
using Sef.Local.Data;

namespace Sef.Local.Controllers;

[ApiController]
[Route("v1/local")]
public class LocalTenantController(LocalDbContext db, ICredentialScope credential, TimeProvider clock) : ControllerBase
{
    [HttpPut("tenant")]
    [ProducesResponseType<TenantResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Bind([FromBody] LocalTenantRequest request, CancellationToken ct)
    {
        if (request.TenantId == Guid.Empty) throw new SefProblemException(ProblemCodes.Validation, 400, "TenantId is required.");
        await using var tx = await db.Dialect.BeginWriteAsync(db, ct);
        var settings = await db.Settings.SingleAsync(ct);
        if (settings.TenantId is { } bound)
        {
            if (bound != request.TenantId) throw new SefProblemException(ProblemCodes.TenantTaken, 409, "This installation is bound to another tenant.");
            return Ok(new TenantResponse(bound, null));
        }
        var now = clock.GetUtcNow().UtcDateTime;
        settings.TenantId = request.TenantId;
        settings.BoundAt = now;
        db.AuditEvents.Add(new SefAuditEvent
        {
            Id = Guid.NewGuid(), TenantId = request.TenantId, CredentialId = credential.CredentialId, Kind = AuditKinds.TenantBound,
            At = now, Detail = $"Installation bound to tenant {request.TenantId:D}.",
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Ok(new TenantResponse(request.TenantId, null));
    }
}
