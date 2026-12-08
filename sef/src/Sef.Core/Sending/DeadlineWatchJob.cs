using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sef.Core.Store;

namespace Sef.Core.Sending;

public sealed class DeadlineWatchJob(IServiceScopeFactory scopes, IConfiguration config, ILogger<DeadlineWatchJob> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue("Sef:Jobs:Deadline:Enabled", true)) return;
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "ATK deadline watch failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SefStoreContext>();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var tenants = await db.Coupons.AsNoTracking()
            .Where(c => c.State == CouponState.Pending || c.State == CouponState.Rejected)
            .Select(c => c.TenantId).Distinct().ToListAsync(ct);

        foreach (var tenantId in tenants)
        {
            var status = await DeadlineWatch.StatusAsync(db, tenantId, null, now, ct);
            if (status.Past24h > 0) logger.LogWarning("ATK: tenant {TenantId} has {Count} coupons past 24 hours unsent", tenantId, status.Past24h);
            if (status.Past36h > 0) logger.LogError("ATK: tenant {TenantId} has {Count} coupons past 36 hours unsent", tenantId, status.Past36h);
            if (status.Overdue > 0) logger.LogCritical("ATK: tenant {TenantId} has {Count} coupons past the 48-hour deadline", tenantId, status.Overdue);
            if (status.Rejected > 0) logger.LogWarning("ATK: tenant {TenantId} has {Count} rejected coupons", tenantId, status.Rejected);
        }
    }
}
