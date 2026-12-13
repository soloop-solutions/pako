using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Sef.Contracts;
using Sef.Core;
using Sef.Core.Sending;
using Sef.Core.Store;

namespace Sef.Hosting.Controllers;

[ApiController]
[Route("v1")]
public class OutboxController(ICredentialScope tenant, SefStoreContext db, TimeProvider clock) : ControllerBase
{
    [HttpGet("outbox/status")]
    [ProducesResponseType<OutboxStatusResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Status(CancellationToken ct) =>
        Ok(await DeadlineWatch.StatusAsync(db, tenant.TenantId, tenant.RegisterId, clock.GetUtcNow().UtcDateTime, ct));
}
