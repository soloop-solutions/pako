namespace Sef.Core.Store;

public enum CouponState
{
    Issued,
    Pending,
    Sent,
    Accepted,
    Rejected,
    NotSent,
}

public enum SefTransmissionResult
{
    Accepted,
    Unavailable,
    Rejected,
}

public class SefRegister
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public int Branch { get; set; }
    public int Pos { get; set; }
    public ulong BusinessId { get; set; }
    public string NuiOrFiscalNo { get; set; } = string.Empty;
    public string StoreLocation { get; set; } = string.Empty;
    public string? EncryptedPrivateKeyPem { get; set; }
    public string? CertificatePem { get; set; }
    public ulong ApplicationId { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public long CouponIdFloor { get; set; }
    public int DailyNumberFloor { get; set; }
    public DateOnly? DailyNumberFloorDate { get; set; }
}

public class SefRegisterCertificate
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid RegisterId { get; set; }
    public string CertificatePem { get; set; } = string.Empty;
    public string? Thumbprint { get; set; }
    public DateTime? NotBefore { get; set; }
    public DateTime? NotAfter { get; set; }
    public DateTime ReplacedAt { get; set; }
}

public class SefCoupon
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid RegisterId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string RequestHash { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public long CouponId { get; set; }
    public int DailyNumber { get; set; }
    public long? ReferenceCouponId { get; set; }
    public string VerificationNo { get; set; } = string.Empty;
    public DateTime IssuedAt { get; set; }
    public string PosCouponDetails { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public string QrCode { get; set; } = string.Empty;
    public string? CertificateThumbprint { get; set; }
    public CouponState State { get; set; }
    public ulong? AtkTransactionNo { get; set; }
    public string? AtkError { get; set; }
    public DateTime? SentAt { get; set; }
    public int Attempts { get; set; }
    public DateTime? SendBy { get; set; }
    public DateTime? NextRetryAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class SefTransmissionLog
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid RegisterId { get; set; }
    public long CouponId { get; set; }
    public decimal CouponTotal { get; set; }
    public SefTransmissionResult Result { get; set; }
    public int? HttpStatus { get; set; }
    public string? AtkMessage { get; set; }
    public int DurationMs { get; set; }
    public int AttemptNumber { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

public class SefApiCredential
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string KeyHash { get; set; } = string.Empty;
    public Guid? RegisterId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? RevokedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
}


public static class AuditKinds
{
    public const string OnboardKeyReplaced = "OnboardKeyReplaced";
    public const string RegisterOnboarded = "RegisterOnboarded";
    public const string CredentialMinted = "CredentialMinted";
    public const string CredentialRevoked = "CredentialRevoked";
    public const string CertificateUploaded = "CertificateUploaded";
    public const string RegisterCreated = "RegisterCreated";
    public const string CouponRetried = "CouponRetried";
    public const string NumberingFloorSet = "NumberingFloorSet";
    public const string RejectedQueueViewed = "RejectedQueueViewed";
    public const string TenantBound = "TenantBound";
    public const string ClockRefused = "ClockRefused";
    public const string RegistersRestored = "RegistersRestored";
    public const string ClockAcknowledged = "ClockAcknowledged";
    public const string ClockFloorReset = "ClockFloorReset";
    public const string ClockReanchored = "ClockReanchored";
}

public class SefAuditEvent
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? CredentialId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public Guid? RegisterId { get; set; }
    public DateTime At { get; set; }
    public string? Detail { get; set; }
    public long Sequence { get; set; }
    public string PrevHash { get; set; } = string.Empty;
    public string Hash { get; set; } = string.Empty;
}
