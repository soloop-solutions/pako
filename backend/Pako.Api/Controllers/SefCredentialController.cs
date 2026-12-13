using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Services.Fiscal;
using Pako.Api.Services.Sef;
using Pako.Infrastructure;
using Sef.Client;

namespace Pako.Api.Controllers;

[ApiController]
[Route("api/companies/{companyId:guid}/pos/sef-credential")]
[Authorize]
[RequirePlatformAdmin]
public class SefCredentialController(PakoDbContext db, SefCredentialStore credentials, IStringLocalizer<ErrorMessages> localizer,
    ILogger<SefCredentialController> logger) : ControllerBase
{
    private const string EntityType = "SefCredential";

    private Guid CurrentUserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet(Name = "GetSefCredential")]
    public async Task<ActionResult<SefCredentialResponse>> Get(Guid companyId, [FromServices] SefModeOptions? sefMode = null) =>
        sefMode?.Mode == SefMode.Local
            ? Ok(new SefCredentialResponse(true))
            : Ok(await credentials.FindAsync(companyId, HttpContext.RequestAborted) is { } c
                ? new SefCredentialResponse(true, c.TenantId, c.SetAt)
                : new SefCredentialResponse(false));

    [HttpPut(Name = "SaveSefCredential")]
    [ProducesResponseType(typeof(SefCredentialResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(string), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(string), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(string), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<SefCredentialResponse>> Put(Guid companyId, SaveSefCredentialRequest request,
        [FromServices] SefClientFactory? sefClients = null, [FromServices] SefModeOptions? sefMode = null)
    {
        if (sefMode?.Mode == SefMode.Local) return Conflict(localizer["PosSefCredentialLocal"].Value);
        if (!await db.Companies.AnyAsync(c => c.Id == companyId, HttpContext.RequestAborted)) return NotFound();
        if (!SefCredentialStore.IsWellFormed(request.Token?.Trim())) return BadRequest(localizer["PosSefCredentialRefused"].Value);
        var token = request.Token!.Trim();
        if (sefClients is null)
        {
            logger.LogError("The SEF credential of company {CompanyId} was not checked: Sef:Mode is InProcess, no SEF is configured", companyId);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, localizer["PosSefOnboardingUnavailable"].Value);
        }

        Sef.Contracts.TenantResponse tenant;
        try
        {
            tenant = await sefClients.ForToken(token).GetTenantAsync(HttpContext.RequestAborted);
        }
        catch (SefProblemException ex) when (ex.Status < 500)
        {
            logger.LogWarning("The SEF refused the credential offered for company {CompanyId}: {Code} ({Status})", companyId, ex.Code, ex.Status);
            return BadRequest(localizer["PosSefCredentialRefused"].Value);
        }
        catch (Exception ex) when (ex is SefProblemException or SefUnavailableException)
        {
            logger.LogWarning("The SEF could not be reached to check the credential of company {CompanyId}: {Error}", companyId, ex.GetType().Name);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, localizer["PosSefOnboardingUnavailable"].Value);
        }
        if (tenant.TenantId != companyId)
        {
            logger.LogError("A SEF credential of tenant {TenantId} was offered for company {CompanyId}; it was not stored", tenant.TenantId, companyId);
            return Conflict(localizer["PosSefCredentialTenantMismatch"].Value);
        }
        if (tenant.RegisterId is not null)
        {
            logger.LogWarning("A register-scoped SEF credential was offered for company {CompanyId}; it was not stored", companyId);
            return BadRequest(localizer["PosSefCredentialRefused"].Value);
        }

        Domain.Pos.SefCredential saved;
        try
        {
            saved = await credentials.SetAsync(companyId, token, tenant.TenantId, CurrentUserId, DateTime.UtcNow, HttpContext.RequestAborted);
        }
        catch (FiscalKeyNotConfiguredException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, localizer["PosFiscalKeyUnavailable"].Value);
        }
        AuditController.Stage(db, companyId, EntityType, companyId.ToString(), "SefCredentialSet", CurrentUserId.ToString(), $"tenantId={tenant.TenantId}");
        await db.SaveChangesAsync();
        logger.LogInformation("SEF credential set for company {CompanyId}", companyId);
        return Ok(new SefCredentialResponse(true, saved.TenantId, saved.SetAt));
    }

    [HttpDelete(Name = "DeleteSefCredential")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(string), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(Guid companyId, [FromServices] SefModeOptions? sefMode = null)
    {
        if (sefMode?.Mode == SefMode.Local) return Conflict(localizer["PosSefCredentialLocal"].Value);
        if (await credentials.RemoveAsync(companyId, HttpContext.RequestAborted))
        {
            AuditController.Stage(db, companyId, EntityType, companyId.ToString(), "SefCredentialCleared", CurrentUserId.ToString());
            await db.SaveChangesAsync();
            logger.LogInformation("SEF credential cleared for company {CompanyId}", companyId);
        }
        return NoContent();
    }
}
