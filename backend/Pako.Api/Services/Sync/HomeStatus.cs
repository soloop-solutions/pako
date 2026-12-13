using Pako.Domain.Sync;

namespace Pako.Api.Services.Sync;

public sealed record HomeFlags(bool Offline, bool ClockSkew, bool UnsentOld, bool FiscalAttention)
{
    public static readonly HomeFlags None = new(false, false, false, false);
}

public static class HomeStatus
{
    public static readonly TimeSpan SkewLimit = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan UnsentLimit = TimeSpan.FromHours(1);

    public static HomeFlags Evaluate(SyncHome home, DateTimeOffset now)
    {
        if (home.RevokedAt is not null) return HomeFlags.None;

        var offline = (home.LastSeenAt ?? home.PairedAt) is { } seen && now - seen > TimeSpan.FromHours(home.OfflineAfterHours);
        var skew = home.ClockSkewMs is { } ms && Math.Abs(ms) > (long)SkewLimit.TotalMilliseconds;
        var unsentOld = home.OldestUnsentAt is { } oldest
            && now - oldest.AddMilliseconds(-(home.ClockSkewMs ?? 0)) > UnsentLimit;
        var fiscal = (home.FiscalPast24h ?? 0) > 0 || (home.FiscalPast36h ?? 0) > 0 || (home.FiscalOverdue ?? 0) > 0 || (home.FiscalRejected ?? 0) > 0;
        return new HomeFlags(offline, skew, unsentOld, fiscal);
    }
}
