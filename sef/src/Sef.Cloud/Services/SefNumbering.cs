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
        await LockRangeAsync(db, tenantId, branch, pos, ct);

        var first = CouponIds.CouponIdFor(branch, pos, 1);
        var last = CouponIds.CouponIdFor(branch, pos, CouponIds.LastSequence);
        var max = await RangeMaxAsync(db, tenantId, branch, pos, ct);
        var floor = await db.Registers.Where(r => r.TenantId == tenantId && r.Branch == branch && r.Pos == pos)
            .MaxAsync(r => (long?)r.CouponIdFloor, ct) ?? 0;
        var top = Math.Max(max ?? first - 1, floor);
        if (top >= last)
        {
            throw new FiscalCouponIdRangeExhaustedException();
        }
        var couponId = top + 1;

        var local = KosovoTime.LocalTime(time.UtcDateTime).Date;
        var day = KosovoTime.UtcFromLocal(local);
        var next = KosovoTime.UtcFromLocal(local.AddDays(1));
        var highest = await db.Coupons.Where(c => c.TenantId == tenantId && c.RegisterId == registerId && c.IssuedAt >= day && c.IssuedAt < next)
            .MaxAsync(c => (int?)c.DailyNumber, ct) ?? 0;
        var localDay = DateOnly.FromDateTime(local);
        var dailyFloor = await db.Registers.Where(r => r.TenantId == tenantId && r.Id == registerId && r.DailyNumberFloorDate == localDay)
            .Select(r => (int?)r.DailyNumberFloor).SingleOrDefaultAsync(ct) ?? 0;
        var daily = Math.Max(highest, dailyFloor) + 1;

        return ((ulong)couponId, daily);
    }

    public static Task LockRangeAsync(SefDbContext db, Guid tenantId, int branch, int pos, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({$"{tenantId}:{branch}:{pos}"}, 0))", ct);

    public static Task<long?> RangeMaxAsync(SefDbContext db, Guid tenantId, int branch, int pos, CancellationToken ct)
    {
        var first = CouponIds.CouponIdFor(branch, pos, 1);
        var last = CouponIds.CouponIdFor(branch, pos, CouponIds.LastSequence);
        return db.Coupons.Where(c => c.TenantId == tenantId && c.CouponId >= first && c.CouponId <= last).MaxAsync(c => (long?)c.CouponId, ct);
    }
}
