namespace Pako.Domain.Pos;

// Doc 4 Art. 26 §6: SEF must keep detailed traces of every sent and failed transmission
// (date, time to the second, coupon number, coupon total, errors).
public enum TransmissionResult
{
    Accepted,
    Unavailable,
    Rejected,
}

public class FiscalTransmissionLog
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid RegisterId { get; set; }
    public long CouponId { get; set; }
    public decimal CouponTotal { get; set; }
    public TransmissionResult Result { get; set; }
    public int? HttpStatus { get; set; }
    public string? AtkMessage { get; set; }
    public int DurationMs { get; set; }
    public int AttemptNumber { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}
