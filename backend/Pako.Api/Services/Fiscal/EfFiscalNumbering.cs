using Microsoft.EntityFrameworkCore;
using Pako.Fiscal.Xk;
using Pako.Fiscal.Xk.Issuing;
using Pako.Infrastructure;

namespace Pako.Api.Services.Fiscal;

public sealed class EfFiscalNumbering(PakoDbContext db) : IFiscalNumbering
{
    public async Task<(ulong CouponId, int DailyNumber)> ReserveNextAsync(Guid companyId, Guid registerId, int branch, int pos, DateTimeOffset time, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Coupon numbering must run inside the caller's transaction.");
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({$"{companyId}:{branch}:{pos}"}, 0))", ct);

        var first = PosService.CouponIdFor(branch, pos, 1);
        var last = PosService.CouponIdFor(branch, pos, 9_999_999_999L);
        var max = await db.FiscalDocuments.Where(d => d.CompanyId == companyId && d.CouponId >= first && d.CouponId <= last)
            .MaxAsync(d => (long?)d.CouponId, ct);
        if (max == last)
        {
            throw new FiscalCouponIdRangeExhaustedException();
        }
        var couponId = (max ?? first - 1) + 1;

        var local = PosService.LocalTime(time.UtcDateTime).Date;
        var day = PosService.UtcFromLocal(local);
        var next = PosService.UtcFromLocal(local.AddDays(1));
        var daily = await db.FiscalDocuments.CountAsync(d => d.RegisterId == registerId && d.IssuedAt >= day && d.IssuedAt < next, ct) + 1;

        return ((ulong)couponId, daily);
    }
}

public sealed class FiscalCouponIdRangeExhaustedException() : FiscalCouponException("The coupon number range of this register is exhausted.");
