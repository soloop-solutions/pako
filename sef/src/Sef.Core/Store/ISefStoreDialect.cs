using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Sef.Core.Store;

public interface ISefStoreDialect
{
    Task<IDbContextTransaction> BeginWriteAsync(SefStoreContext db, CancellationToken ct);

    Task LockNumberingAsync(SefStoreContext db, Guid tenantId, int branch, int pos, CancellationToken ct);

    Task LockAuditChainAsync(SefStoreContext db, Guid tenantId, CancellationToken ct);

    Task<IAsyncDisposable?> TryAcquireAsync(SefStoreContext db, string key, CancellationToken ct);

    Task<List<SefCoupon>> ClaimDueAsync(SefStoreContext db, DateTime now, DateTime lease, int batch, CancellationToken ct);

    bool IsUniqueViolation(DbUpdateException ex, string indexName);
}
