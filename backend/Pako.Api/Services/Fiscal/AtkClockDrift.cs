namespace Pako.Api.Services.Fiscal;

public sealed record AtkClockDrift(TimeSpan Offset, DateTimeOffset MeasuredAt, bool OutOfTolerance);

public sealed class AtkClockDriftMonitor
{
    public static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(5);

    private AtkClockDrift? _last;

    public AtkClockDrift? Last => Volatile.Read(ref _last);

    public AtkClockDrift Record(DateTimeOffset atkTime, DateTimeOffset localTime)
    {
        var offset = atkTime - localTime;
        var drift = new AtkClockDrift(offset, localTime, offset.Duration() > Tolerance);
        Volatile.Write(ref _last, drift);
        return drift;
    }
}

public sealed class AtkClockDriftHandler(AtkClockDriftMonitor monitor, TimeProvider clock, ILogger<AtkClockDriftHandler> logger) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (response.Headers.Date is { } atkTime)
        {
            var drift = monitor.Record(atkTime, clock.GetUtcNow());
            if (drift.OutOfTolerance)
            {
                logger.LogWarning("Server clock differs from ATK's by {OffsetSeconds:F1} s (tolerance {ToleranceSeconds} s). Fiscal coupons are stamped with the server clock; fix the host's time synchronization.",
                    drift.Offset.TotalSeconds, AtkClockDriftMonitor.Tolerance.TotalSeconds);
            }
        }
        return response;
    }
}
