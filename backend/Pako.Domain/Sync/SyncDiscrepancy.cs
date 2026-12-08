namespace Pako.Domain.Sync;

public class SyncDiscrepancy
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid HomeId { get; set; }
    public DiscrepancyKind Kind { get; set; }
    public Guid? EpochId { get; set; }
    public Guid? WarehouseId { get; set; }
    public Guid? ItemId { get; set; }
    public string? LotNumber { get; set; }
    public decimal? HomeQuantity { get; set; }
    public decimal? MirrorQuantity { get; set; }
    public long? AsOfSeq { get; set; }
    public Guid? TransferId { get; set; }
    public string? Detail { get; set; }
    public DateTimeOffset DetectedAt { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public Guid? AcknowledgedByUserId { get; set; }
    public string? Note { get; set; }
}
