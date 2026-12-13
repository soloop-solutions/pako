namespace Pako.Domain.Sync;

public class SyncHomeEpoch
{
    public Guid EpochId { get; set; }
    public Guid CompanyId { get; set; }
    public Guid HomeId { get; set; }
    public Guid? PreviousEpochId { get; set; }
    public string Reason { get; set; } = string.Empty;
    public DateTimeOffset OpenedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public long AppliedThroughSeq { get; set; }
    public string? CloseReason { get; set; }
}
