using Pako.Api.Services.Fiscal;
using Pako.Domain.Pos;
using Pako.Infrastructure;
using Sef.Contracts;
using Sef.Fiscal.Xk.Atk;
using Sef.Fiscal.Xk.Issuing;

namespace Pako.Api.Services.Sef;

public sealed class ShadowSefGateway(InProcessSefGateway primary, IServiceScopeFactory scopes, ILogger<ShadowSefGateway> logger) : ISefGateway
{
    public static readonly TimeSpan ShadowTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RecordTimeout = TimeSpan.FromSeconds(5);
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
        using (ExecutionContext.SuppressFlow())
        {
            LastShadow = Task.Run(() => ShadowAsync(issue, sefRegisterId, issued), CancellationToken.None);
        }
        return issued;
    }

    private async Task ShadowAsync(SefIssue issue, Guid sefRegisterId, IssuedCoupon authoritative)
    {
        var companyId = issue.Request.CompanyId;
        string outcome;
        string? fields = null;
        AsyncServiceScope scope;
        try
        {
            scope = scopes.CreateAsyncScope();
        }
        catch (Exception ex)
        {
            logger.LogWarning("SefShadowFailed for order {OrderId}: {Error}", issue.OrderId, ex.GetType().Name);
            return;
        }
        await using (scope)
        {
            try
            {
                using var timeout = new CancellationTokenSource(ShadowTimeout);
                var client = await scope.ServiceProvider.GetRequiredService<SefClientFactory>().ForCompanyAsync(companyId, timeout.Token);
                var request = HttpSefGateway.ToContract(issue.Request, sefRegisterId, KeyPrefix + issue.IdempotencyKey, CouponKind.Training, 0);
                var shadow = (await client.IssueCouponAsync(request, timeout.Token)).Coupon;
                var differing = SefCouponComparison.Differences(SefCouponComparison.Decode(authoritative.Details), SefCouponComparison.Decode(shadow.Details))
                    .Except(NotCompared).ToList();
                outcome = differing.Count == 0 ? SefShadowOutcome.Matched : SefShadowOutcome.Mismatch;
                if (differing.Count > 0)
                {
                    fields = string.Join(",", differing);
                    logger.LogWarning("SefShadowMismatch for order {OrderId}: {Fields}", issue.OrderId, string.Join(", ", differing));
                }
            }
            catch (Exception ex) when (ex is SefCredentialMissingException or FiscalKeyNotConfiguredException or FiscalKeyUnreadableException)
            {
                (outcome, fields) = (SefShadowOutcome.Failed, ex.GetType().Name);
                logger.LogInformation("SefShadowSkipped for order {OrderId}: company {CompanyId} has no usable SEF credential ({Error})", issue.OrderId, companyId, fields);
            }
            catch (Exception ex)
            {
                (outcome, fields) = (SefShadowOutcome.Failed, ex.GetType().Name);
                logger.LogWarning("SefShadowFailed for order {OrderId}: {Error}", issue.OrderId, fields);
            }
            await RecordAsync(scope.ServiceProvider, companyId, issue.OrderId, outcome, fields);
        }
    }

    private async Task RecordAsync(IServiceProvider services, Guid companyId, Guid? orderId, string outcome, string? fields)
    {
        try
        {
            using var timeout = new CancellationTokenSource(RecordTimeout);
            var db = services.GetRequiredService<PakoDbContext>();
            db.SefShadowResults.Add(new SefShadowResult
            {
                Id = Guid.NewGuid(), CompanyId = companyId, OrderId = orderId ?? Guid.Empty, Outcome = outcome, Fields = fields, At = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning("SefShadowNotRecorded for order {OrderId}: {Error}", orderId, ex.GetType().Name);
        }
    }
}
