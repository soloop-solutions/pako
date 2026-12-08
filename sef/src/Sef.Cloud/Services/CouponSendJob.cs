using Microsoft.EntityFrameworkCore;
using Sef.Cloud.Data;
using Sef.Core.Sending;

namespace Sef.Cloud.Services;

public sealed class CouponSendJob(IServiceScopeFactory scopes, IConfiguration config, ILogger<CouponSendJob> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue("Sef:Jobs:Send:Enabled", true)) return;
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "ATK coupon send failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SefDbContext>();
        var dispatcher = scope.ServiceProvider.GetRequiredService<CouponDispatcher>();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var lease = now + SendPolicy.Lease;
        var pending = nameof(CouponState.Pending);

        var claimed = await db.Coupons
            .FromSqlInterpolated($"""
                UPDATE sef.coupons SET "NextRetryAt" = {lease}
                WHERE "Id" IN (
                    SELECT "Id" FROM sef.coupons
                    WHERE "State" = {pending} AND ("NextRetryAt" IS NULL OR "NextRetryAt" <= {now})
                    ORDER BY "SendBy", "IssuedAt"
                    LIMIT {SendPolicy.BatchSize}
                    FOR UPDATE SKIP LOCKED)
                RETURNING *
                """)
            .ToListAsync(ct);

        if (claimed.Count == 0) return;

        foreach (var coupon in claimed.OrderBy(c => c.SendBy).ThenBy(c => c.IssuedAt))
        {
            try
            {
                await dispatcher.SendAsync(coupon, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "ATK send failed for coupon {CouponId} of tenant {TenantId}", coupon.CouponId, coupon.TenantId);
                foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).ToList()) entry.State = EntityState.Detached;
            }
        }

        var overdue = claimed.Count(c => c.State == CouponState.Pending && c.SendBy is { } sendBy && sendBy <= now);
        if (overdue > 0)
        {
            logger.LogWarning("ATK: {Count} coupons have passed the 48-hour offline deadline", overdue);
        }
    }
}
