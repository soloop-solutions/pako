using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sef.Contracts;
using Sef.Core.Store;

namespace Sef.Core.Signing;

public sealed class ClockGuardOptions
{
    public TimeSpan BackwardsTolerance { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan JumpTolerance { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan AtkDriftLimit { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan AtkReanchorWithin { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan StableReanchorAfter { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan StableTolerance { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan ForwardHealLimit { get; init; } = TimeSpan.FromHours(2);
}

public sealed record ClockRefusal(Guid TenantId, DateTimeOffset At, string Reason, string Kind = AuditKinds.ClockRefused);

public sealed class ClockGuard
{
    private sealed record Mark(DateTimeOffset Wall, long Mono);

    private readonly TimeProvider _wall;
    private readonly IMonotonicClock _mono;
    private readonly ClockGuardOptions _options;
    private readonly ILogger<ClockGuard> _logger;
    private readonly IClockFloor _floor;
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _highest = new();
    private readonly ConcurrentDictionary<Guid, bool> _refusing = new();
    private readonly ConcurrentQueue<ClockRefusal> _refusals = new();
    private Mark _anchor;
    private Mark? _atk;
    private Mark? _jumpSeen;

    public ClockGuard(TimeProvider wall, IMonotonicClock mono, ClockGuardOptions options, ILogger<ClockGuard> logger, IClockFloor? floor = null)
    {
        _floor = floor ?? CouponClockFloor.Instance;
        _wall = wall;
        _mono = mono;
        _options = options;
        _logger = logger;
        _anchor = new Mark(wall.GetUtcNow(), mono.ElapsedMilliseconds);
    }

    public bool HasRefusals => !_refusals.IsEmpty;

    public async Task CheckAsync(SefStoreContext db, Guid tenantId, DateTimeOffset now, CancellationToken ct)
    {
        var reason = await RefusalAsync(db, tenantId, now, ct);
        if (reason is null)
        {
            _refusing[tenantId] = false;
            return;
        }
        var wasRefusing = true;
        _refusing.AddOrUpdate(tenantId, _ => { wasRefusing = false; return true; }, (_, previous) => { wasRefusing = previous; return true; });
        if (!wasRefusing)
        {
            _refusals.Enqueue(new ClockRefusal(tenantId, now, reason));
            _logger.LogError("Fiscal signing refused for tenant {TenantId}: {Reason}", tenantId, reason);
        }
        throw new SefProblemException(ProblemCodes.ClockRejected, 409, reason);
    }

    public void Signed(Guid tenantId, DateTimeOffset issuedAt)
    {
        while (_highest.TryGetValue(tenantId, out var current) && issuedAt > current && !_highest.TryUpdate(tenantId, issuedAt, current))
        {
        }
        Volatile.Write(ref _anchor, new Mark(issuedAt, _mono.ElapsedMilliseconds));
    }

    public void ObserveServerTime(DateTimeOffset serverTime)
    {
        var mono = _mono.ElapsedMilliseconds;
        var wall = _wall.GetUtcNow();
        Volatile.Write(ref _atk, new Mark(serverTime, mono));
        if ((serverTime - wall).Duration() <= _options.AtkReanchorWithin) Volatile.Write(ref _anchor, new Mark(wall, mono));
    }

    public void Acknowledge(Guid tenantId)
    {
        Volatile.Write(ref _atk, null);
        Volatile.Write(ref _anchor, new Mark(_wall.GetUtcNow(), _mono.ElapsedMilliseconds));
        _refusing[tenantId] = false;
    }

    public async Task WriteRefusalsAsync(SefStoreContext db, CancellationToken ct)
    {
        var taken = new List<ClockRefusal>();
        while (_refusals.TryDequeue(out var refusal)) taken.Add(refusal);
        if (taken.Count == 0) return;
        try
        {
            await using var tx = await db.Dialect.BeginWriteAsync(db, ct);
            foreach (var refusal in taken)
            {
                db.AuditEvents.Add(new SefAuditEvent
                {
                    Id = Guid.NewGuid(), TenantId = refusal.TenantId, Kind = refusal.Kind, At = refusal.At.UtcDateTime, Detail = refusal.Reason,
                });
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            db.ChangeTracker.Clear();
            foreach (var refusal in taken) _refusals.Enqueue(refusal);
            throw;
        }
    }

    private async Task<string?> RefusalAsync(SefStoreContext db, Guid tenantId, DateTimeOffset now, CancellationToken ct)
    {
        var highest = await HighestAsync(db, tenantId, ct);
        if (highest - now > _options.BackwardsTolerance)
        {
            return $"The computer clock ({now:yyyy-MM-dd HH:mm:ss} UTC) is earlier than the last fiscal coupon ({highest:yyyy-MM-dd HH:mm:ss} UTC). " +
                "Correct the date and time before issuing.";
        }

        var mono = _mono.ElapsedMilliseconds;
        var atk = Volatile.Read(ref _atk);
        if (atk is not null && (now - Projected(atk, mono)).Duration() <= _options.AtkReanchorWithin)
        {
            Volatile.Write(ref _anchor, new Mark(now, mono));
        }
        var anchor = Volatile.Read(ref _anchor);
        var jump = now - anchor.Wall - TimeSpan.FromMilliseconds(mono - anchor.Mono);
        if (jump.Duration() > _options.JumpTolerance && (jump > _options.ForwardHealLimit || !StableSinceJump(tenantId, anchor, jump, now, mono)))
        {
            return $"The computer clock jumped by {Minutes(jump)} minutes while Sef.Local was running. " + (jump > _options.ForwardHealLimit
                ? "Set the correct date and time and restart PAKO."
                : "Set the correct date and time; issuing resumes once the clock has run steadily for a minute.");
        }
        Volatile.Write(ref _jumpSeen, null);

        if (atk is not null)
        {
            var drift = now - Projected(atk, mono);
            if (drift.Duration() > _options.AtkDriftLimit)
            {
                return $"The computer clock differs from ATK's clock by {Minutes(drift)} minutes. Correct the date and time before issuing.";
            }
        }
        return null;
    }

    private bool StableSinceJump(Guid tenantId, Mark anchor, TimeSpan jump, DateTimeOffset now, long mono)
    {
        var seen = Volatile.Read(ref _jumpSeen);
        var current = new Mark(now, mono);
        if (seen is null)
        {
            Volatile.Write(ref _jumpSeen, current);
            return false;
        }
        var monoElapsed = TimeSpan.FromMilliseconds(mono - seen.Mono);
        if ((now - seen.Wall - monoElapsed).Duration() > _options.StableTolerance)
        {
            Volatile.Write(ref _jumpSeen, current);
            return false;
        }
        if (monoElapsed < _options.StableReanchorAfter) return false;
        Volatile.Write(ref _anchor, current);
        var detail = $"Re-anchored after the clock ran steady for {(int)monoElapsed.TotalSeconds} s following a jump of {Minutes(jump)} minutes: " +
            $"anchor {anchor.Wall:yyyy-MM-dd HH:mm:ss} UTC -> {now:yyyy-MM-dd HH:mm:ss} UTC.";
        _refusals.Enqueue(new ClockRefusal(tenantId, now, detail, AuditKinds.ClockReanchored));
        _logger.LogWarning("Fiscal signing re-anchored for tenant {TenantId}: {Detail}", tenantId, detail);
        return true;
    }

    private async Task<DateTimeOffset> HighestAsync(SefStoreContext db, Guid tenantId, CancellationToken ct)
    {
        if (_highest.TryGetValue(tenantId, out var cached)) return cached;
        var highest = await _floor.HighestAsync(db, tenantId, ct);
        return _highest.AddOrUpdate(tenantId, highest, (_, current) => current > highest ? current : highest);
    }

    private static DateTimeOffset Projected(Mark atk, long mono) => atk.Wall + TimeSpan.FromMilliseconds(mono - atk.Mono);

    private static string Minutes(TimeSpan span) => span.TotalMinutes.ToString("+0.0;-0.0", System.Globalization.CultureInfo.InvariantCulture);
}
