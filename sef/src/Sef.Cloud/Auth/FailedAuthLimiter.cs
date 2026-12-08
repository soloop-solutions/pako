using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Sef.Cloud.Auth;

public sealed class FailedAuthLimiter(TimeProvider clock)
{
    public const int PermitLimit = 10;
    public const int MaxEntries = 50_000;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, Counter> _counters = new(StringComparer.Ordinal);
    private readonly object _sweepLock = new();
    private long _lastSweepTicks = clock.GetUtcNow().UtcTicks;
    private int _entries;
    private int _sweeps;

    public int EntryCount => Volatile.Read(ref _entries);

    public int Sweeps => Volatile.Read(ref _sweeps);

    public static string KeyFor(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4().ToString();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    public bool TryRecordFailure(string client, out TimeSpan retryAfter)
    {
        var now = clock.GetUtcNow();
        SweepIfDue(now);
        if (!_counters.TryGetValue(client, out var counter))
        {
            if (Interlocked.Increment(ref _entries) > MaxEntries)
            {
                Interlocked.Decrement(ref _entries);
                retryAfter = AtLeastOneSecond(LastSweep + Window - now);
                return false;
            }
            var created = new Counter(now);
            counter = _counters.GetOrAdd(client, created);
            if (!ReferenceEquals(counter, created)) Interlocked.Decrement(ref _entries);
        }
        lock (counter)
        {
            if (now - counter.WindowStart >= Window)
            {
                counter.WindowStart = now;
                counter.Failures = 0;
            }
            counter.Failures++;
            retryAfter = AtLeastOneSecond(counter.WindowStart + Window - now);
            return counter.Failures <= PermitLimit;
        }
    }

    private void SweepIfDue(DateTimeOffset now)
    {
        if (now - LastSweep < Window) return;
        lock (_sweepLock)
        {
            if (now - LastSweep < Window) return;
            Volatile.Write(ref _lastSweepTicks, now.UtcTicks);
            Interlocked.Increment(ref _sweeps);
            foreach (var (key, counter) in _counters)
            {
                if (now - counter.WindowStart >= Window && _counters.TryRemove(key, out _)) Interlocked.Decrement(ref _entries);
            }
        }
    }

    private DateTimeOffset LastSweep => new(Volatile.Read(ref _lastSweepTicks), TimeSpan.Zero);

    private static TimeSpan AtLeastOneSecond(TimeSpan value) => value < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : value;

    private sealed class Counter(DateTimeOffset windowStart)
    {
        public DateTimeOffset WindowStart { get; set; } = windowStart;
        public int Failures { get; set; }
    }
}
