using Pako.Api.Services.Sync;

namespace Pako.Tests;

public sealed class SyncCloudClientTests
{
    [Theory]
    [InlineData(0L, 30)]
    [InlineData(102_399L, 30)]
    [InlineData(102_400L, 31)]
    [InlineData(16L * 1024 * 1024, 30 + 163)]
    [InlineData(1024L * 1024 * 1024, 600)]
    public void RequestTimeout_ScalesWithBodySize_CappedAtTenMinutes(long bytes, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), SyncCloudClient.RequestTimeout(bytes));
    }
}
