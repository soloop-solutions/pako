using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Sef.Contracts;
using Sef.Core.Signing;
using Sef.Core.Store;
using Sef.Fiscal.Xk.Issuing;
using Sef.Local.Data;

namespace Sef.Local;

public sealed class LocalClockFloor : IClockFloor
{
    private static readonly string Training = CouponKind.Training.ToString();

    public async Task<DateTimeOffset> HighestAsync(SefStoreContext db, Guid tenantId, CancellationToken ct)
    {
        var settings = await db.Set<LocalSettings>().AsNoTracking().Where(s => s.Id == 1)
            .Select(s => new { s.TenantId, s.ClockFloor, s.ClockFloorMarks }).SingleOrDefaultAsync(ct);
        if (settings?.ClockFloor is not { } floor || settings.TenantId != tenantId) return await CouponClockFloor.Instance.HighestAsync(db, tenantId, ct);

        var marks = ParseMarks(settings.ClockFloorMarks);
        var later = await db.Coupons.AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.Kind != Training && c.IssuedAt > floor)
            .Select(c => new { c.CouponId, c.IssuedAt })
            .ToListAsync(ct);
        var highest = later.Where(c => !marks.TryGetValue(Range(c.CouponId), out var mark) || c.CouponId > mark)
            .Select(c => c.IssuedAt)
            .Append(floor)
            .Max();
        return new DateTimeOffset(DateTime.SpecifyKind(highest, DateTimeKind.Utc));
    }

    public static async Task<string> MarksAsync(LocalDbContext db, Guid tenantId, CancellationToken ct)
    {
        var highest = await db.Coupons.AsNoTracking().Where(c => c.TenantId == tenantId)
            .GroupBy(c => c.RegisterId).Select(g => g.Max(c => c.CouponId)).ToListAsync(ct);
        return string.Join(',', highest.Order().Select(id => id.ToString(CultureInfo.InvariantCulture)));
    }

    private static Dictionary<long, long> ParseMarks(string? marks) =>
        (marks ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(m => long.Parse(m, CultureInfo.InvariantCulture))
            .GroupBy(Range)
            .ToDictionary(g => g.Key, g => g.Max());

    private static long Range(long couponId) => couponId / (CouponIds.LastSequence + 1);
}
