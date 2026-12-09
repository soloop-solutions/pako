using Microsoft.EntityFrameworkCore;
using Pako.Domain.Sync;
using Pako.Infrastructure;
using Pako.Infrastructure.Sync;

namespace Pako.Api.Services.Sync;

public sealed class CheckpointJob(
    IServiceScopeFactory scopes, ILogger<CheckpointJob> logger, TimeProvider? clock = null, TimeZoneInfo? zone = null)
    : BackgroundService
{
    public static readonly TimeOnly At = new(2, 0);
    public static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    private TimeProvider Clock => clock ?? TimeProvider.System;

    public static DateOnly? DueOn(DateTimeOffset now, TimeZoneInfo zone, DateOnly? lastOn)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var today = DateOnly.FromDateTime(local.DateTime);
        if (TimeOnly.FromDateTime(local.DateTime) < At) return null;
        return lastOn is { } last && last >= today ? null : today;
    }

    public static async Task<bool> RequestAsync(PakoDbContext db, DateOnly? scheduledOn, CancellationToken ct = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM sync_link FOR UPDATE", ct);
        var link = await db.SyncLinks.AsNoTracking().SingleOrDefaultAsync(ct);
        if (link is null) return false;
        if (scheduledOn is { } on)
        {
            await db.SyncLinks.Where(l => l.Id == link.Id).ExecuteUpdateAsync(s => s.SetProperty(l => l.LastCheckpointOn, on), ct);
        }

        var pending = await db.SyncOutbox.AsNoTracking()
            .AnyAsync(r => r.Kind == SyncEventKind.Checkpoint && r.Seq == null && r.SupersededAt == null, ct);
        if (!pending)
        {
            var row = new SyncOutboxRow
            {
                EventId = Guid.CreateVersion7(),
                CompanyId = link.LocalCompanyId,
                Kind = SyncEventKind.Checkpoint,
                Payload = "{}",
                CreatedAt = DateTimeOffset.UtcNow,
            };
            db.SyncOutbox.Add(row);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            finally
            {
                db.Entry(row).State = EntityState.Detached;
            }
        }
        await transaction.CommitAsync(ct);
        return !pending;
    }

    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PakoDbContext>();
        var lastOn = await db.SyncLinks.AsNoTracking().Select(l => new { l.LastCheckpointOn }).SingleOrDefaultAsync(ct);
        if (lastOn is null) return false;
        if (DueOn(Clock.GetUtcNow(), zone ?? TimeZoneInfo.Local, lastOn.LastCheckpointOn) is not { } today) return false;

        var inserted = await RequestAsync(db, today, ct);
        if (inserted)
        {
            scope.ServiceProvider.GetService<ISyncCaptureSignal>()?.Notify();
            logger.LogInformation("Sync checkpoint requested for {Day}", today);
        }
        return inserted;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Sync checkpoint request failed");
                }
                await Task.Delay(Tick, Clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
