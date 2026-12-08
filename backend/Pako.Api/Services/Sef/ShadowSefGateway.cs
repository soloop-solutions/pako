using Pako.Api.Services.Fiscal;
using Sef.Client;
using Sef.Contracts;
using Sef.Fiscal.Xk.Atk;
using Sef.Fiscal.Xk.Issuing;

namespace Pako.Api.Services.Sef;

public sealed class ShadowSefGateway(InProcessSefGateway primary, SefClientFactory clients, ILogger<ShadowSefGateway> logger) : ISefGateway
{
    public static readonly TimeSpan ShadowTimeout = TimeSpan.FromSeconds(5);
    public const string KeyPrefix = "shadow:";
    private static readonly string[] NotCompared = [nameof(PosCoupon.Type), nameof(PosCoupon.BranchId), nameof(PosCoupon.PosId), nameof(PosCoupon.ReferenceNo)];

    public bool HoldsKeysLocally => true;

    public Task LastShadow { get; private set; } = Task.CompletedTask;

    public async Task<IssuedCoupon> IssueAsync(SefIssue issue, CancellationToken ct)
    {
        var issued = await primary.IssueAsync(issue, ct);
        if (issue.SefRegisterId is not { } sefRegisterId)
        {
            logger.LogDebug("Shadow skipped for order {OrderId}: register {RegisterId} is not linked to the SEF", issue.OrderId, issue.Request.RegisterId);
            return issued;
        }
        SefClient client;
        try
        {
            client = await clients.ForCompanyAsync(issue.Request.CompanyId, ct);
        }
        catch (Exception ex) when (ex is SefCredentialMissingException or FiscalKeyNotConfiguredException or FiscalKeyUnreadableException)
        {
            logger.LogWarning("SefShadowSkipped for order {OrderId}: company {CompanyId} has no usable SEF credential ({Error})", issue.OrderId, issue.Request.CompanyId,
                ex.GetType().Name);
            return issued;
        }
        var request = HttpSefGateway.ToContract(issue.Request, sefRegisterId, KeyPrefix + issue.IdempotencyKey, CouponKind.Training, 0);
        LastShadow = Task.Run(() => ShadowAsync(client, request, issue.OrderId, issued), CancellationToken.None);
        return issued;
    }

    private async Task ShadowAsync(SefClient client, IssueCouponRequest request, Guid? orderId, IssuedCoupon authoritative)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ShadowTimeout);
            var shadow = (await client.IssueCouponAsync(request, timeout.Token)).Coupon;
            var differing = SefCouponComparison.Differences(SefCouponComparison.Decode(authoritative.Details), SefCouponComparison.Decode(shadow.Details))
                .Except(NotCompared).ToList();
            if (differing.Count > 0)
            {
                logger.LogWarning("SefShadowMismatch for order {OrderId}: {Fields}", orderId, string.Join(", ", differing));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning("SefShadowFailed for order {OrderId}: {Error}", orderId, ex.GetType().Name);
        }
    }
}
