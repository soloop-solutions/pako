using Sef.Client;
using Sef.Contracts;
using Sef.Fiscal.Xk.Atk;
using Sef.Fiscal.Xk.Issuing;

namespace Pako.Api.Services.Sef;

public sealed class ShadowSefGateway(InProcessSefGateway primary, SefClient client, ILogger<ShadowSefGateway> logger) : ISefGateway
{
    public static readonly TimeSpan ShadowTimeout = TimeSpan.FromSeconds(5);
    public const string KeyPrefix = "shadow:";

    public bool HoldsKeysLocally => true;

    public Task LastShadow { get; private set; } = Task.CompletedTask;

    public async Task<IssuedCoupon> IssueAsync(SefIssue issue, CancellationToken ct)
    {
        var issued = await primary.IssueAsync(issue, ct);
        var request = HttpSefGateway.ToContract(issue.Request, KeyPrefix + issue.IdempotencyKey, CouponKind.Training, 0);
        LastShadow = Task.Run(() => ShadowAsync(request, issue.OrderId, issued), CancellationToken.None);
        return issued;
    }

    private async Task ShadowAsync(IssueCouponRequest request, Guid? orderId, IssuedCoupon authoritative)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ShadowTimeout);
            var shadow = (await client.IssueCouponAsync(request, timeout.Token)).Coupon;
            var differing = Differences(authoritative.Details, shadow.Details);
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

    private static List<string> Differences(string authoritativeDetails, string shadowDetails)
    {
        var a = PosCoupon.Parser.ParseFrom(Convert.FromBase64String(authoritativeDetails));
        var b = PosCoupon.Parser.ParseFrom(Convert.FromBase64String(shadowDetails));
        var fields = new List<string>();
        if (!a.Items.Equals(b.Items)) fields.Add(nameof(PosCoupon.Items));
        if (!a.Payments.Equals(b.Payments)) fields.Add(nameof(PosCoupon.Payments));
        if (a.Total != b.Total) fields.Add(nameof(PosCoupon.Total));
        if (!a.TaxGroups.Equals(b.TaxGroups)) fields.Add(nameof(PosCoupon.TaxGroups));
        if (a.TotalTax != b.TotalTax) fields.Add(nameof(PosCoupon.TotalTax));
        if (a.TotalNoTax != b.TotalNoTax) fields.Add(nameof(PosCoupon.TotalNoTax));
        if (a.TotalDiscount != b.TotalDiscount) fields.Add(nameof(PosCoupon.TotalDiscount));
        return fields;
    }
}
