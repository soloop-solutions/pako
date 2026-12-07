using Microsoft.EntityFrameworkCore;
using Pako.Domain.Pos;
using Pako.Infrastructure;

namespace Pako.Api.Services;

// AI 01/2026 Art. 44: offline coupons must reach ATK within 48 hours. Doc 4 Art. 26 §5: rejected
// coupons are also retried automatically. This job runs every minute (from BackgroundJobsHostedService)
// and sends up to 20 documents per tick.
public static class AtkCouponRetryJob
{
    private const int BatchSize = 20;

    public static async Task RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<PakoDbContext>();
        var pos = services.GetRequiredService<PosService>();
        var logger = services.GetRequiredService<ILogger<PosService>>();

        var now = DateTime.UtcNow;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var maxAttempts = FiscalDocument.MaxRetryAttempts;
        var retryable = await db.FiscalDocuments
            .FromSqlInterpolated($"""
                SELECT * FROM fiscal_documents
                WHERE ("AtkStatus" = 'Pending' AND ("NextRetryAt" IS NULL OR "NextRetryAt" <= {now}))
                   OR ("AtkStatus" = 'Rejected' AND "NextRetryAt" IS NOT NULL AND "NextRetryAt" <= {now} AND "Attempts" < {maxAttempts})
                ORDER BY "IssuedAt"
                LIMIT {BatchSize}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);

        if (retryable.Count == 0) return;

        foreach (var doc in retryable)
        {
            try
            {
                await pos.TrySendToAtkAsync(doc);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "ATK retry failed for coupon {CouponId}", doc.CouponId);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var overdue = retryable.Count(d => d.AtkStatus == AtkStatus.Pending && d.SendBy.HasValue && d.SendBy.Value <= now);
        if (overdue > 0)
        {
            logger.LogWarning("ATK: {Count} coupons have passed the 48-hour offline deadline", overdue);
        }

        var exhausted = retryable.Count(d => d.AtkStatus == AtkStatus.Rejected && d.Attempts >= FiscalDocument.MaxRetryAttempts);
        if (exhausted > 0)
        {
            logger.LogCritical("ATK: {Count} rejected coupons have exhausted all {Max} retry attempts — manual investigation needed",
                exhausted, FiscalDocument.MaxRetryAttempts);
        }
    }
}
