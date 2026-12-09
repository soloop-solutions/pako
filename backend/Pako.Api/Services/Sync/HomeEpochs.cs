using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Api.Services.Sync;

public sealed class HomeEpochs(PakoDbContext db, EpochWitness witness)
{
    public const string First = "first";
    public const string WitnessAhead = "witness-ahead";
    public const string WitnessOtherEpoch = "witness-other-epoch";
    public const string WitnessMissing = "witness-missing";
    public const string Restore = "restore";

    private const int Version = 1;
    private const int Attempts = 5;
    private const string SerializationFailure = "40001";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly SyncEventKind[] StockKinds =
        [SyncEventKind.StockPosted, SyncEventKind.Checkpoint, SyncEventKind.Rebase, SyncEventKind.TransferEvent];

    private static readonly SyncEventKind[] CouponKinds = [SyncEventKind.CouponIssued, SyncEventKind.CouponStatus];

    public static string LockKey(Guid homeId) => SyncLockKeys.Home(homeId);

    public async Task<string?> CheckAtStartupAsync()
    {
        var link = await db.SyncLinks.AsNoTracking().SingleOrDefaultAsync();
        if (link is null) return null;
        var reason = ReasonFor(link, witness.Read());
        if (reason is not null) await OpenAsync(reason);
        return reason;
    }

    private static string? ReasonFor(SyncLink link, (Guid EpochId, long HighSeq)? seen)
    {
        if (!string.IsNullOrEmpty(link.NewEpochReason)) return link.NewEpochReason;
        if (link.CurrentEpochId is not { } epoch) return First;
        if (seen is not { } w) return link.NextSeq > 1 ? WitnessMissing : null;
        if (w.EpochId != epoch) return WitnessOtherEpoch;
        return w.HighSeq > link.NextSeq - 1 ? WitnessAhead : null;
    }

    public async Task<Guid> OpenAsync(string reason)
    {
        var homeId = await db.SyncLinks.AsNoTracking().Select(l => (Guid?)l.HomeId).SingleOrDefaultAsync()
            ?? throw new InvalidOperationException("This PC is not paired with the cloud: there is no epoch to open.");
        return await InHomeSnapshotAsync(db, homeId, () => OpenInSnapshotAsync(reason), epochId => witness.Write(epochId, 1));
    }

    public static async Task<T> InHomeSnapshotAsync<T>(PakoDbContext db, Guid homeId, Func<Task<T>> work, Action<T> afterCommit)
    {
        var key = LockKey(homeId);
        await db.Database.OpenConnectionAsync();
        try
        {
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_lock(hashtextextended({key}, 0))");
            try
            {
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        T result;
                        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead))
                        {
                            result = await work();
                            await transaction.CommitAsync();
                        }
                        afterCommit(result);
                        return result;
                    }
                    catch (Exception e) when (attempt < Attempts && IsSerializationFailure(e))
                    {
                    }
                }
            }
            finally
            {
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock(hashtextextended({key}, 0))");
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static bool IsSerializationFailure(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is PostgresException { SqlState: SerializationFailure }) return true;
        }
        return false;
    }

    private async Task<Guid> OpenInSnapshotAsync(string reason)
    {
        var link = await db.SyncLinks.AsNoTracking().SingleAsync();
        var now = DateTimeOffset.UtcNow;
        var epochId = Guid.CreateVersion7();
        await db.SyncLinks.Where(l => l.Id == link.Id).ExecuteUpdateAsync(s => s
            .SetProperty(l => l.CurrentEpochId, epochId)
            .SetProperty(l => l.NextSeq, 2L)
            .SetProperty(l => l.NewEpochReason, (string?)null)
            .SetProperty(l => l.EpochAnnounced, false));

        await db.SyncOutbox
            .Where(r => StockKinds.Contains(r.Kind) && r.AckedAt == null && r.SupersededAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.SupersededAt, now));
        var carried = await db.SyncOutbox.AsNoTracking()
            .Where(r => CouponKinds.Contains(r.Kind) && r.AckedAt == null && (r.EpochId != null || r.Seq != null))
            .Select(r => r.Id).ToArrayAsync();
        if (carried.Length > 0)
        {
            var eventIds = carried.Select(_ => Guid.CreateVersion7()).ToArray();
            await db.Database.ExecuteSqlAsync($"""
                UPDATE sync_outbox o SET "EventId" = t.event_id, "EpochId" = NULL, "Seq" = NULL, "SentAt" = NULL
                FROM unnest({carried}, {eventIds}) AS t(id, event_id)
                WHERE o."Id" = t.id
                """);
        }

        var balances = await BalancesAsync(link.HomeId);
        var row = new SyncOutboxRow
        {
            EventId = Guid.CreateVersion7(),
            CompanyId = link.LocalCompanyId,
            Kind = SyncEventKind.Rebase,
            Payload = JsonSerializer.Serialize(new RebasePayload(Version, link.CurrentEpochId, reason, balances), Json),
            CreatedAt = now,
            EpochId = epochId,
            Seq = 1,
        };
        db.SyncOutbox.Add(row);
        try
        {
            await db.SaveChangesAsync();
        }
        catch
        {
            db.Entry(row).State = EntityState.Detached;
            throw;
        }

        return epochId;
    }

    private async Task<List<RebaseBalance>> BalancesAsync(Guid homeId)
    {
        var homed = db.WarehouseHomes.Where(h => h.HomeId == homeId).Select(h => h.WarehouseId);
        var stock = db.StockLocations.Where(l => l.WarehouseId != null && homed.Contains(l.WarehouseId.Value)
            && (l.Usage == LocationUsage.Internal || l.Usage == LocationUsage.Transit));

        var totals = await (
            from b in db.StockBalances.AsNoTracking()
            join l in stock on b.LocationId equals l.Id
            group b.Quantity by new { WarehouseId = l.WarehouseId!.Value, b.ItemId } into g
            select new { g.Key.WarehouseId, g.Key.ItemId, Quantity = g.Sum() }).ToListAsync();
        var lots = await (
            from b in db.LotBalances.AsNoTracking()
            join l in stock on b.LocationId equals l.Id
            join lot in db.Lots.AsNoTracking() on b.LotId equals lot.Id
            group b.Quantity by new { WarehouseId = l.WarehouseId!.Value, b.ItemId, lot.Number } into g
            select new { g.Key.WarehouseId, g.Key.ItemId, g.Key.Number, Quantity = g.Sum() }).ToListAsync();

        var totalByKey = totals.ToDictionary(t => (t.WarehouseId, t.ItemId), t => t.Quantity);
        var lotsByKey = lots.ToLookup(l => (l.WarehouseId, l.ItemId), l => (l.Number, l.Quantity));
        return totalByKey.Keys.Union(lotsByKey.Select(g => g.Key))
            .SelectMany(key => SyncLotKey.Split(totalByKey.GetValueOrDefault(key), lotsByKey[key])
                .Select(part => new RebaseBalance(key.WarehouseId, key.ItemId, part.LotKey, part.Quantity)))
            .OrderBy(b => b.WarehouseId).ThenBy(b => b.ItemId).ThenBy(b => b.LotNumber, StringComparer.Ordinal)
            .ToList();
    }
}
