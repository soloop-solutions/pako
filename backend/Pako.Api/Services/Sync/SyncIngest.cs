using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Domain.Pos;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Api.Services.Sync;

public sealed class SyncBatchInvalidException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public sealed record IngestEvent(Guid EventId, long Seq, SyncEventKind Kind, string PayloadHash, object? Payload);

public sealed class SyncIngest(PakoDbContext db)
{
    public const int MaxEvents = 500;
    public const long MaxBodyBytes = 16L * 1024 * 1024;

    public const string Applied = "Applied";
    public const string Gap = "Gap";
    public const string SequenceConflict = "SequenceConflict";
    public const string EpochClosed = "EpochClosed";
    public const string Refused = "Refused";
    public const string EventIdInUse = "EventIdInUse";

    public const string PayloadInvalid = "SyncPayloadInvalid";
    public const string UnknownEventKind = "SyncUnknownEventKind";
    public const string PayloadVersionUnsupported = "SyncPayloadVersionUnsupported";
    public const string BatchTooLarge = "SyncBatchTooLarge";

    private const int Version = 1;
    private const decimal MaxQuantity = 100_000_000_000_000m;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> KindNames = Enum.GetNames<SyncEventKind>().ToHashSet(StringComparer.Ordinal);
    private static readonly HashSet<string> AtkStatusNames = Enum.GetNames<AtkStatus>().ToHashSet(StringComparer.Ordinal);

    public static IReadOnlyList<IngestEvent> Parse(SyncEventsRequest request)
    {
        var events = request.Events ?? [];
        if (events.Count > MaxEvents) throw new SyncBatchInvalidException(BatchTooLarge);
        return events.Select(ParseEvent).ToList();
    }

    private static IngestEvent ParseEvent(SyncEventDto? e)
    {
        if (e is null) throw Invalid();
        if (e.Kind is null || !KindNames.Contains(e.Kind)) throw new SyncBatchInvalidException(UnknownEventKind);
        if (e.EventId == Guid.Empty || e.Seq < 1 || e.Payload.ValueKind != JsonValueKind.Object) throw Invalid();
        if (!e.Payload.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version)) throw Invalid();
        if (version != Version) throw new SyncBatchInvalidException(PayloadVersionUnsupported);

        var kind = Enum.Parse<SyncEventKind>(e.Kind);
        object? payload;
        try
        {
            payload = kind switch
            {
                SyncEventKind.StockPosted => Valid(e.Payload.Deserialize<StockPostedPayload>(Json)),
                SyncEventKind.Rebase => Valid(e.Payload.Deserialize<RebasePayload>(Json)),
                SyncEventKind.Checkpoint => Valid(e.Payload.Deserialize<CheckpointPayload>(Json)),
                SyncEventKind.CouponIssued => Valid(e.Payload.Deserialize<CouponIssuedPayload>(Json)),
                SyncEventKind.CouponStatus => Valid(e.Payload.Deserialize<CouponStatusPayload>(Json)),
                SyncEventKind.TransferEvent => Valid(e.Payload.Deserialize<TransferEventPayload>(Json)),
                _ => null,
            };
        }
        catch (JsonException)
        {
            throw Invalid();
        }

        return new IngestEvent(e.EventId, e.Seq, kind, Hash(e.Payload.GetRawText()), payload);
    }

    private static SyncBatchInvalidException Invalid() => new(PayloadInvalid);

    private static bool Fits(string? value, int max) => value is not null && value.Length <= max;

    private static bool Quantity(decimal value) => Math.Abs(value) < MaxQuantity;

    private static StockPostedPayload Valid(StockPostedPayload? p) =>
        p is { Lines: not null } && Fits(p.SourceType, 16) && (p.Reference is null || p.Reference.Length <= 64)
        && p.Lines.All(l => l is not null && l.MoveId != Guid.Empty && l.ItemId != Guid.Empty && l.WarehouseId != Guid.Empty
            && Fits(l.Kind, 16) && (l.LotNumber is null || l.LotNumber.Length <= 64) && Quantity(l.QuantityDelta))
            ? p
            : throw Invalid();

    private static RebasePayload Valid(RebasePayload? p) =>
        p is { Balances: not null } && (p.Reason is null || p.Reason.Length <= 200)
        && p.Balances.All(b => b is not null && b.ItemId != Guid.Empty && b.WarehouseId != Guid.Empty
            && (b.LotNumber is null || b.LotNumber.Length <= 64) && Quantity(b.Quantity))
            ? p
            : throw Invalid();

    private static CheckpointPayload Valid(CheckpointPayload? p) =>
        p is { Rows: not null }
        && p.Rows.All(r => r is not null && r.ItemId != Guid.Empty && r.WarehouseId != Guid.Empty
            && (r.LotNumber is null || r.LotNumber.Length <= 64) && Quantity(r.Quantity))
            ? p
            : throw Invalid();

    private static CouponIssuedPayload Valid(CouponIssuedPayload? p) =>
        p is not null && p.RegisterId != Guid.Empty && Fits(p.Type, 16) && Fits(p.VerificationNo, 16) && p.PosCouponDetails is not null
        && Fits(p.Signature, 256) && p.QrCode is not null && p.AtkStatus is not null && AtkStatusNames.Contains(p.AtkStatus)
            ? p
            : throw Invalid();

    private static CouponStatusPayload Valid(CouponStatusPayload? p) =>
        p is not null && p.RegisterId != Guid.Empty && p.AtkStatus is not null && AtkStatusNames.Contains(p.AtkStatus)
        && (p.AtkError is null || p.AtkError.Length <= 1000)
            ? p
            : throw Invalid();

    private static TransferEventPayload Valid(TransferEventPayload? p) =>
        p is { Lines: not null } && p.TransferId != Guid.Empty && p.Half is TransferEventPayload.Out or TransferEventPayload.In
        && p.Lines.Count is > 0 and <= HomeTransfers.MaxLines
        && p.Lines.All(l => l is not null && l.ItemId != Guid.Empty && (l.LotNumber is null || l.LotNumber.Length <= 64)
            && l.Quantity >= 0 && Quantity(l.Quantity))
            ? p
            : throw Invalid();

    private static string Hash(string raw) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();

    private Task LockAsync(Guid homeId, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({SyncLockKeys.Ingest(homeId)}, 0))", ct);

    public async Task<SyncEventsResponse> ApplyAsync(Guid homeId, SyncEventsRequest request, CancellationToken ct = default)
    {
        var events = Parse(request);
        var companyId = await db.SyncHomes.AsNoTracking().Where(h => h.Id == homeId).Select(h => h.CompanyId).SingleAsync(ct);

        SyncDiscrepancy? flag;
        SyncEventsResponse refusal;
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await LockAsync(homeId, ct);
            var epoch = await db.SyncHomeEpochs.AsNoTracking().SingleOrDefaultAsync(e => e.EpochId == request.EpochId && e.HomeId == homeId, ct);
            if (epoch is null || epoch.ClosedAt is not null) return new SyncEventsResponse(epoch?.AppliedThroughSeq ?? 0, EpochClosed, null, null);

            var start = epoch.AppliedThroughSeq;
            var applied = start;
            var mirror = new MirrorApplier(db, companyId, homeId, epoch.EpochId);
            var outcome = Applied;
            long? expected = null;
            flag = null;
            string? reason = null;
            foreach (var e in events)
            {
                if (e.Seq > applied + 1)
                {
                    outcome = Gap;
                    expected = applied + 1;
                    break;
                }

                if (e.Seq <= applied)
                {
                    var slot = await db.SyncReceivedEvents.AsNoTracking()
                        .Where(r => r.HomeId == homeId && r.EpochId == epoch.EpochId && r.Seq == e.Seq)
                        .Select(r => (Guid?)r.EventId).SingleOrDefaultAsync(ct);
                    if (slot == e.EventId) continue;
                    if (slot is null && IsCoupon(e.Kind) && await ReceivedFromAsync(e.EventId, ct) == homeId) continue;
                    flag = Conflict(companyId, homeId, epoch.EpochId, e, slot);
                    break;
                }

                var owner = await ReceivedFromAsync(e.EventId, ct);
                if (owner is not null)
                {
                    if (owner != homeId)
                    {
                        reason = EventIdInUse;
                        flag = Conflict(companyId, homeId, epoch.EpochId, e, null);
                        flag.Detail = string.Create(CultureInfo.InvariantCulture, $"{EventIdInUse}: event {e.EventId} ({e.Kind}) at sequence {e.Seq} was already received from another PC.");
                        break;
                    }
                    if (!IsCoupon(e.Kind))
                    {
                        flag = Conflict(companyId, homeId, epoch.EpochId, e, null);
                        break;
                    }
                    applied = e.Seq;
                    continue;
                }

                var result = await mirror.ApplyAsync(e, ct);
                if (result.Refusal is not null)
                {
                    flag = result.Refusal;
                    reason = result.Reason ?? result.Refusal.Kind.ToString();
                    break;
                }

                var now = DateTimeOffset.UtcNow;
                DateTimeOffset? appliedAt = result.Handled ? now : null;
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO sync_received_events ("HomeId", "EpochId", "Seq", "EventId", "CompanyId", "Kind", "PayloadHash", "ReceivedAt", "AppliedAt")
                    VALUES ({homeId}, {epoch.EpochId}, {e.Seq}, {e.EventId}, {companyId}, {e.Kind.ToString()}, {e.PayloadHash}, {now}, {appliedAt})
                    """, ct);
                applied = e.Seq;
            }

            if (flag is null && reason is null)
            {
                if (applied > start)
                {
                    await db.SyncHomeEpochs.Where(x => x.EpochId == epoch.EpochId)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.AppliedThroughSeq, applied), ct);
                    var now = DateTimeOffset.UtcNow;
                    await db.SyncHomes.Where(h => h.Id == homeId)
                        .ExecuteUpdateAsync(s => s.SetProperty(h => h.LastAppliedAt, now), ct);
                }
                await transaction.CommitAsync(ct);
                return new SyncEventsResponse(applied, outcome, expected, null);
            }

            await transaction.RollbackAsync(ct);
            refusal = reason is null
                ? new SyncEventsResponse(start, SequenceConflict, null, null)
                : new SyncEventsResponse(start, Refused, null, reason);
        }

        db.ChangeTracker.Clear();
        if (flag is not null && !await AlreadyFlaggedAsync(flag, ct))
        {
            db.SyncDiscrepancies.Add(flag);
            await db.SaveChangesAsync(ct);
        }
        return refusal;
    }

    public async Task<bool> OpenEpochAsync(Guid homeId, OpenEpochRequest request, CancellationToken ct = default)
    {
        if (request.EpochId == Guid.Empty) throw Invalid();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(homeId, ct);
        var existing = await db.SyncHomeEpochs.AsNoTracking().SingleOrDefaultAsync(e => e.EpochId == request.EpochId, ct);
        if (existing is not null) return existing.HomeId == homeId && existing.ClosedAt is null;

        var companyId = await db.SyncHomes.AsNoTracking().Where(h => h.Id == homeId).Select(h => h.CompanyId).SingleAsync(ct);
        var reason = request.Reason ?? string.Empty;
        db.SyncHomeEpochs.Add(new SyncHomeEpoch
        {
            EpochId = request.EpochId,
            CompanyId = companyId,
            HomeId = homeId,
            PreviousEpochId = request.PreviousEpochId,
            Reason = reason.Length > 64 ? reason[..64] : reason,
            OpenedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return true;
    }

    private Task<bool> AlreadyFlaggedAsync(SyncDiscrepancy flag, CancellationToken ct) =>
        db.SyncDiscrepancies.AsNoTracking().AnyAsync(d => d.HomeId == flag.HomeId && d.Kind == flag.Kind && d.EpochId == flag.EpochId
            && d.AsOfSeq == flag.AsOfSeq && d.WarehouseId == flag.WarehouseId && d.ItemId == flag.ItemId && d.Detail == flag.Detail
            && d.AcknowledgedAt == null, ct);

    private static bool IsCoupon(SyncEventKind kind) => kind is SyncEventKind.CouponIssued or SyncEventKind.CouponStatus;

    private Task<Guid?> ReceivedFromAsync(Guid eventId, CancellationToken ct) =>
        db.SyncReceivedEvents.AsNoTracking().Where(r => r.EventId == eventId).Select(r => (Guid?)r.HomeId).SingleOrDefaultAsync(ct);

    private static SyncDiscrepancy Conflict(Guid companyId, Guid homeId, Guid epochId, IngestEvent e, Guid? held) => new()
    {
        Id = Guid.CreateVersion7(),
        CompanyId = companyId,
        HomeId = homeId,
        Kind = DiscrepancyKind.SequenceConflict,
        EpochId = epochId,
        AsOfSeq = e.Seq,
        Detail = held is { } id
            ? string.Create(CultureInfo.InvariantCulture, $"Sequence {e.Seq} was applied as event {id}; the home sent event {e.EventId} ({e.Kind}).")
            : string.Create(CultureInfo.InvariantCulture, $"Event {e.EventId} ({e.Kind}) at sequence {e.Seq} does not match what was applied."),
        DetectedAt = DateTimeOffset.UtcNow,
    };
}
