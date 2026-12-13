using Microsoft.EntityFrameworkCore;
using Pako.Api.Services.Fiscal;
using Pako.Domain.Pos;
using Pako.Infrastructure;
using Sef.Client;
using Sef.Contracts;

namespace Pako.Api.Services.Sef;

public sealed class SefCouponSync(PakoDbContext db, SefClientFactory clients, TimeProvider clock, ILogger<SefCouponSync> logger)
{
    public const int BatchSize = 100;
    public const int AtkErrorMaxLength = 1000;
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MinimumAge = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(5);

    public async Task<(int Checked, int Accepted, int StillOpen)> RunAsync(Guid? companyId, int batch, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var issuedBefore = now - MinimumAge;
        var lease = now + ClaimLease;
        var allCompanies = companyId is null;
        var company = companyId ?? Guid.Empty;
        var claimed = await db.FiscalDocuments
            .FromSqlInterpolated($"""
                UPDATE fiscal_documents SET "NextRetryAt" = {lease}
                WHERE "Id" IN (
                    SELECT "Id" FROM fiscal_documents
                    WHERE "AtkStatus" = 'SefManaged' AND "IssuedAt" <= {issuedBefore}
                      AND ("NextRetryAt" IS NULL OR "NextRetryAt" <= {now})
                      AND ({allCompanies} OR "CompanyId" = {company})
                    ORDER BY "IssuedAt"
                    LIMIT {batch}
                    FOR UPDATE SKIP LOCKED)
                RETURNING *
                """)
            .ToListAsync(ct);
        if (claimed.Count == 0) return (0, 0, 0);

        var orderIds = claimed.Select(d => d.OrderId).ToList();
        var clientUuids = await db.PosOrders.AsNoTracking().Where(o => orderIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.ClientUuid, ct);

        int checkedCount = 0, accepted = 0, stillOpen = 0;
        foreach (var group in claimed.OrderBy(d => d.IssuedAt).GroupBy(d => d.CompanyId))
        {
            SefClient client;
            try
            {
                client = await clients.ForCompanyAsync(group.Key, ct);
            }
            catch (Exception ex) when (ex is SefCredentialMissingException or FiscalKeyNotConfiguredException or FiscalKeyUnreadableException)
            {
                logger.LogWarning("SefCouponSyncSkipped: company {CompanyId} has no usable SEF credential ({Error})", group.Key, ex.GetType().Name);
                continue;
            }

            foreach (var doc in group)
            {
                checkedCount++;
                var key = PosService.SefIdempotencyKey(doc.RegisterId, clientUuids[doc.OrderId], PosService.SefKind(doc.Type));
                CouponResponse coupon;
                try
                {
                    coupon = await client.GetCouponByKeyAsync(key, ct);
                }
                catch (SefProblemException ex) when (ex.Status == StatusCodes.Status404NotFound)
                {
                    logger.LogError("SefCouponMissing: fiscal document {FiscalDocumentId} of company {CompanyId} has no coupon in the SEF", doc.Id, doc.CompanyId);
                    stillOpen++;
                    continue;
                }
                catch (SefProblemException ex)
                {
                    logger.LogWarning("The SEF refused the coupon lookup for fiscal document {FiscalDocumentId} of company {CompanyId}: {Code} ({Status})",
                        doc.Id, doc.CompanyId, ex.Code, ex.Status);
                    stillOpen++;
                    if (ex.Code is ProblemCodes.Unauthorized or ProblemCodes.Forbidden) break;
                    continue;
                }

                if (coupon.CouponId != doc.CouponId)
                {
                    logger.LogError("SefCouponIdMismatch: fiscal document {FiscalDocumentId} of company {CompanyId} holds coupon {CouponId}, the SEF answered {SefCouponId}",
                        doc.Id, doc.CompanyId, doc.CouponId, coupon.CouponId);
                    stillOpen++;
                    continue;
                }

                if (coupon.State == CouponState.Accepted)
                {
                    doc.AtkStatus = AtkStatus.Accepted;
                    doc.AtkTransactionNo = coupon.AtkTransactionNo;
                    doc.AtkError = null;
                    doc.NextRetryAt = null;
                    accepted++;
                }
                else
                {
                    var error = "SEF:" + coupon.State + ":" + coupon.AtkError;
                    doc.AtkError = error.Length > AtkErrorMaxLength ? error[..AtkErrorMaxLength] : error;
                    stillOpen++;
                }
                await db.SaveChangesAsync(ct);
            }
        }
        return (checkedCount, accepted, stillOpen);
    }
}
