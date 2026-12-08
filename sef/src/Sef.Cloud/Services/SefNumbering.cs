using Microsoft.EntityFrameworkCore;
using Sef.Cloud.Data;
using Sef.Fiscal.Xk.Issuing;

namespace Sef.Cloud.Services;

public sealed class SefNumbering(SefDbContext db) : IFiscalNumbering
{
    public async Task<(ulong CouponId, int DailyNumber)> ReserveNextAsync(Guid companyId, Guid registerId, int branch, int pos, DateTimeOffset time, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Coupon numbering must run inside the caller's transaction.");
        }

        var tenantId = companyId;
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({$"{tenantId}:{branch}:{pos}"}, 0))", ct);

        var first = CouponIds.CouponIdFor(branch, pos, 1);
        var last = CouponIds.CouponIdFor(branch, pos, CouponIds.LastSequence);
        var max = await db.Coupons.Where(c => c.TenantId == tenantId && c.CouponId >= first && c.CouponId <= last)
            .MaxAsync(c => (long?)c.CouponId, ct);
        if (max == last)
        {
            throw new FiscalCouponIdRangeExhaustedException();
        }
        var couponId = (max ?? first - 1) + 1;

        var local = KosovoTime.LocalTime(time.UtcDateTime).Date;
        var day = KosovoTime.UtcFromLocal(local);
        var next = KosovoTime.UtcFromLocal(local.AddDays(1));
        var daily = await db.Coupons.CountAsync(c => c.TenantId == tenantId && c.RegisterId == registerId && c.IssuedAt >= day && c.IssuedAt < next, ct) + 1;

        return ((ulong)couponId, daily);
    }
}
