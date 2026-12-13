using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Sef.Core.Store;

namespace Sef.Cloud.Data;

public sealed class NpgsqlStoreDialect : ISefStoreDialect
{
    public static readonly NpgsqlStoreDialect Instance = new();

    private NpgsqlStoreDialect()
    {
    }

    public Task<IDbContextTransaction> BeginWriteAsync(SefStoreContext db, CancellationToken ct) =>
        db.Database.BeginTransactionAsync(ct);

    public Task LockNumberingAsync(SefStoreContext db, Guid tenantId, int branch, int pos, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({$"{tenantId}:{branch}:{pos}"}, 0))", ct);

    public Task LockAuditChainAsync(SefStoreContext db, Guid tenantId, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({AuditChain.LockKey(tenantId)}, 0))", ct);

    public async Task<IAsyncDisposable?> TryAcquireAsync(SefStoreContext db, string key, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        var claimed = await db.Database
            .SqlQuery<bool>($"SELECT pg_try_advisory_lock(hashtextextended({key}, 0)) AS \"Value\"")
            .SingleAsync(CancellationToken.None);
        if (claimed) return new AdvisoryLock(db, key);
        await db.Database.CloseConnectionAsync();
        return null;
    }

    public Task<List<SefCoupon>> ClaimDueAsync(SefStoreContext db, DateTime now, DateTime lease, int batch, CancellationToken ct)
    {
        var pending = nameof(CouponState.Pending);
        return db.Coupons
            .FromSqlInterpolated($"""
                UPDATE sef.coupons SET "NextRetryAt" = {lease}
                WHERE "Id" IN (
                    SELECT "Id" FROM sef.coupons
                    WHERE "State" = {pending} AND ("NextRetryAt" IS NULL OR "NextRetryAt" <= {now})
                    ORDER BY "SendBy", "IssuedAt"
                    LIMIT {batch}
                    FOR UPDATE SKIP LOCKED)
                RETURNING *
                """)
            .ToListAsync(ct);
    }

    public bool IsUniqueViolation(DbUpdateException ex, string indexName) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg && pg.ConstraintName == indexName;

    private sealed class AdvisoryLock(SefStoreContext db, string key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await db.Database
                    .SqlQuery<bool>($"SELECT pg_advisory_unlock(hashtextextended({key}, 0)) AS \"Value\"")
                    .SingleAsync(CancellationToken.None);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }
}
