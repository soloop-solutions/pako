using System.Collections.Concurrent;

namespace Sef.Cloud.Auth;

public sealed class FailedAuthLimiter(TimeProvider clock)
{
    public const int PermitLimit = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private const int SweepThreshold = 10_000;

    private readonly ConcurrentDictionary<string, Counter> _counters = new(StringComparer.Ordinal);

    public bool TryRecordFailure(string client, out TimeSpan retryAfter)
    {
        var now = clock.GetUtcNow();
        if (_counters.Count > SweepThreshold) Sweep(now);
        var counter = _counters.GetOrAdd(client, _ => new Counter(now));
        lock (counter)
        {
            if (now - counter.WindowStart >= Window)
            {
                counter.WindowStart = now;
                counter.Failures = 0;
            }
            counter.Failures++;
            retryAfter = counter.WindowStart + Window - now;
            return counter.Failures <= PermitLimit;
        }
    }

    private void Sweep(DateTimeOffset now)
    {
        foreach (var (key, counter) in _counters)
        {
            if (now - counter.WindowStart >= Window) _counters.TryRemove(key, out _);
        }
    }

    private sealed class Counter(DateTimeOffset windowStart)
    {
        public DateTimeOffset WindowStart { get; set; } = windowStart;
        public int Failures { get; set; }
    }
}
