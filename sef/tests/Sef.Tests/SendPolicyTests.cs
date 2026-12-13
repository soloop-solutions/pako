using Sef.Core.Sending;

namespace Sef.Tests;

public class SendPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Policy_MatchesPako()
    {
        Assert.Equal(10, SendPolicy.MaxAttempts);
        Assert.Equal(20, SendPolicy.BatchSize);
        Assert.Equal(TimeSpan.FromMinutes(2), SendPolicy.Grace);
        Assert.Equal(TimeSpan.FromMinutes(5), SendPolicy.Lease);
        Assert.Equal(TimeSpan.FromHours(48), SendPolicy.OfflineDeadline);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    [InlineData(3, 15)]
    [InlineData(4, 60)]
    [InlineData(9, 60)]
    [InlineData(10, 60)]
    public void BackoffFor_IsOneFiveFifteenSixtyMinutes(int attempt, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), SendPolicy.BackoffFor(attempt));

    [Fact]
    public void Accepted_StoresTheTransaction_AndStopsRetrying()
    {
        var outcome = CouponSender.ApplyResult(3, new AtkResult.Accepted(4242), Now);

        Assert.Equal(new SendOutcome(SendState.Accepted, 4242UL, null, Now, 3, null), outcome);
    }

    [Fact]
    public void Rejected_IsTerminal()
    {
        var outcome = CouponSender.ApplyResult(1, new AtkResult.Rejected(400, "bad coupon"), Now);

        Assert.Equal(new SendOutcome(SendState.Rejected, null, "bad coupon", null, 1, null), outcome);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    [InlineData(3, 15)]
    [InlineData(4, 60)]
    [InlineData(9, 60)]
    public void Unavailable_StaysPending_WithBackoff(int attempt, int minutes)
    {
        var outcome = CouponSender.ApplyResult(attempt, new AtkResult.Unavailable("down"), Now);

        Assert.Equal(new SendOutcome(SendState.Pending, null, "down", null, attempt, Now.AddMinutes(minutes)), outcome);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(50)]
    public void Unavailable_PastTheAlertThreshold_KeepsRetryingHourly(int attempt)
    {
        var outcome = CouponSender.ApplyResult(attempt, new AtkResult.Unavailable("down"), Now);

        Assert.Equal(new SendOutcome(SendState.Pending, null, "down", null, attempt, Now.AddHours(1)), outcome);
    }

    [Fact]
    public void Error_IsTruncatedToTheColumnMax()
    {
        var outcome = CouponSender.ApplyResult(1, new AtkResult.Rejected(400, new string('e', 3000)), Now);

        Assert.Equal(1000, outcome.AtkError!.Length);
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public void AlertThreshold_IsReachedOnceAtMaxAttempts(int attempt, bool expected) =>
        Assert.Equal(expected, CouponSender.ReachesAlertThreshold(attempt));

    [Theory]
    [InlineData(400)]
    [InlineData(409)]
    [InlineData(410)]
    [InlineData(413)]
    [InlineData(422)]
    public void Refusal_Terminal(int status) => Assert.Equal(RefusalClass.Terminal, AtkRefusalPolicy.Classify(status));

    [Theory]
    [InlineData(200)]
    [InlineData(408)]
    [InlineData(425)]
    [InlineData(429)]
    [InlineData(503)]
    public void Refusal_Retryable(int status) => Assert.Equal(RefusalClass.Retryable, AtkRefusalPolicy.Classify(status));

    [Theory]
    [InlineData(301)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    public void Refusal_SystemWide(int status) => Assert.Equal(RefusalClass.SystemWide, AtkRefusalPolicy.Classify(status));
}
