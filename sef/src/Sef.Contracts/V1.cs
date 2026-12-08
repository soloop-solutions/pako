using System.Text.Json.Serialization;

namespace Sef.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CouponKind
{
    Sale,
    Cancel,
    Return,
    Training,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PaymentKind
{
    Cash = 1,
    CreditCard = 2,
    Voucher = 3,
    Cheque = 4,
    CryptoCurrency = 5,
    Other = 6,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CouponState
{
    Issued,
    Pending,
    Sent,
    Accepted,
    Rejected,
    NotSent,
}

public record IssueLine(
    string Name,
    decimal Quantity,
    decimal UnitPrice,
    decimal LineTotal,
    string TaxLetter,
    string? CategoryCode,
    string? ItemCode,
    string? Unit = null);

public record IssuePayment(PaymentKind Kind, decimal Amount);

public record IssueCouponRequest(
    string IdempotencyKey,
    Guid RegisterId,
    CouponKind Kind,
    DateTimeOffset Time,
    string OperatorId,
    IReadOnlyList<IssueLine> Lines,
    IReadOnlyList<IssuePayment> Payments,
    long? ReferenceCouponId,
    decimal TotalDiscount);

public record CouponResponse(
    Guid Id,
    long CouponId,
    int DailyNumber,
    string VerificationNo,
    DateTimeOffset IssuedAt,
    string QrCode,
    string Details,
    string Signature,
    CouponState State,
    DateTimeOffset? SendBy,
    ulong? AtkTransactionNo,
    string? AtkError);

public record CouponListItem(Guid Id, string IdempotencyKey, long CouponId, string Kind, DateTimeOffset IssuedAt, CouponState State);

public record CouponListResponse(IReadOnlyList<CouponListItem> Items, int Total, int Page, int PageSize);

public record RejectedCouponListResponse(IReadOnlyList<CouponResponse> Items, int Total);

public record RegisterResponse(
    Guid Id,
    int Branch,
    int Pos,
    string? CertificateSubject,
    DateTimeOffset? CertificateNotAfter,
    bool KeyAvailable,
    bool IsActive,
    string? CertificateThumbprint = null,
    string? CertificatePem = null,
    long? CouponIdFloor = null,
    int? DailyNumberFloor = null,
    DateOnly? DailyNumberFloorDate = null);

public record CreateRegisterRequest(
    int Branch,
    int Pos,
    ulong BusinessId,
    string FiscalizationNo,
    string StoreLocation,
    long? CouponIdFloor = null,
    int? DailyNumberFloor = null,
    DateOnly? DailyNumberFloorDate = null);

public record NumberingFloorRequest(long CouponIdFloor, int DailyNumberFloor, DateOnly DailyNumberFloorDate);

public record UploadCertificateRequest(string CertificatePem)
{
    public override string ToString() => $"UploadCertificateRequest {{ CertificatePem = ({CertificatePem?.Length ?? 0} chars) }}";
}

public record VerifyRegisterResponse(string BusinessName, string VerificationCode);

public record OnboardRegisterRequest(string VerificationCode, string BusinessName, bool ReplaceUnreadableKey = false)
{
    public override string ToString() =>
        $"OnboardRegisterRequest {{ VerificationCode = (redacted), BusinessName = {BusinessName}, ReplaceUnreadableKey = {ReplaceUnreadableKey} }}";
}

public record OutboxStatusResponse(int Pending, DateTimeOffset? OldestPendingIssuedAt, int Past24h, int Past36h, int Overdue, int Rejected);

public record TenantResponse(Guid TenantId, Guid? RegisterId);

public record LocalTenantRequest(Guid TenantId);

public record ProblemResponse(string Code, string Message);

public static class ProblemCodes
{
    public const string KeyUnavailable = "KeyUnavailable";
    public const string CertificateExpired = "CertificateExpired";
    public const string RangeExhausted = "RangeExhausted";
    public const string Validation = "Validation";
    public const string DuplicateKeyDifferentPayload = "DuplicateKeyDifferentPayload";
    public const string NotFound = "NotFound";
    public const string Unauthorized = "Unauthorized";
    public const string Forbidden = "Forbidden";
    public const string TooOld = "TooOld";
    public const string CouponBeingSent = "CouponBeingSent";
    public const string RegisterExists = "RegisterExists";
    public const string RegisterNotReady = "RegisterNotReady";
    public const string AtkRejected = "AtkRejected";
    public const string AtkUnavailable = "AtkUnavailable";
    public const string PendingCoupons = "PendingCoupons";
    public const string KeyUnreadable = "KeyUnreadable";
    public const string OnboardingInProgress = "OnboardingInProgress";
    public const string NumberingFloorLocked = "NumberingFloorLocked";
    public const string NumberingFloorBelowRange = "NumberingFloorBelowRange";
    public const string RateLimited = "RateLimited";
    public const string TenantUnbound = "TenantUnbound";
    public const string TenantTaken = "TenantTaken";
    public const string ClockRejected = "ClockRejected";
    public const string RegisterRestored = "RegisterRestored";
}
