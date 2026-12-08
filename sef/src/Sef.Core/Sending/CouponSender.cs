namespace Sef.Core.Sending;

public static class SendPolicy
{
    public const int MaxAttempts = 10;
    public const int BatchSize = 20;
    public const int ErrorMaxLength = 1000;
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan OfflineDeadline = TimeSpan.FromHours(48);

    public static TimeSpan BackoffFor(int attempt) => attempt switch
    {
        <= 1 => TimeSpan.FromMinutes(1),
        2 => TimeSpan.FromMinutes(5),
        3 => TimeSpan.FromMinutes(15),
        _ => TimeSpan.FromHours(1),
    };

    public static string? Truncate(string? value) => value is { Length: > ErrorMaxLength } ? value[..ErrorMaxLength] : value;
}

public enum SendState
{
    Pending,
    Accepted,
    Rejected,
}

public abstract record AtkResult
{
    public sealed record Accepted(ulong TransactionId) : AtkResult;

    public sealed record Rejected(int StatusCode, string Error) : AtkResult;

    public sealed record Unavailable(string Message) : AtkResult;
}

public sealed record SendOutcome(SendState State, ulong? AtkTransactionNo, string? AtkError, DateTime? SentAt, int Attempts, DateTime? NextRetryAt);

public static class CouponSender
{
    public static bool MaySendAutomatically(int attempts) => attempts < SendPolicy.MaxAttempts;

    public static SendOutcome ApplyResult(int attempt, AtkResult result, DateTime now) => result switch
    {
        AtkResult.Accepted a => new SendOutcome(SendState.Accepted, a.TransactionId, null, now, attempt, null),
        AtkResult.Rejected r => new SendOutcome(SendState.Rejected, null, SendPolicy.Truncate(r.Error), null, attempt, null),
        AtkResult.Unavailable u => new SendOutcome(SendState.Pending, null, SendPolicy.Truncate(u.Message), null, attempt,
            MaySendAutomatically(attempt) ? now + SendPolicy.BackoffFor(attempt) : null),
        _ => throw new ArgumentOutOfRangeException(nameof(result)),
    };
}
