namespace Pako.Api.Services.Sef;

public sealed class SefCouponSyncJob(IServiceScopeFactory scopes, ILogger<SefCouponSyncJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            using var timer = new PeriodicTimer(SefCouponSync.Interval);
            do
            {
                await RunOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task RunOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var (checkedCount, accepted, stillOpen) = await scope.ServiceProvider.GetRequiredService<SefCouponSync>()
                .RunAsync(null, SefCouponSync.BatchSize, stoppingToken);
            if (checkedCount > 0)
            {
                logger.LogInformation("SEF coupon sync: {Checked} checked, {Accepted} accepted, {StillOpen} still open", checkedCount, accepted, stillOpen);
            }
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(ex, "SEF coupon sync failed");
        }
    }
}
