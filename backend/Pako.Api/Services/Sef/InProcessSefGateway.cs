using Sef.Fiscal.Xk.Issuing;

namespace Pako.Api.Services.Sef;

public sealed class InProcessSefGateway(CouponIssuer issuer) : ISefGateway
{
    public bool HoldsKeysLocally => true;

    public Task<IssuedCoupon> IssueAsync(SefIssue issue, CancellationToken ct) =>
        issuer.IssueAsync(issue.Request, issue.Key ?? throw new InvalidOperationException("The in-process SEF gateway needs the signing key."), ct);
}
