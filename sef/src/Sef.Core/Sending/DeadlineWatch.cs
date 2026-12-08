using Microsoft.EntityFrameworkCore;
using Sef.Contracts;
using Sef.Core.Store;
using CouponState = Sef.Core.Store.CouponState;

namespace Sef.Core.Sending;

public enum DeadlineBand
{
    OnTime,
    Past24h,
    Past36h,
    Overdue,
}

public static class DeadlineWatch
{
    public static readonly TimeSpan Warn = TimeSpan.FromHours(24);
    public static readonly TimeSpan Alarm = TimeSpan.FromHours(36);

    public static DeadlineBand Band(DateTime issuedAt, DateTime? sendBy, DateTime now)
    {
        if (sendBy is { } by && by <= now) return DeadlineBand.Overdue;
        var age = now - issuedAt;
        if (age >= Alarm) return DeadlineBand.Past36h;
        if (age >= Warn) return DeadlineBand.Past24h;
        return DeadlineBand.OnTime;
    }

    public static async Task<OutboxStatusResponse> StatusAsync(SefStoreContext db, Guid tenantId, Guid? registerId, DateTime now, CancellationToken ct)
    {
        var pending = await db.Coupons.AsNoTracking()
            .Where(c => c.TenantId == tenantId && (registerId == null || c.RegisterId == registerId) && c.State == CouponState.Pending)
            .Select(c => new { c.IssuedAt, c.SendBy })
            .ToListAsync(ct);
        var rejected = await db.Coupons.AsNoTracking()
            .CountAsync(c => c.TenantId == tenantId && (registerId == null || c.RegisterId == registerId) && c.State == CouponState.Rejected, ct);

        var bands = pending.Select(c => Band(c.IssuedAt, c.SendBy, now)).ToList();
        DateTimeOffset? oldest = pending.Count == 0
            ? null
            : new DateTimeOffset(DateTime.SpecifyKind(pending.Min(c => c.IssuedAt), DateTimeKind.Utc));
        return new OutboxStatusResponse(pending.Count, oldest, bands.Count(b => b == DeadlineBand.Past24h), bands.Count(b => b == DeadlineBand.Past36h),
            bands.Count(b => b == DeadlineBand.Overdue), rejected);
    }
}
