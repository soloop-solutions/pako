using Microsoft.Extensions.Logging.Abstractions;
using Pako.Api.Services.Fiscal;

namespace Pako.Tests;

public class AtkClockDriftTests
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class DatedHandler(DateTimeOffset? date) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            response.Headers.Date = date;
            return Task.FromResult(response);
        }
    }

    private static async Task<AtkClockDrift?> Call(DateTimeOffset? atkDate, DateTimeOffset localNow)
    {
        var monitor = new AtkClockDriftMonitor();
        var handler = new AtkClockDriftHandler(monitor, new FixedClock(localNow), NullLogger<AtkClockDriftHandler>.Instance)
        {
            InnerHandler = new DatedHandler(atkDate),
        };
        using var client = new HttpClient(handler);
        await client.GetAsync("https://atk.test/");
        return monitor.Last;
    }

    [Fact]
    public async Task Handler_RecordsOffsetFromAtkDateHeader_Neni26_5()
    {
        var now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var drift = await Call(now.AddSeconds(2), now);
        Assert.NotNull(drift);
        Assert.Equal(TimeSpan.FromSeconds(2), drift.Offset);
        Assert.False(drift.OutOfTolerance);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(-30)]
    public async Task Handler_FlagsDriftBeyondTolerance_Neni26_5(int seconds)
    {
        var now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var drift = await Call(now.AddSeconds(seconds), now);
        Assert.NotNull(drift);
        Assert.True(drift.OutOfTolerance);
    }

    [Fact]
    public async Task Handler_IgnoresResponseWithoutDateHeader()
    {
        var drift = await Call(null, new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero));
        Assert.Null(drift);
    }
}
