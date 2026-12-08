namespace Pako.Domain.Sync;

public class MirrorFiscalCoupon
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid HomeId { get; set; }
    public Guid RegisterId { get; set; }
    public int BranchNumber { get; set; }
    public int PosNumber { get; set; }
    public long CouponId { get; set; }
    public int DailyNumber { get; set; }
    public string Type { get; set; } = string.Empty;
    public long? ReferenceCouponId { get; set; }
    public string VerificationNo { get; set; } = string.Empty;
    public DateTimeOffset IssuedAt { get; set; }
    public string PosCouponDetails { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public string QrCode { get; set; } = string.Empty;
    public string AtkStatus { get; set; } = string.Empty;
    public ulong? AtkTransactionNo { get; set; }
    public string? AtkError { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
