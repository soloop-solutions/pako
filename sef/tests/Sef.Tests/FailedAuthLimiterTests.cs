using System.Net;
using Sef.Cloud.Auth;

namespace Sef.Tests;

public class FailedAuthLimiterTests
{
    [Fact]
    public void Limiter_ManyDistinctKeys_StaysBounded()
    {
        var clock = MutableClock.StartingNow();
        var limiter = new FailedAuthLimiter(clock);
        var refused = 0;

        for (var i = 0; i < FailedAuthLimiter.MaxEntries + 500; i++)
        {
            if (!limiter.TryRecordFailure($"key-{i}", out _)) refused++;
            Assert.True(limiter.EntryCount <= FailedAuthLimiter.MaxEntries);
        }

        Assert.Equal(500, refused);
        Assert.Equal(FailedAuthLimiter.MaxEntries, limiter.EntryCount);
        Assert.True(limiter.TryRecordFailure("key-0", out _));
        Assert.False(limiter.TryRecordFailure("fresh", out var retryAfter));
        Assert.True(retryAfter > TimeSpan.Zero);

        clock.Now = clock.Now.Add(FailedAuthLimiter.Window);
        Assert.True(limiter.TryRecordFailure("fresh", out _));
        Assert.Equal(1, limiter.EntryCount);
    }

    [Fact]
    public void Limiter_Sweeps_OncePerWindow()
    {
        var clock = MutableClock.StartingNow();
        var limiter = new FailedAuthLimiter(clock);

        for (var i = 0; i < 1000; i++) limiter.TryRecordFailure($"a-{i}", out _);
        Assert.Equal(0, limiter.Sweeps);

        clock.Now = clock.Now.AddSeconds(61);
        for (var i = 0; i < 1000; i++) limiter.TryRecordFailure($"b-{i}", out _);
        Assert.Equal(1, limiter.Sweeps);
        Assert.Equal(1000, limiter.EntryCount);

        clock.Now = clock.Now.AddSeconds(30);
        for (var i = 0; i < 1000; i++) limiter.TryRecordFailure($"c-{i}", out _);
        Assert.Equal(1, limiter.Sweeps);
        Assert.Equal(2000, limiter.EntryCount);

        clock.Now = clock.Now.AddSeconds(31);
        limiter.TryRecordFailure("d", out _);
        Assert.Equal(2, limiter.Sweeps);
        Assert.Equal(1001, limiter.EntryCount);
    }

    [Fact]
    public void Limiter_Ipv6SamePrefix_SharesBucket()
    {
        var first = FailedAuthLimiter.KeyFor(IPAddress.Parse("2001:db8:1:2::1"));

        Assert.Equal(first, FailedAuthLimiter.KeyFor(IPAddress.Parse("2001:db8:1:2:ffff:eeee:dddd:9")));
        Assert.NotEqual(first, FailedAuthLimiter.KeyFor(IPAddress.Parse("2001:db8:1:3::1")));
        Assert.Equal("10.0.0.1", FailedAuthLimiter.KeyFor(IPAddress.Parse("::ffff:10.0.0.1")));
        Assert.Equal("10.0.0.1", FailedAuthLimiter.KeyFor(IPAddress.Parse("10.0.0.1")));
        Assert.Equal("unknown", FailedAuthLimiter.KeyFor(null));

        var limiter = new FailedAuthLimiter(MutableClock.StartingNow());
        for (var i = 1; i <= FailedAuthLimiter.PermitLimit; i++)
        {
            Assert.True(limiter.TryRecordFailure(FailedAuthLimiter.KeyFor(IPAddress.Parse($"2001:db8:1:2::{i:x}")), out _));
        }
        Assert.False(limiter.TryRecordFailure(FailedAuthLimiter.KeyFor(IPAddress.Parse("2001:db8:1:2::abcd")), out _));
        Assert.True(limiter.TryRecordFailure(FailedAuthLimiter.KeyFor(IPAddress.Parse("2001:db8:1:3::1")), out _));
    }
}
