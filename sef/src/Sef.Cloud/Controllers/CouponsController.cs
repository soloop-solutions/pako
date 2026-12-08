using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Mvc;
using Sef.Cloud.Data;
using Sef.Cloud.Services;
using Sef.Contracts;

namespace Sef.Cloud.Controllers;

[ApiController]
[Route("v1")]
public class CouponsController(ITenantAccessor tenant, CouponService coupons, RegisterStore registers, CouponDispatcher dispatcher) : ControllerBase
{
    [HttpPost("coupons")]
    [ProducesResponseType<CouponResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<CouponResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Issue([FromBody] IssueCouponRequest request, CancellationToken ct)
    {
        var (response, replayed) = await coupons.IssueAsync(tenant.TenantId, request, ct);
        return replayed ? Ok(response) : StatusCode(StatusCodes.Status201Created, response);
    }

    [HttpGet("coupons/{id:guid}")]
    [ProducesResponseType<CouponResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCoupon(Guid id, CancellationToken ct) =>
        await coupons.FindAsync(tenant.TenantId, id, ct) is { } coupon
            ? Ok(coupon)
            : NotFound(new ProblemResponse(ProblemCodes.NotFound, "The coupon does not exist."));

    [HttpPost("coupons/{id:guid}/retry")]
    [ProducesResponseType<CouponResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Retry(Guid id, CancellationToken ct) => Ok(await dispatcher.RetryAsync(tenant.TenantId, id, ct));

    [HttpGet("registers")]
    [ProducesResponseType<RegisterResponse[]>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListRegisters(CancellationToken ct)
    {
        var list = await registers.ListAsync(tenant.TenantId, ct);
        return Ok(list.Select(r => ToResponse(r, registers.KeyAvailable(r))).ToArray());
    }

    [HttpPost("registers")]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status201Created)]
    public IActionResult CreateRegister([FromBody] CreateRegisterRequest request) => NotBuilt();

    [HttpPost("registers/{id:guid}/verify")]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status200OK)]
    public IActionResult Verify(Guid id) => NotBuilt();

    [HttpPost("registers/{id:guid}/onboard")]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status200OK)]
    public IActionResult Onboard(Guid id) => NotBuilt();

    [HttpPut("registers/{id:guid}/certificate")]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status200OK)]
    public IActionResult UploadCertificate(Guid id, [FromBody] UploadCertificateRequest request) => NotBuilt();

    private ObjectResult NotBuilt()
    {
        _ = tenant.TenantId;
        return StatusCode(StatusCodes.Status501NotImplemented, new ProblemResponse("NotImplemented", "This endpoint is not available yet."));
    }

    private static RegisterResponse ToResponse(SefRegister r, bool keyAvailable)
    {
        string? subject = null;
        DateTimeOffset? notAfter = null;
        if (!string.IsNullOrEmpty(r.CertificatePem))
        {
            try
            {
                using var certificate = X509Certificate2.CreateFromPem(r.CertificatePem);
                subject = certificate.Subject;
                notAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero);
            }
            catch (CryptographicException)
            {
            }
        }
        return new RegisterResponse(r.Id, r.Branch, r.Pos, subject, notAfter, keyAvailable, r.IsActive);
    }
}
