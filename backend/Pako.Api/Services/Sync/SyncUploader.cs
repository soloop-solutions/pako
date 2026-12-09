using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pako.Api.Contracts;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Api.Services.Sync;

public sealed record UploadResult(int Sent, long AppliedThrough, string? Error, DateTimeOffset? RetryAt = null, bool More = false);

public interface IUploadRound
{
    Task<UploadResult> RunOnceAsync(CancellationToken ct = default);
}

public sealed class SyncUploader(
    PakoDbContext db,
    HomeEpochs epochs,
    IdTranslator translator,
    SyncCloudClient cloud,
    EpochWitness witness,
    ILogger<SyncUploader> logger,
    TimeProvider? clock = null) : IUploadRound
{
    public const int BatchSize = 200;
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    public const string Busy = "SyncUploadBusy";
    public const string NotPaired = "SyncNotPaired";
    public const string Revoked = "SyncHomeRevoked";
    public const string Unreachable = "SyncCloudUnreachable";
    public const string RefusedPrefix = "SyncRefused:";
    public const string CloudErrorPrefix = "SyncCloudError:";

    public const string GapUnrecoverable = "gap-unrecoverable";
    public const string SequenceConflictReason = "sequence-conflict";
    public const string EpochClosedReason = "epoch-closed";
    public const string CloudAheadReason = "cloud-ahead";

    private const int MaxError = 1000;
    private const int CheckpointVersion = 1;

    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static readonly TimeSpan CloudAheadInterval = TimeSpan.FromMinutes(5);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTimeOffset> CloudAheadEpochs = new();

    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    public static TimeSpan BackoffAfter(int failures) => Backoff[Math.Clamp(failures, 1, Backoff.Length) - 1];

    public async Task<UploadResult> RunOnceAsync(CancellationToken ct = default)
    {
        var homeId = await db.SyncLinks.AsNoTracking().Select(l => (Guid?)l.HomeId).SingleOrDefaultAsync(ct);
        if (homeId is null) return new UploadResult(0, 0, NotPaired);

        await using var gate = await UploadGate.TryEnterAsync(db.Database.GetConnectionString()!, homeId.Value, ct);
        if (gate is null) return new UploadResult(0, 0, Busy);

        var link = await LinkAsync(ct);
        if (link.LastError == Revoked) return new UploadResult(0, 0, Revoked);
        if (link.NextAttemptAt is { } retryAt && retryAt > Now && retryAt - Now <= BackoffAfter(int.MaxValue)) return new UploadResult(0, 0, link.LastError, retryAt);

        if (link.CurrentEpochId is null || !string.IsNullOrEmpty(link.NewEpochReason))
        {
            await epochs.OpenAsync(string.IsNullOrEmpty(link.NewEpochReason) ? HomeEpochs.First : link.NewEpochReason);
        }
        await SequenceAsync(link.HomeId);

        link = await LinkAsync(ct);
        var epochId = link.CurrentEpochId!.Value;
        if (!link.EpochAnnounced)
        {
            var announced = await AnnounceAsync(link, ct);
            if (announced is not null) return announced;
        }

        var rows = await db.SyncOutbox.AsNoTracking()
            .Where(r => r.EpochId == epochId && r.Seq != null && r.AckedAt == null && r.SupersededAt == null)
            .OrderBy(r => r.Seq).Take(BatchSize).ToListAsync(ct);
        var applied = await AppliedThroughAsync(epochId, ct);
        if (rows.Count == 0) return await SucceededAsync(0, applied, null, false, ct);

        var translation = await translator.TranslateAsync(rows, ct);
        if (translation.Events.Count == 0) return await HeldAsync(translation.Blocked!, applied, ct);

        var sent = rows.Take(translation.Events.Count).ToList();
        var sentIds = sent.Select(r => r.Id).ToList();
        var highestSent = sent.Max(r => r.Seq!.Value);
        var now = Now;
        await db.SyncOutbox.Where(r => sentIds.Contains(r.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.SentAt, now).SetProperty(r => r.Attempts, r => r.Attempts + 1), ct);

        var reply = await cloud.PostEventsAsync(new SyncEventsRequest(link.HomeId, epochId, translation.Events), ct);
        if (!reply.Ok || reply.Body is null) return await FailedAsync(reply.Status, reply.Code, applied, ct);

        var body = reply.Body;
        if (body.Outcome is SyncIngest.Applied or SyncIngest.Gap && body.AppliedThrough > link.NextSeq - 1)
        {
            logger.LogWarning("Sync upload: the cloud applied through {AppliedThrough}, beyond this PC's last sequence {High}; opening a new epoch",
                body.AppliedThrough, link.NextSeq - 1);
            if (CloudAheadEpochs.TryGetValue(link.HomeId, out var last) && now - last < CloudAheadInterval)
            {
                return await BackOffAsync(CloudErrorPrefix + CloudAheadReason, body.AppliedThrough, ct);
            }
            CloudAheadEpochs[link.HomeId] = now;
            return await NewEpochAsync(CloudAheadReason, body.AppliedThrough);
        }
        switch (body.Outcome)
        {
            case SyncIngest.Applied:
                await AckThroughAsync(epochId, Math.Min(body.AppliedThrough, highestSent), ct);
                var more = translation.Blocked is null && await PendingAsync(epochId, ct);
                return await SucceededAsync(translation.Events.Count, body.AppliedThrough, translation.Blocked, more, ct);
            case SyncIngest.Gap:
                return await RewindAsync(epochId, body.ExpectedSeq ?? body.AppliedThrough + 1, body.AppliedThrough, ct);
            case SyncIngest.SequenceConflict:
                return await NewEpochAsync(SequenceConflictReason, body.AppliedThrough);
            case SyncIngest.EpochClosed:
                return await NewEpochAsync(EpochClosedReason, body.AppliedThrough);
            case SyncIngest.Refused:
                return await BackOffAsync(RefusedPrefix + (body.Reason ?? "Unknown"), body.AppliedThrough, ct);
            default:
                return await BackOffAsync(CloudErrorPrefix + body.Outcome, body.AppliedThrough, ct);
        }
    }

    public async Task<int> PruneAsync(CancellationToken ct = default)
    {
        var cutoff = Now - Retention;
        return await db.SyncOutbox.Where(r => (r.AckedAt != null && r.AckedAt < cutoff) || (r.SupersededAt != null && r.SupersededAt < cutoff))
            .ExecuteDeleteAsync(ct);
    }

    private Task<SyncLink> LinkAsync(CancellationToken ct) => db.SyncLinks.AsNoTracking().SingleAsync(ct);

    private async Task SequenceAsync(Guid homeId)
    {
        await HomeEpochs.InHomeSnapshotAsync(db, homeId, async () =>
        {
            var link = await db.SyncLinks.AsNoTracking().SingleAsync();
            if (link.CurrentEpochId is not { } epochId) return (EpochId: Guid.Empty, HighSeq: 0L, Count: 0);
            var checkpoints = await db.SyncOutbox.AsNoTracking()
                .Where(r => r.Kind == SyncEventKind.Checkpoint && r.Seq == null && r.SupersededAt == null)
                .OrderBy(r => r.Id).Select(r => r.Id).ToListAsync();
            var ids = checkpoints.Count > 0
                ? await db.SyncOutbox.AsNoTracking()
                    .Where(r => r.Kind != SyncEventKind.Checkpoint && r.Seq == null && r.SupersededAt == null)
                    .OrderBy(r => r.Id).Select(r => r.Id).ToArrayAsync()
                : await db.Database.SqlQuery<long>($"""
                    SELECT o."Id" AS "Value"
                    FROM sync_outbox o
                    WHERE o."Seq" IS NULL AND o."SupersededAt" IS NULL
                      AND (o.xmin::text::bigint - pg_snapshot_xmin(pg_current_snapshot())::text::bigint % 4294967296 + 4294967296) % 4294967296 >= 2147483648
                    ORDER BY o."Id"
                    LIMIT {BatchSize}
                    """).ToArrayAsync();
            if (ids.Length == 0 && checkpoints.Count == 0) return (EpochId: epochId, HighSeq: link.NextSeq - 1, Count: 0);

            var first = link.NextSeq;
            var count = ids.Length + (checkpoints.Count > 0 ? 1 : 0);
            var next = first + count;
            await db.SyncLinks.Where(l => l.Id == link.Id).ExecuteUpdateAsync(s => s.SetProperty(l => l.NextSeq, next));
            if (ids.Length > 0)
            {
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE sync_outbox o SET "EpochId" = {epochId}, "Seq" = {first} + t.n - 1
                    FROM unnest({ids}) WITH ORDINALITY AS t(id, n)
                    WHERE o."Id" = t.id
                    """);
            }
            if (checkpoints.Count > 0) await FillCheckpointAsync(link.HomeId, epochId, checkpoints, next - 1);
            return (EpochId: epochId, HighSeq: next - 1, Count: count);
        }, r =>
        {
            if (r.Count > 0) witness.Write(r.EpochId, r.HighSeq);
        });
    }

    private async Task FillCheckpointAsync(Guid homeId, Guid epochId, List<long> checkpoints, long seq)
    {
        var checkpointId = checkpoints[0];
        var extra = checkpoints.Skip(1).ToList();
        if (extra.Count > 0)
        {
            var now = Now;
            await db.SyncOutbox.Where(r => extra.Contains(r.Id)).ExecuteUpdateAsync(s => s.SetProperty(r => r.SupersededAt, now));
        }
        var payload = JsonSerializer.Serialize(new CheckpointPayload(CheckpointVersion, await HomeBalances.ReadAsync(db, homeId)), Json);
        await db.SyncOutbox.Where(r => r.Id == checkpointId).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.EpochId, epochId)
            .SetProperty(r => r.Seq, seq)
            .SetProperty(r => r.Payload, payload));
    }

    private async Task<UploadResult?> AnnounceAsync(SyncLink link, CancellationToken ct)
    {
        var epochId = link.CurrentEpochId!.Value;
        var payload = await db.SyncOutbox.AsNoTracking()
            .Where(r => r.EpochId == epochId && r.Seq == 1 && r.Kind == SyncEventKind.Rebase)
            .Select(r => r.Payload).SingleOrDefaultAsync(ct);
        var rebase = payload is null ? null : JsonSerializer.Deserialize<RebasePayload>(payload, Json);

        var reply = await cloud.OpenEpochAsync(new OpenEpochRequest(epochId, rebase?.PreviousEpochId, rebase?.Reason ?? HomeEpochs.First), ct);
        if (reply.Status == HttpStatusCode.Conflict) return await NewEpochAsync(EpochClosedReason, 0);
        if (!reply.Ok) return await FailedAsync(reply.Status, reply.Code, 0, ct);

        await db.SyncLinks.Where(l => l.Id == link.Id && l.CurrentEpochId == epochId)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.EpochAnnounced, true), ct);
        return null;
    }

    private async Task<long> AppliedThroughAsync(Guid epochId, CancellationToken ct) =>
        await db.SyncOutbox.AsNoTracking().Where(r => r.EpochId == epochId && r.AckedAt != null).MaxAsync(r => r.Seq, ct) ?? 0;

    private Task<bool> PendingAsync(Guid epochId, CancellationToken ct) =>
        db.SyncOutbox.AsNoTracking().AnyAsync(r => r.SupersededAt == null && r.AckedAt == null && (r.Seq == null || r.EpochId == epochId), ct);

    private async Task AckThroughAsync(Guid epochId, long appliedThrough, CancellationToken ct)
    {
        var now = Now;
        await db.SyncOutbox.Where(r => r.EpochId == epochId && r.Seq <= appliedThrough && r.AckedAt == null && r.SupersededAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.AckedAt, now), ct);
    }

    private async Task<UploadResult> RewindAsync(Guid epochId, long expected, long appliedThrough, CancellationToken ct)
    {
        await AckThroughAsync(epochId, expected - 1, ct);
        var resendable = await db.SyncOutbox.AsNoTracking().AnyAsync(r => r.EpochId == epochId && r.Seq == expected && r.SupersededAt == null, ct);
        if (!resendable)
        {
            logger.LogWarning("Sync upload: the cloud expects sequence {Expected}, which is no longer kept here; opening a new epoch", expected);
            return await NewEpochAsync(GapUnrecoverable, appliedThrough);
        }

        await db.SyncOutbox.Where(r => r.EpochId == epochId && r.Seq >= expected && r.AckedAt != null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.AckedAt, (DateTimeOffset?)null), ct);
        logger.LogInformation("Sync upload: the cloud expects sequence {Expected}; resending from there", expected);
        return new UploadResult(0, appliedThrough, null, null, true);
    }

    private async Task<UploadResult> NewEpochAsync(string reason, long appliedThrough)
    {
        var epochId = await epochs.OpenAsync(reason);
        logger.LogWarning("Sync upload: opened epoch {EpochId} ({Reason})", epochId, reason);
        return new UploadResult(0, appliedThrough, null, null, true);
    }

    private async Task<UploadResult> SucceededAsync(int sent, long appliedThrough, string? blocked, bool more, CancellationToken ct)
    {
        var now = Now;
        await db.SyncLinks.ExecuteUpdateAsync(s => s
            .SetProperty(l => l.FailureCount, 0)
            .SetProperty(l => l.NextAttemptAt, (DateTimeOffset?)null)
            .SetProperty(l => l.LastError, Truncate(blocked))
            .SetProperty(l => l.LastAckAt, l => sent > 0 ? (DateTimeOffset?)now : l.LastAckAt), ct);
        return new UploadResult(sent, appliedThrough, null, null, more);
    }

    private async Task<UploadResult> HeldAsync(string blocked, long appliedThrough, CancellationToken ct)
    {
        await db.SyncLinks.ExecuteUpdateAsync(s => s
            .SetProperty(l => l.FailureCount, 0)
            .SetProperty(l => l.NextAttemptAt, (DateTimeOffset?)null)
            .SetProperty(l => l.LastError, Truncate(blocked)), ct);
        logger.LogWarning("Sync upload held: {Reason}", blocked);
        return new UploadResult(0, appliedThrough, blocked);
    }

    private async Task<UploadResult> FailedAsync(HttpStatusCode? status, string? code, long appliedThrough, CancellationToken ct)
    {
        if (status == HttpStatusCode.Unauthorized)
        {
            await db.SyncLinks.ExecuteUpdateAsync(s => s
                .SetProperty(l => l.LastError, Revoked)
                .SetProperty(l => l.NextAttemptAt, (DateTimeOffset?)null), ct);
            logger.LogError("Sync upload stopped: the cloud no longer accepts this PC's pairing");
            return new UploadResult(0, appliedThrough, Revoked);
        }

        var error = status switch
        {
            null => Unreachable,
            >= HttpStatusCode.InternalServerError => Unreachable,
            HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.Conflict
                => RefusedPrefix + (code ?? ((int)status).ToString()),
            _ => CloudErrorPrefix + (int)status,
        };
        return await BackOffAsync(error, appliedThrough, ct);
    }

    private async Task<UploadResult> BackOffAsync(string error, long appliedThrough, CancellationToken ct)
    {
        var failures = await db.SyncLinks.AsNoTracking().Select(l => l.FailureCount).SingleAsync(ct) + 1;
        var retryAt = Now + BackoffAfter(failures);
        var stored = Truncate(error);
        await db.SyncLinks.ExecuteUpdateAsync(s => s
            .SetProperty(l => l.FailureCount, failures)
            .SetProperty(l => l.NextAttemptAt, retryAt)
            .SetProperty(l => l.LastError, stored), ct);
        logger.LogWarning("Sync upload failed ({Error}), attempt {Failures}; next attempt at {RetryAt:O}", stored, failures, retryAt);
        return new UploadResult(0, appliedThrough, stored, retryAt);
    }

    private static string? Truncate(string? value) => value is { Length: > MaxError } ? value[..MaxError] : value;

    internal sealed class UploadGate : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly string _key;

        private UploadGate(NpgsqlConnection connection, string key)
        {
            _connection = connection;
            _key = key;
        }

        public static async Task<UploadGate?> TryEnterAsync(string connectionString, Guid homeId, CancellationToken ct)
        {
            var key = SyncLockKeys.Upload(homeId);
            var connection = new NpgsqlConnection(connectionString);
            try
            {
                await connection.OpenAsync(ct);
                await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended(@key, 0))", connection);
                command.Parameters.AddWithValue("key", key);
                if (await command.ExecuteScalarAsync(ct) is true) return new UploadGate(connection, key);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
            await connection.DisposeAsync();
            return null;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended(@key, 0))", _connection);
                command.Parameters.AddWithValue("key", _key);
                await command.ExecuteScalarAsync();
            }
            finally
            {
                await _connection.DisposeAsync();
            }
        }
    }
}
