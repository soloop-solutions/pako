using Microsoft.AspNetCore.Mvc;
using Sef.Contracts;

namespace Sef.Cloud.Controllers;

[ApiController]
[Route("v1")]
public class TenantController(ICredentialScope credential) : ControllerBase
{
    [HttpGet("tenant")]
    [ProducesResponseType<TenantResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status401Unauthorized)]
    public IActionResult Get() => Ok(new TenantResponse(credential.TenantId, credential.RegisterId));
}
