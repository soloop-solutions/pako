using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Sef.Contracts;
using Sef.Core;
using Sef.Core.Issuing;
using Sef.Core.Sending;

namespace Sef.Hosting.Controllers;

[ApiController]
[Route("v1")]
public class CouponsController(ICredentialScope tenant, CouponService coupons, CouponDispatcher dispatcher) : ControllerBase
{
    [HttpPost("coupons")]
    [ProducesResponseType<CouponResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<CouponResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Issue([FromBody] IssueCouponRequest request, CancellationToken ct)
    {
        tenant.RequireRegister(request.RegisterId);
        var (response, replayed) = await coupons.IssueAsync(tenant.TenantId, request, ct);
        return replayed ? Ok(response) : StatusCode(StatusCodes.Status201Created, response);
    }

    [HttpGet("coupons")]
    [ProducesResponseType<CouponListResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> List([FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] int page = 1,
        [FromQuery] int pageSize = CouponService.DefaultListPageSize, CancellationToken ct = default) =>
        Ok(await coupons.ListAsync(tenant.TenantId, tenant.RegisterId, from, to, page, pageSize, ct));

    [HttpGet("coupons/rejected")]
    [ProducesResponseType<RejectedCouponListResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Rejected(CancellationToken ct) =>
        Ok(await dispatcher.ListRejectedAsync(tenant.TenantId, tenant.RegisterId, ct));

    [HttpGet("coupons/{id:guid}")]
    [ProducesResponseType<CouponResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCoupon(Guid id, CancellationToken ct) =>
        await coupons.FindAsync(tenant.TenantId, id, tenant.RegisterId, ct) is { } coupon
            ? Ok(coupon)
            : NotFound(new ProblemResponse(ProblemCodes.NotFound, "The coupon does not exist."));

    [HttpGet("coupons/by-key/{idempotencyKey}")]
    [ProducesResponseType<CouponResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCouponByKey(string idempotencyKey, CancellationToken ct) =>
        await coupons.FindByKeyAsync(tenant.TenantId, idempotencyKey, tenant.RegisterId, ct) is { } coupon
            ? Ok(coupon)
            : NotFound(new ProblemResponse(ProblemCodes.NotFound, "The coupon does not exist."));

    [HttpPost("coupons/{id:guid}/retry")]
    [ProducesResponseType<CouponResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemResponse>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Retry(Guid id, CancellationToken ct) => Ok(await dispatcher.RetryAsync(tenant.TenantId, id, tenant.RegisterId, ct));
}
