using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sef.Core.Store;

namespace Sef.Local.Data;

public sealed class SqliteStoreDialect : ISefStoreDialect
{
    public const int UniqueConstraintFailed = 2067;

    public static readonly SqliteStoreDialect Instance = new();

    private static readonly ConcurrentDictionary<string, byte> Held = new();

    private SqliteStoreDialect()
    {
    }

    public async Task<IDbContextTransaction> BeginWriteAsync(SefStoreContext db, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
            try
            {
                var tracked = await db.Database.UseTransactionAsync(transaction, ct)
                    ?? throw new InvalidOperationException("The write transaction was not attached to the context.");
                return new ImmediateTransaction(db, tracked, transaction);
            }
            catch
            {
                await transaction.DisposeAsync();
                throw;
            }
        }
        catch
        {
            await db.Database.CloseConnectionAsync();
            throw;
        }
    }

    public Task LockNumberingAsync(SefStoreContext db, Guid tenantId, int branch, int pos, CancellationToken ct) => RequireWrite(db);

    public Task LockAuditChainAsync(SefStoreContext db, Guid tenantId, CancellationToken ct) => RequireWrite(db);

    public Task<IAsyncDisposable?> TryAcquireAsync(SefStoreContext db, string key, CancellationToken ct)
    {
        var held = $"{db.Database.GetConnectionString()}|{key}";
        return Task.FromResult<IAsyncDisposable?>(Held.TryAdd(held, 0) ? new HeldKey(held) : null);
    }

    public async Task<List<SefCoupon>> ClaimDueAsync(SefStoreContext db, DateTime now, DateTime lease, int batch, CancellationToken ct)
    {
        var pending = nameof(CouponState.Pending);
        await using var transaction = await BeginWriteAsync(db, ct);
        var claimed = await db.Coupons
            .FromSqlInterpolated($"""
                UPDATE coupons SET "NextRetryAt" = {lease}
                WHERE "Id" IN (
                    SELECT "Id" FROM coupons
                    WHERE "State" = {pending} AND ("NextRetryAt" IS NULL OR "NextRetryAt" <= {now})
                    ORDER BY "SendBy", "IssuedAt"
                    LIMIT {batch})
                RETURNING *
                """)
            .ToListAsync(ct);
        await transaction.CommitAsync(ct);
        return claimed;
    }

    public bool IsUniqueViolation(DbUpdateException ex, string indexName)
    {
        if (ex.InnerException is not SqliteException { SqliteExtendedErrorCode: UniqueConstraintFailed } sqlite) return false;
        var model = ex.Entries.FirstOrDefault()?.Context.Model;
        var index = model?.GetRelationalModel().Tables.SelectMany(t => t.Indexes).FirstOrDefault(i => i.Name == indexName);
        if (index is null || !index.IsUnique) return false;
        var columns = string.Join(", ", index.Columns.Select(c => $"{index.Table.Name}.{c.Name}"));
        return sqlite.Message.Contains($"UNIQUE constraint failed: {columns}'", StringComparison.Ordinal);
    }

    private static Task RequireWrite(SefStoreContext db) =>
        db.Database.CurrentTransaction is null
            ? throw new InvalidOperationException("SQLite locks are held by the write transaction; open one with BeginWriteAsync first.")
            : Task.CompletedTask;

    private sealed class HeldKey(string key) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) Held.TryRemove(key, out _);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ImmediateTransaction(SefStoreContext db, IDbContextTransaction tracked, SqliteTransaction transaction) : IDbContextTransaction
    {
        private bool _disposed;

        public Guid TransactionId => tracked.TransactionId;

        public void Commit() => tracked.Commit();

        public Task CommitAsync(CancellationToken cancellationToken = default) => tracked.CommitAsync(cancellationToken);

        public void Rollback() => tracked.Rollback();

        public Task RollbackAsync(CancellationToken cancellationToken = default) => tracked.RollbackAsync(cancellationToken);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                tracked.Dispose();
                transaction.Dispose();
            }
            finally
            {
                db.Database.CloseConnection();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                await tracked.DisposeAsync();
                await transaction.DisposeAsync();
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }
}
