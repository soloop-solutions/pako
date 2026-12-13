using System.Net;
using Microsoft.EntityFrameworkCore;
using Pako.Infrastructure;

namespace Pako.Api.Services.Sync;

public sealed record PullResult(int Pages, int Held, string? Error);

public sealed class MasterPullSignal(SyncCaptureSignal wake)
{
    private int _requested;

    public void Notify()
    {
        Interlocked.Exchange(ref _requested, 1);
        wake.Notify();
    }

    public bool TryConsume() => Interlocked.Exchange(ref _requested, 0) == 1;
}

public sealed class MasterPuller(PakoDbContext db, SyncCloudClient cloud, MasterApplier applier, ILogger<MasterPuller> logger)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    public const int MaxPages = 50;

    public async Task<PullResult> RunOnceAsync(CancellationToken ct = default)
    {
        var link = await db.SyncLinks.AsNoTracking().SingleOrDefaultAsync(ct);
        if (link is null) return new PullResult(0, 0, SyncUploader.NotPaired);
        if (link.LastError == SyncUploader.Revoked) return new PullResult(0, MasterApplier.HeldRows(link.HeldMasterItems), SyncUploader.Revoked);

        var cursor = link.MasterCursor;
        var held = MasterApplier.HeldRows(link.HeldMasterItems);
        for (var page = 1; page <= MaxPages; page++)
        {
            var reply = await cloud.GetMasterAsync(cursor, ct);
            if (!reply.Ok || reply.Body is null)
            {
                var error = reply.Status switch
                {
                    null => SyncUploader.Unreachable,
                    HttpStatusCode.Unauthorized => SyncUploader.Revoked,
                    >= HttpStatusCode.InternalServerError => SyncUploader.Unreachable,
                    { } status => SyncUploader.CloudErrorPrefix + (int)status,
                };
                logger.LogWarning("Master data pull failed ({Error})", error);
                return new PullResult(page - 1, held, error);
            }

            var body = reply.Body;
            var applied = await applier.ApplyAsync(cursor, body, ct);
            held = applied.Held;
            if (!applied.Applied || !body.HasMore || body.Cursor <= cursor) return new PullResult(page, held, null);
            cursor = body.Cursor;
        }
        return new PullResult(MaxPages, held, null);
    }
}
