using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Pako.Domain.Pos;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Api.Services.Sync;

public sealed record MirrorResult(bool Handled, SyncDiscrepancy? Refusal, string? Reason = null)
{
    public const string CouponRegisterForeign = "CouponRegisterForeign";

    public static readonly MirrorResult Done = new(true, null);
    public static readonly MirrorResult NotYetHandled = new(false, null);
}

public sealed class MirrorApplier(PakoDbContext db, Guid companyId, Guid homeId, Guid epochId)
{
    private const string SetBalancesSql = """
        INSERT INTO mirror_stock_balances ("HomeId", "WarehouseId", "ItemId", "LotKey", "CompanyId", "Quantity", "AsOfSeq", "UpdatedAt")
        SELECT @home, t.warehouse_id, t.item_id, t.lot_key, @company, t.quantity, @seq, @now
        FROM unnest(@warehouses, @items, @lots, @quantities) AS t(warehouse_id, item_id, lot_key, quantity)
        ON CONFLICT ("HomeId", "WarehouseId", "ItemId", "LotKey") DO UPDATE
        SET "Quantity" = EXCLUDED."Quantity", "AsOfSeq" = EXCLUDED."AsOfSeq", "UpdatedAt" = EXCLUDED."UpdatedAt"
        """;

    private const string StockPostedSql = """
        WITH inserted AS (
            INSERT INTO mirror_stock_moves ("MoveId", "WarehouseId", "LotKey", "CompanyId", "HomeId", "EpochId", "Seq", "ItemId", "Date",
                "QuantityDelta", "Kind", "SourceType", "SourceId", "Reference")
            SELECT t.move_id, t.warehouse_id, t.lot_key, @company, @home, @epoch, @seq, t.item_id, @date, t.delta, t.kind, @sourceType, @sourceId, @reference
            FROM unnest(@moves, @warehouses, @lots, @items, @deltas, @kinds) AS t(move_id, warehouse_id, lot_key, item_id, delta, kind)
            ON CONFLICT ("MoveId", "WarehouseId", "LotKey") DO NOTHING
            RETURNING "WarehouseId", "ItemId", "LotKey", "QuantityDelta"
        )
        INSERT INTO mirror_stock_balances ("HomeId", "WarehouseId", "ItemId", "LotKey", "CompanyId", "Quantity", "AsOfSeq", "UpdatedAt")
        SELECT @home, "WarehouseId", "ItemId", "LotKey", @company, sum("QuantityDelta"), @seq, @now
        FROM inserted
        GROUP BY "WarehouseId", "ItemId", "LotKey"
        ON CONFLICT ("HomeId", "WarehouseId", "ItemId", "LotKey") DO UPDATE
        SET "Quantity" = mirror_stock_balances."Quantity" + EXCLUDED."Quantity", "AsOfSeq" = EXCLUDED."AsOfSeq", "UpdatedAt" = EXCLUDED."UpdatedAt"
        """;

    public async Task<MirrorResult> ApplyAsync(IngestEvent e, CancellationToken ct)
    {
        switch (e.Kind)
        {
            case SyncEventKind.StockPosted:
                return await StockPostedAsync(e.Seq, (StockPostedPayload)e.Payload!, ct);
            case SyncEventKind.Rebase:
                return await RebaseAsync(e.Seq, (RebasePayload)e.Payload!, ct);
            case SyncEventKind.CouponIssued:
                return await CouponIssuedAsync(e.Seq, (CouponIssuedPayload)e.Payload!, ct);
            case SyncEventKind.CouponStatus:
                return await CouponStatusAsync((CouponStatusPayload)e.Payload!, ct);
            case SyncEventKind.Checkpoint:
                return await CheckpointAsync(e.Seq, (CheckpointPayload)e.Payload!, ct);
            case SyncEventKind.TransferEvent:
                return await new HomeTransfers(db).ApplyHalfAsync(companyId, homeId, epochId, e.Seq, (TransferEventPayload)e.Payload!, ct);
            default:
                return MirrorResult.NotYetHandled;
        }
    }

    private async Task<SyncDiscrepancy?> ForeignWarehouseAsync(long seq, IReadOnlyCollection<(Guid WarehouseId, Guid ItemId)> lines, CancellationToken ct)
    {
        var ids = lines.Select(l => l.WarehouseId).Distinct().ToList();
        var homed = await db.WarehouseHomes.AsNoTracking()
            .Where(h => h.HomeId == homeId && h.CompanyId == companyId && ids.Contains(h.WarehouseId))
            .Select(h => h.WarehouseId).ToListAsync(ct);
        var foreign = lines.FirstOrDefault(l => !homed.Contains(l.WarehouseId));
        if (foreign == default) return null;
        return new SyncDiscrepancy
        {
            Id = Guid.CreateVersion7(),
            CompanyId = companyId,
            HomeId = homeId,
            Kind = DiscrepancyKind.WarehouseNotHomedHere,
            EpochId = epochId,
            WarehouseId = foreign.WarehouseId,
            ItemId = foreign.ItemId,
            AsOfSeq = seq,
            Detail = $"Sequence {seq} moves stock in warehouse {foreign.WarehouseId}, which is not homed at this PC.",
            DetectedAt = DateTimeOffset.UtcNow,
        };
    }

    private async Task<MirrorResult> StockPostedAsync(long seq, StockPostedPayload p, CancellationToken ct)
    {
        var lines = p.Lines
            .GroupBy(l => (l.MoveId, l.WarehouseId, LotKey: SyncLotKey.Of(l.LotNumber)))
            .Select(g => (g.Key.MoveId, g.Key.WarehouseId, g.Key.LotKey, g.First().ItemId, Delta: g.Sum(l => l.QuantityDelta), g.First().Kind))
            .ToList();
        var refusal = await ForeignWarehouseAsync(seq, lines.Select(l => (l.WarehouseId, l.ItemId)).ToList(), ct);
        if (refusal is not null) return new MirrorResult(false, refusal);
        if (lines.Count == 0) return MirrorResult.Done;

        await db.Database.ExecuteSqlRawAsync(StockPostedSql,
        [
            new NpgsqlParameter("company", companyId),
            new NpgsqlParameter("home", homeId),
            new NpgsqlParameter("epoch", epochId),
            new NpgsqlParameter("seq", seq),
            new NpgsqlParameter("date", p.Date),
            new NpgsqlParameter("sourceType", p.SourceType),
            new NpgsqlParameter("sourceId", NpgsqlDbType.Uuid) { Value = p.SourceId == Guid.Empty ? DBNull.Value : p.SourceId },
            new NpgsqlParameter("reference", NpgsqlDbType.Text) { Value = (object?)p.Reference ?? DBNull.Value },
            new NpgsqlParameter("now", DateTimeOffset.UtcNow),
            new NpgsqlParameter("moves", lines.Select(l => l.MoveId).ToArray()),
            new NpgsqlParameter("warehouses", lines.Select(l => l.WarehouseId).ToArray()),
            new NpgsqlParameter("lots", lines.Select(l => l.LotKey).ToArray()),
            new NpgsqlParameter("items", lines.Select(l => l.ItemId).ToArray()),
            new NpgsqlParameter("deltas", lines.Select(l => l.Delta).ToArray()),
            new NpgsqlParameter("kinds", lines.Select(l => l.Kind).ToArray()),
        ], ct);
        return MirrorResult.Done;
    }

    private async Task<MirrorResult> RebaseAsync(long seq, RebasePayload p, CancellationToken ct)
    {
        var snapshot = p.Balances
            .GroupBy(b => (b.WarehouseId, b.ItemId, LotKey: SyncLotKey.Of(b.LotNumber)))
            .ToDictionary(g => g.Key, g => Math.Round(g.Sum(b => b.Quantity), 4));
        var refusal = await ForeignWarehouseAsync(seq, snapshot.Keys.Select(k => (k.WarehouseId, k.ItemId)).ToList(), ct);
        if (refusal is not null) return new MirrorResult(false, refusal);

        var now = DateTimeOffset.UtcNow;
        var previousEpoch = await db.SyncHomes.AsNoTracking().Where(h => h.Id == homeId).Select(h => h.CurrentEpochId).SingleAsync(ct);
        var current = (await db.MirrorStockBalances.AsNoTracking()
                .Where(b => b.HomeId == homeId)
                .Select(b => new { b.WarehouseId, b.ItemId, b.LotKey, b.Quantity })
                .ToListAsync(ct))
            .ToDictionary(b => (b.WarehouseId, b.ItemId, b.LotKey), b => b.Quantity);

        var changes = snapshot.Keys.Union(current.Where(c => c.Value != 0).Select(c => c.Key))
            .Select(key => (Key: key, Home: snapshot.GetValueOrDefault(key), Mirror: current.GetValueOrDefault(key)))
            .Where(c => c.Home != c.Mirror || !current.ContainsKey(c.Key))
            .ToList();

        if (changes.Count > 0)
        {
            await db.Database.ExecuteSqlRawAsync(SetBalancesSql,
            [
                new NpgsqlParameter("company", companyId),
                new NpgsqlParameter("home", homeId),
                new NpgsqlParameter("seq", seq),
                new NpgsqlParameter("now", now),
                new NpgsqlParameter("warehouses", changes.Select(c => c.Key.WarehouseId).ToArray()),
                new NpgsqlParameter("items", changes.Select(c => c.Key.ItemId).ToArray()),
                new NpgsqlParameter("lots", changes.Select(c => c.Key.LotKey).ToArray()),
                new NpgsqlParameter("quantities", changes.Select(c => c.Home).ToArray()),
            ], ct);
        }

        var opened = await db.SyncHomeEpochs.AsNoTracking().Where(x => x.EpochId == epochId).Select(x => x.OpenedAt).SingleAsync(ct);
        var reason = string.IsNullOrEmpty(p.Reason) ? "rebase" : p.Reason.Length > 64 ? p.Reason[..64] : p.Reason;
        await db.SyncHomeEpochs
            .Where(x => x.HomeId == homeId && x.EpochId != epochId && x.ClosedAt == null && x.OpenedAt <= opened)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ClosedAt, now).SetProperty(x => x.CloseReason, reason), ct);
        await db.SyncHomes.Where(h => h.Id == homeId).ExecuteUpdateAsync(s => s.SetProperty(h => h.CurrentEpochId, epochId), ct);

        if (previousEpoch is null) return MirrorResult.Done;
        var differences = changes.Where(c => c.Home != c.Mirror).Select(c => new SyncDiscrepancy
        {
            Id = Guid.CreateVersion7(),
            CompanyId = companyId,
            HomeId = homeId,
            Kind = DiscrepancyKind.RestoreRebase,
            EpochId = epochId,
            WarehouseId = c.Key.WarehouseId,
            ItemId = c.Key.ItemId,
            LotNumber = c.Key.LotKey == SyncLotKey.None ? null : c.Key.LotKey,
            HomeQuantity = c.Home,
            MirrorQuantity = c.Mirror,
            AsOfSeq = seq,
            Detail = $"Rebase ({reason}) after epoch {previousEpoch}.",
            DetectedAt = now,
        }).ToList();
        await SaveDetachedAsync(differences, ct);
        return MirrorResult.Done;
    }

    private async Task<MirrorResult> CheckpointAsync(long seq, CheckpointPayload p, CancellationToken ct)
    {
        var homed = await db.WarehouseHomes.AsNoTracking()
            .Where(h => h.HomeId == homeId && h.CompanyId == companyId).Select(h => h.WarehouseId).ToListAsync(ct);
        var scope = homed.ToHashSet();
        var mirror = await db.MirrorStockBalances.AsNoTracking()
            .Where(b => b.HomeId == homeId && homed.Contains(b.WarehouseId))
            .Select(b => new CheckpointRow(b.WarehouseId, b.ItemId, b.LotKey, b.Quantity))
            .ToListAsync(ct);
        var differences = CheckpointComparer.Compare(p.Rows.Where(r => scope.Contains(r.WarehouseId)), mirror);
        if (differences.Count == 0) return MirrorResult.Done;

        var itemIds = differences.Select(d => d.ItemId).Distinct().ToList();
        var previous = (await db.SyncDiscrepancies.AsNoTracking()
                .Where(d => d.HomeId == homeId && d.Kind == DiscrepancyKind.CheckpointMismatch && itemIds.Contains(d.ItemId!.Value))
                .ToListAsync(ct))
            .GroupBy(d => (d.WarehouseId, d.ItemId, LotKey: SyncLotKey.Of(d.LotNumber)))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.DetectedAt).ThenByDescending(d => d.Id).ToList());
        var now = DateTimeOffset.UtcNow;
        var rows = new List<SyncDiscrepancy>();
        foreach (var d in differences)
        {
            var detail = string.Create(CultureInfo.InvariantCulture,
                $"Checkpoint at sequence {seq}: the PC counts {d.HomeQuantity}, the cloud mirror {d.MirrorQuantity}.");
            var history = previous.GetValueOrDefault(((Guid?)d.WarehouseId, (Guid?)d.ItemId, d.LotNumber)) ?? [];
            if (history.FirstOrDefault(h => h.AcknowledgedAt is null) is { } open)
            {
                await db.SyncDiscrepancies.Where(x => x.Id == open.Id).ExecuteUpdateAsync(x => x
                    .SetProperty(r => r.HomeQuantity, d.HomeQuantity)
                    .SetProperty(r => r.MirrorQuantity, d.MirrorQuantity)
                    .SetProperty(r => r.AsOfSeq, seq)
                    .SetProperty(r => r.EpochId, epochId)
                    .SetProperty(r => r.Detail, detail), ct);
                continue;
            }
            if (history.FirstOrDefault() is { } last && last.HomeQuantity == d.HomeQuantity && last.MirrorQuantity == d.MirrorQuantity) continue;
            rows.Add(new SyncDiscrepancy
            {
                Id = Guid.CreateVersion7(),
                CompanyId = companyId,
                HomeId = homeId,
                Kind = DiscrepancyKind.CheckpointMismatch,
                EpochId = epochId,
                WarehouseId = d.WarehouseId,
                ItemId = d.ItemId,
                LotNumber = d.LotNumber == SyncLotKey.None ? null : d.LotNumber,
                HomeQuantity = d.HomeQuantity,
                MirrorQuantity = d.MirrorQuantity,
                AsOfSeq = seq,
                Detail = detail,
                DetectedAt = now,
            });
        }
        await SaveDetachedAsync(rows, ct);
        return MirrorResult.Done;
    }

    private async Task<MirrorResult> CouponIssuedAsync(long seq, CouponIssuedPayload p, CancellationToken ct)
    {
        if (await db.PosRegisters.AsNoTracking().AnyAsync(r => r.Id == p.RegisterId && r.CompanyId != companyId, ct))
        {
            return new MirrorResult(false, new SyncDiscrepancy
            {
                Id = Guid.CreateVersion7(),
                CompanyId = companyId,
                HomeId = homeId,
                Kind = DiscrepancyKind.CouponMismatch,
                EpochId = epochId,
                AsOfSeq = seq,
                Detail = $"{MirrorResult.CouponRegisterForeign}: register {p.RegisterId} of coupon {p.CouponId} belongs to another company.",
                DetectedAt = DateTimeOffset.UtcNow,
            }, MirrorResult.CouponRegisterForeign);
        }

        var existing = await db.MirrorFiscalCoupons.AsNoTracking()
            .SingleOrDefaultAsync(c => c.CompanyId == companyId && c.RegisterId == p.RegisterId && c.CouponId == p.CouponId, ct);
        var now = DateTimeOffset.UtcNow;
        if (existing is null)
        {
            await SaveDetachedAsync([new MirrorFiscalCoupon
            {
                Id = Guid.CreateVersion7(),
                CompanyId = companyId,
                HomeId = homeId,
                RegisterId = p.RegisterId,
                BranchNumber = p.BranchNumber,
                PosNumber = p.PosNumber,
                CouponId = p.CouponId,
                DailyNumber = p.DailyNumber,
                Type = p.Type,
                ReferenceCouponId = p.ReferenceCouponId,
                VerificationNo = p.VerificationNo,
                IssuedAt = p.IssuedAt.ToUniversalTime(),
                PosCouponDetails = p.PosCouponDetails,
                Signature = p.Signature,
                QrCode = p.QrCode,
                AtkStatus = p.AtkStatus,
                ReceivedAt = now,
                UpdatedAt = now,
            }], ct);
            return MirrorResult.Done;
        }

        if (SameSigned(existing, p)) return MirrorResult.Done;
        await SaveDetachedAsync([new SyncDiscrepancy
        {
            Id = Guid.CreateVersion7(),
            CompanyId = companyId,
            HomeId = homeId,
            Kind = DiscrepancyKind.CouponMismatch,
            EpochId = epochId,
            AsOfSeq = seq,
            Detail = $"Register {p.RegisterId} coupon {p.CouponId}: the signed fields differ from the copy received first.",
            DetectedAt = now,
        }], ct);
        return MirrorResult.Done;
    }

    private bool SameSigned(MirrorFiscalCoupon c, CouponIssuedPayload p) =>
        c.HomeId == homeId && c.BranchNumber == p.BranchNumber && c.PosNumber == p.PosNumber && c.DailyNumber == p.DailyNumber
        && c.Type == p.Type && c.ReferenceCouponId == p.ReferenceCouponId && c.VerificationNo == p.VerificationNo
        && Micros(c.IssuedAt) == Micros(p.IssuedAt) && c.PosCouponDetails == p.PosCouponDetails && c.Signature == p.Signature && c.QrCode == p.QrCode;

    private static long Micros(DateTimeOffset value) => value.UtcTicks / 10;

    private async Task<MirrorResult> CouponStatusAsync(CouponStatusPayload p, CancellationToken ct)
    {
        var existing = await db.MirrorFiscalCoupons.AsNoTracking()
            .Where(c => c.CompanyId == companyId && c.HomeId == homeId && c.RegisterId == p.RegisterId && c.CouponId == p.CouponId)
            .Select(c => new { c.Id, c.AtkStatus })
            .SingleOrDefaultAsync(ct);
        if (existing is null || !IsForward(existing.AtkStatus, p.AtkStatus)) return MirrorResult.Done;

        var now = DateTimeOffset.UtcNow;
        var sentAt = p.SentAt?.ToUniversalTime();
        await db.MirrorFiscalCoupons.Where(c => c.Id == existing.Id).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.AtkStatus, p.AtkStatus)
            .SetProperty(c => c.AtkTransactionNo, p.AtkTransactionNo)
            .SetProperty(c => c.AtkError, p.AtkError)
            .SetProperty(c => c.SentAt, sentAt)
            .SetProperty(c => c.UpdatedAt, now), ct);
        return MirrorResult.Done;
    }

    public static bool IsForward(string from, string to) =>
        from != nameof(AtkStatus.Accepted) && Rank(to) >= Rank(from);

    private static int Rank(string status) => status switch
    {
        nameof(AtkStatus.NotSent) => 0,
        nameof(AtkStatus.Pending) => 1,
        nameof(AtkStatus.SefManaged) => 2,
        nameof(AtkStatus.Rejected) => 3,
        nameof(AtkStatus.Accepted) => 4,
        _ => -1,
    };

    private async Task SaveDetachedAsync<T>(IReadOnlyCollection<T> rows, CancellationToken ct) where T : class
    {
        if (rows.Count == 0) return;
        db.Set<T>().AddRange(rows);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            foreach (var row in rows) db.Entry(row).State = EntityState.Detached;
        }
    }
}
