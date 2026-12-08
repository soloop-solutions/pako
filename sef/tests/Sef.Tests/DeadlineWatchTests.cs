using Sef.Core.Sending;

namespace Sef.Tests;

public class DeadlineWatchTests
{
    private static readonly DateTime Issued = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(0, 0, 0, DeadlineBand.OnTime)]
    [InlineData(23, 59, 59, DeadlineBand.OnTime)]
    [InlineData(24, 0, 0, DeadlineBand.Past24h)]
    [InlineData(35, 59, 59, DeadlineBand.Past24h)]
    [InlineData(36, 0, 0, DeadlineBand.Past36h)]
    [InlineData(47, 59, 59, DeadlineBand.Past36h)]
    [InlineData(48, 0, 0, DeadlineBand.Overdue)]
    public void Band_Boundaries(int hours, int minutes, int seconds, DeadlineBand expected)
    {
        var now = Issued.Add(new TimeSpan(hours, minutes, seconds));

        Assert.Equal(expected, DeadlineWatch.Band(Issued, Issued + SendPolicy.OfflineDeadline, now));
    }

    [Fact]
    public void Band_SendByExactlyNow_IsOverdue() =>
        Assert.Equal(DeadlineBand.Overdue, DeadlineWatch.Band(Issued, Issued.AddHours(1), Issued.AddHours(1)));

    [Fact]
    public void Band_NoSendBy_NeverOverdue() =>
        Assert.Equal(DeadlineBand.Past36h, DeadlineWatch.Band(Issued, null, Issued.AddHours(60)));
}
