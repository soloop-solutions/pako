using Microsoft.EntityFrameworkCore;
using Sef.Contracts;
using Sef.Core;
using Sef.Core.Signing;
using Sef.Core.Store;
using Sef.Local.Data;

namespace Sef.Local;

public sealed class LocalSigningGuard(ClockGuard clock, ILogger<LocalSigningGuard> logger) : ISigningGuard
{
    public async Task EnsureCanSignAsync(SefStoreContext db, SefRegister register, DateTimeOffset now, CancellationToken ct)
    {
        var restoredAt = await db.Set<LocalSettings>().AsNoTracking().Where(s => s.Id == 1).Select(s => s.RestoredAt).SingleOrDefaultAsync(ct);
        if (restoredAt is { } at && register.CreatedAt <= at)
        {
            throw new SefProblemException(ProblemCodes.RegisterRestored, 409,
                "This register was restored from a backup, so it can no longer issue coupons. Onboard a new POS number to keep selling.");
        }
        await clock.CheckAsync(db, register.TenantId, now, ct);
    }

    public void Signed(Guid tenantId, DateTimeOffset issuedAt)
    {
        try
        {
            clock.Signed(tenantId, issuedAt);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The clock guard could not record a signed coupon for tenant {TenantId}.", tenantId);
        }
    }
}
