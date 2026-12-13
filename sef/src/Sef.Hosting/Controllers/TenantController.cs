using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Sef.Contracts;
using Sef.Core;

namespace Sef.Hosting.Controllers;

[ApiController]
[Route("v1")]
public class TenantController(ICredentialScope credential) : ControllerBase
{
    [HttpGet("tenant")]
    [ProducesResponseType<TenantResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status401Unauthorized)]
    public IActionResult Get() => Ok(new TenantResponse(credential.TenantId, credential.RegisterId));
}
