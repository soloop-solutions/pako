using Microsoft.EntityFrameworkCore;
using Sef.Contracts;
using Sef.Core.Store;

namespace Sef.Core.Signing;

public interface IClockFloor
{
    Task<DateTimeOffset> HighestAsync(SefStoreContext db, Guid tenantId, CancellationToken ct);
}

public sealed class CouponClockFloor : IClockFloor
{
    public static readonly CouponClockFloor Instance = new();

    private static readonly string Training = CouponKind.Training.ToString();

    public async Task<DateTimeOffset> HighestAsync(SefStoreContext db, Guid tenantId, CancellationToken ct)
    {
        var stored = await db.Coupons.AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.Kind != Training)
            .OrderByDescending(c => c.IssuedAt)
            .Select(c => (DateTime?)c.IssuedAt)
            .FirstOrDefaultAsync(ct);
        return stored is { } s ? new DateTimeOffset(DateTime.SpecifyKind(s, DateTimeKind.Utc)) : DateTimeOffset.MinValue;
    }
}
