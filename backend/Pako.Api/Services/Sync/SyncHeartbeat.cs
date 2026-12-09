using System.Net;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Api.Services.Sef;
using Pako.Infrastructure;

namespace Pako.Api.Services.Sync;

public interface IHeartbeatSender
{
    Task<string?> SendAsync(CancellationToken ct = default);
}

public sealed class SyncHeartbeat(
    PakoDbContext db,
    SyncCloudClient cloud,
    SefModeOptions sefMode,
    ILogger<SyncHeartbeat> logger,
    SefClientFactory? sef = null,
    TimeProvider? clock = null) : IHeartbeatSender
{
    public static readonly string AppVersion = Version();

    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    public async Task<string?> SendAsync(CancellationToken ct = default)
    {
        var link = await db.SyncLinks.AsNoTracking().SingleOrDefaultAsync(ct);
        if (link is null) return SyncUploader.NotPaired;
        if (link.LastError == SyncUploader.Revoked) return SyncUploader.Revoked;

        var unsent = db.SyncOutbox.AsNoTracking().Where(r => r.AckedAt == null && r.SupersededAt == null);
        var count = await unsent.CountAsync(ct);
        var oldest = await unsent.MinAsync(r => (DateTimeOffset?)r.CreatedAt, ct);
        var codes = MasterApplier.UnmappedItemCodes(link.HeldMasterItems).ToList();
        if (link.LastError is { } error && error.StartsWith(IdTranslator.UnmappedItem, StringComparison.Ordinal))
        {
            codes.Add(error[IdTranslator.UnmappedItem.Length..]);
        }

        var request = new HeartbeatRequest(
            Now,
            count,
            oldest,
            await FiscalAsync(link.LocalCompanyId, ct),
            AppVersion,
            MasterApplier.HeldRows(link.HeldMasterItems),
            codes.Distinct().Take(HomeRegistry.MaxUnmappedCodes).ToList());
        var reply = await cloud.PostHeartbeatAsync(request, ct);
        if (reply.Status == HttpStatusCode.Unauthorized)
        {
            await db.SyncLinks.ExecuteUpdateAsync(s => s
                .SetProperty(l => l.LastError, SyncUploader.Revoked)
                .SetProperty(l => l.NextAttemptAt, (DateTimeOffset?)null), ct);
            logger.LogError("Sync heartbeat stopped: the cloud no longer accepts this PC's pairing");
            return SyncUploader.Revoked;
        }
        if (!reply.Ok)
        {
            var failure = reply.Status is null or >= HttpStatusCode.InternalServerError
                ? SyncUploader.Unreachable
                : SyncUploader.CloudErrorPrefix + (int)reply.Status;
            logger.LogWarning("Sync heartbeat failed ({Error})", failure);
            return failure;
        }

        var sentAt = request.ClockUtc;
        await db.SyncLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.LastHeartbeatAt, sentAt), ct);
        return null;
    }

    private async Task<SefOutboxBands?> FiscalAsync(Guid companyId, CancellationToken ct)
    {
        if (sefMode.Mode != SefMode.Local || sef is null) return null;
        try
        {
            var client = await sef.ForCompanyAsync(companyId, ct);
            var status = await client.GetOutboxStatusAsync(ct);
            return new SefOutboxBands(status.Pending, status.Past24h, status.Past36h, status.Overdue, status.Rejected);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Sync heartbeat: the local SEF outbox status is unavailable ({Error})", ex.GetType().Name);
            return null;
        }
    }

    private static string Version()
    {
        var assembly = typeof(SyncHeartbeat).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "unknown";
        var plus = version.IndexOf('+');
        return plus > 0 ? version[..plus] : version;
    }
}
