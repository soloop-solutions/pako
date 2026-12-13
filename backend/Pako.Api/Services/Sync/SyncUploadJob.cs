namespace Pako.Api.Services.Sync;

public sealed class SyncUploadJob(
    IServiceScopeFactory scopes, SyncCaptureSignal signal, MasterPullSignal pullSignal, ILogger<SyncUploadJob> logger, TimeProvider? clock = null)
    : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(5);
    private const int MaxRoundsInARow = 50;

    private DateOnly? _prunedOn;
    private DateTimeOffset _nextPullAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextHeartbeatAt = DateTimeOffset.MinValue;
    private int _pullFailures;

    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var wait = await TickAsync(stoppingToken);
                wait = await PullIfDueAsync(wait, stoppingToken);
                await PruneDailyAsync(stoppingToken);
                await signal.WaitAsync(wait, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task<TimeSpan> TickAsync(CancellationToken ct)
    {
        var wait = await RunRoundsAsync(ct);
        return await HeartbeatIfDueAsync(wait, ct);
    }

    private async Task<TimeSpan> HeartbeatIfDueAsync(TimeSpan wait, CancellationToken ct)
    {
        if (Now >= _nextHeartbeatAt || _nextHeartbeatAt - Now > Tick)
        {
            _nextHeartbeatAt = Now + Tick;
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IHeartbeatSender>().SendAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Sync heartbeat failed");
            }
        }
        var untilBeat = _nextHeartbeatAt - Now;
        return untilBeat <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : untilBeat < wait ? untilBeat : wait;
    }

    private async Task<TimeSpan> RunRoundsAsync(CancellationToken ct)
    {
        for (var round = 0; round < MaxRoundsInARow; round++)
        {
            UploadResult result;
            try
            {
                using var scope = scopes.CreateScope();
                result = await scope.ServiceProvider.GetRequiredService<IUploadRound>().RunOnceAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Sync upload round failed");
                return Tick;
            }

            if (result.RetryAt is { } retryAt)
            {
                var untilRetry = retryAt - Now;
                return untilRetry <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : untilRetry < Tick ? untilRetry : Tick;
            }
            if (result.Error is not null || !result.More) return Tick;
        }
        return TimeSpan.Zero;
    }

    private async Task<TimeSpan> PullIfDueAsync(TimeSpan wait, CancellationToken ct)
    {
        if (pullSignal.TryConsume() || Now >= _nextPullAt || _nextPullAt - Now > SyncUploader.BackoffAfter(int.MaxValue))
        {
            string? error;
            try
            {
                using var scope = scopes.CreateScope();
                error = (await scope.ServiceProvider.GetRequiredService<MasterPuller>().RunOnceAsync(ct)).Error;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Master data pull failed");
                error = ex.GetType().Name;
            }
            _pullFailures = error is null ? 0 : _pullFailures + 1;
            _nextPullAt = Now + (error is null ? MasterPuller.Interval : SyncUploader.BackoffAfter(_pullFailures));
        }
        var untilPull = _nextPullAt - Now;
        return untilPull <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : untilPull < wait ? untilPull : wait;
    }

    private async Task PruneDailyAsync(CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(Now.UtcDateTime);
        if (_prunedOn == today) return;
        try
        {
            using var scope = scopes.CreateScope();
            var pruned = await scope.ServiceProvider.GetRequiredService<SyncUploader>().PruneAsync(ct);
            _prunedOn = today;
            if (pruned > 0) logger.LogInformation("Sync upload: pruned {Count} acknowledged outbox rows older than 90 days", pruned);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Sync outbox pruning failed");
        }
    }
}
