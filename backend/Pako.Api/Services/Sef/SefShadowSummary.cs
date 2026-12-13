using Microsoft.EntityFrameworkCore;
using Pako.Domain.Pos;
using Pako.Infrastructure;
using Sef.Fiscal.Xk.Issuing;

namespace Pako.Api.Services.Sef;

public sealed record SefShadowDay(DateOnly Date, int Matched, int Mismatch, int Failed);

public sealed class SefShadowSummary(PakoDbContext db)
{
    public const int MaxDays = 90;

    public async Task<List<SefShadowDay>> DailyAsync(Guid companyId, int days, DateTime nowUtc, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(days, MaxDays);
        var first = DateOnly.FromDateTime(KosovoTime.LocalTime(nowUtc)).AddDays(1 - days);
        var from = KosovoTime.UtcFromLocal(first.ToDateTime(TimeOnly.MinValue));
        var rows = await db.SefShadowResults.AsNoTracking()
            .Where(r => r.CompanyId == companyId && r.At >= from && r.At <= nowUtc)
            .Select(r => new { r.At, r.Outcome })
            .ToListAsync(ct);
        var byDay = rows.ToLookup(r => DateOnly.FromDateTime(KosovoTime.LocalTime(r.At)));
        return Enumerable.Range(0, days).Select(i => first.AddDays(i)).Select(d => new SefShadowDay(d,
            byDay[d].Count(r => r.Outcome == SefShadowOutcome.Matched),
            byDay[d].Count(r => r.Outcome == SefShadowOutcome.Mismatch),
            byDay[d].Count(r => r.Outcome == SefShadowOutcome.Failed))).ToList();
    }
}
