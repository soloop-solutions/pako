using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Services.Sef;

namespace Pako.Api.Controllers;

[ApiController]
[Route("api/companies/{companyId:guid}/pos/sef")]
[Authorize]
[RequirePlatformAdmin]
public class SefShadowController(SefShadowSummary summary, IStringLocalizer<ErrorMessages> localizer, TimeProvider clock) : ControllerBase
{
    [HttpGet("shadow-summary", Name = "GetSefShadowSummary")]
    [ProducesResponseType(typeof(List<SefShadowDayResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(string), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<List<SefShadowDayResponse>>> Summary(Guid companyId, [FromQuery] int days = 7)
    {
        if (days is < 1 or > SefShadowSummary.MaxDays) return BadRequest(localizer["PosSefShadowSummaryDays"].Value);
        var rows = await summary.DailyAsync(companyId, days, clock.GetUtcNow().UtcDateTime, HttpContext.RequestAborted);
        return Ok(rows.Select(d => new SefShadowDayResponse(d.Date, d.Matched, d.Mismatch, d.Failed)).ToList());
    }
}
