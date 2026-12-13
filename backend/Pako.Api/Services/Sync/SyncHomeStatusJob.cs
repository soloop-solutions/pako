using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Services.Notifications;
using Pako.Domain.Notifications;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Api.Services.Sync;

public sealed class SyncHomeStatusJob(IServiceScopeFactory scopes, ILogger<SyncHomeStatusJob> logger, TimeProvider? clock = null) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<PakoDbContext>();
                    var raised = await RunOnceAsync(db, scope.ServiceProvider.GetRequiredService<NotificationOutbox>(),
                        (clock ?? TimeProvider.System).GetUtcNow(), stoppingToken);
                    if (raised > 0) logger.LogInformation("Sync home status: {Count} alerts raised", raised);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Sync home status evaluation failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public static async Task<int> RunOnceAsync(PakoDbContext db, NotificationOutbox outbox, DateTimeOffset now, CancellationToken ct = default)
    {
        var homes = await db.SyncHomes.AsNoTracking().Where(h => h.RevokedAt == null).OrderBy(h => h.Id).ToListAsync(ct);
        var recipients = new Dictionary<Guid, List<NotificationRecipient>>();
        var companies = new Dictionary<Guid, string>();
        var raised = 0;
        foreach (var home in homes)
        {
            var flags = HomeStatus.Evaluate(home, now);
            var notified = new HomeFlags(home.NotifiedOffline, home.NotifiedClockSkew, home.NotifiedUnsentOld, home.NotifiedFiscalAttention);
            if (flags == notified) continue;

            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var claimed = await db.SyncHomes
                .Where(h => h.Id == home.Id && h.RevokedAt == null
                    && h.NotifiedOffline == notified.Offline && h.NotifiedClockSkew == notified.ClockSkew
                    && h.NotifiedUnsentOld == notified.UnsentOld && h.NotifiedFiscalAttention == notified.FiscalAttention)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(h => h.NotifiedOffline, flags.Offline)
                    .SetProperty(h => h.NotifiedClockSkew, flags.ClockSkew)
                    .SetProperty(h => h.NotifiedUnsentOld, flags.UnsentOld)
                    .SetProperty(h => h.NotifiedFiscalAttention, flags.FiscalAttention), ct);
            if (claimed == 0) continue;

            var templates = new List<string>();
            if (flags.Offline && !notified.Offline) templates.Add(NotificationTemplates.SyncHomeOffline);
            if (flags.ClockSkew && !notified.ClockSkew) templates.Add(NotificationTemplates.SyncHomeClockSkew);
            if (flags.UnsentOld && !notified.UnsentOld) templates.Add(NotificationTemplates.SyncHomeUnsentEvents);
            if (flags.FiscalAttention && !notified.FiscalAttention) templates.Add(NotificationTemplates.SyncHomeFiscalPending);
            if (templates.Count > 0)
            {
                if (!recipients.TryGetValue(home.CompanyId, out var to)) recipients[home.CompanyId] = to = await outbox.InventoryApproversAsync(home.CompanyId);
                if (!companies.TryGetValue(home.CompanyId, out var company))
                {
                    companies[home.CompanyId] = company = await db.Companies.AsNoTracking()
                        .Where(c => c.Id == home.CompanyId).Select(c => c.Name).FirstOrDefaultAsync(ct) ?? string.Empty;
                }
                var payload = Payload(home, company, now);
                foreach (var template in templates) await outbox.EnqueueAsync(home.CompanyId, template, to, payload);
                raised += templates.Count;
            }
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            db.ChangeTracker.Clear();
        }
        return raised;
    }

    private static Dictionary<string, string> Payload(SyncHome home, string company, DateTimeOffset now)
    {
        static string When(DateTimeOffset? at) => at?.UtcDateTime.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture) ?? "-";
        static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
        var seen = home.LastSeenAt ?? home.PairedAt;
        return new Dictionary<string, string>
        {
            ["company"] = company,
            ["home"] = home.Name,
            ["lastSeen"] = When(seen),
            ["hours"] = Number(seen is { } s ? (long)Math.Floor((now - s).TotalHours) : 0),
            ["minutes"] = Number((long)Math.Round(Math.Abs(home.ClockSkewMs ?? 0) / 60_000d)),
            ["unsent"] = Number(home.UnsentEvents),
            ["oldest"] = When(home.OldestUnsentAt?.AddMilliseconds(-(home.ClockSkewMs ?? 0))),
            ["past24h"] = Number(home.FiscalPast24h ?? 0),
            ["past36h"] = Number(home.FiscalPast36h ?? 0),
            ["overdue"] = Number(home.FiscalOverdue ?? 0),
            ["rejected"] = Number(home.FiscalRejected ?? 0),
        };
    }
}
