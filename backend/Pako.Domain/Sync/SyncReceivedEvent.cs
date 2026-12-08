namespace Pako.Domain.Sync;

public class SyncReceivedEvent
{
    public Guid HomeId { get; set; }
    public Guid EpochId { get; set; }
    public long Seq { get; set; }
    public Guid EventId { get; set; }
    public Guid CompanyId { get; set; }
    public SyncEventKind Kind { get; set; }
    public string PayloadHash { get; set; } = string.Empty;
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset? AppliedAt { get; set; }
}
