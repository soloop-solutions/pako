using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Sef.Contracts;
using Sef.Core;
using Sef.Core.Issuing;
using Sef.Core.Onboarding;
using Sef.Core.Store;

namespace Sef.Hosting.Controllers;

[ApiController]
[Route("v1")]
public class RegistersController(ICredentialScope tenant, OnboardingService onboarding, RegisterStore registers) : ControllerBase
{
    [HttpGet("registers")]
    [ProducesResponseType<RegisterResponse[]>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListRegisters(CancellationToken ct)
    {
        var list = await registers.ListAsync(tenant.TenantId, tenant.RegisterId, ct);
        return Ok(list.Select(ToResponse).ToArray());
    }

    [HttpPost("registers")]
    [Authorize(Policy = SefPolicies.TenantWide)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateRegister([FromBody] CreateRegisterRequest request, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, ToResponse(await onboarding.CreateAsync(tenant.TenantId, request, ct)));

    [HttpPost("registers/{id:guid}/verify")]
    [Authorize(Policy = SefPolicies.TenantWide)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<VerifyRegisterResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Verify(Guid id, CancellationToken ct) => Ok(await onboarding.VerifyAsync(tenant.TenantId, id, ct));

    [HttpPost("registers/{id:guid}/onboard")]
    [Authorize(Policy = SefPolicies.TenantWide)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Onboard(Guid id, [FromBody] OnboardRegisterRequest request, CancellationToken ct) =>
        Ok(ToResponse(await onboarding.OnboardAsync(tenant.TenantId, id, request, ct)));

    [HttpPut("registers/{id:guid}/certificate")]
    [Authorize(Policy = SefPolicies.TenantWide)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> UploadCertificate(Guid id, [FromBody] UploadCertificateRequest request, CancellationToken ct) =>
        Ok(ToResponse(await onboarding.UploadCertificateAsync(tenant.TenantId, id, request, ct)));

    [HttpPut("registers/{id:guid}/numbering-floor")]
    [Authorize(Policy = SefPolicies.TenantWide)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetNumberingFloor(Guid id, [FromBody] NumberingFloorRequest request, CancellationToken ct) =>
        Ok(ToResponse(await onboarding.SetNumberingFloorAsync(tenant.TenantId, id, request, ct)));

    private RegisterResponse ToResponse(SefRegister r)
    {
        string? subject = null;
        string? thumbprint = null;
        string? pem = null;
        DateTimeOffset? notAfter = null;
        if (!string.IsNullOrEmpty(r.CertificatePem))
        {
            try
            {
                using var certificate = X509Certificate2.CreateFromPem(r.CertificatePem);
                subject = certificate.Subject;
                thumbprint = certificate.Thumbprint;
                notAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero);
                pem = certificate.ExportCertificatePem();
            }
            catch (CryptographicException)
            {
            }
        }
        return new RegisterResponse(r.Id, r.Branch, r.Pos, subject, notAfter, registers.KeyAvailable(r), r.IsActive, thumbprint, pem,
            r.CouponIdFloor, r.DailyNumberFloor, r.DailyNumberFloorDate);
    }
}
