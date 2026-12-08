using Pako.Domain.Sync;

namespace Pako.Tests;

public sealed class SyncLotKeyTests
{
    [Fact]
    public void LotKey_RemainderKeyedEmpty_ZerosOmitted()
    {
        Assert.Equal("", SyncLotKey.Of(null));
        Assert.Equal("", SyncLotKey.Of(""));
        Assert.Equal("L-1", SyncLotKey.Of("L-1"));

        var split = SyncLotKey.Split(7m, new[] { ("A", 3m), ("B", 2m), ("C", 0m), ("A", 1m) });

        Assert.Equal(new[] { ("A", 4m), ("B", 2m), ("", 1m) }, split);
        Assert.Equal(new[] { ("A", 5m) }, SyncLotKey.Split(5m, new[] { ("A", 5m) }));
        Assert.Equal(new[] { ("", 2m) }, SyncLotKey.Split(2m, Array.Empty<(string, decimal)>()));
        Assert.Empty(SyncLotKey.Split(0m, Array.Empty<(string, decimal)>()));
    }
}
