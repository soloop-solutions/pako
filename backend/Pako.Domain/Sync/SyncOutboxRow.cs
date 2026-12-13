namespace Pako.Domain.Sync;

public class SyncOutboxRow
{
    public long Id { get; set; }
    public Guid EventId { get; set; }
    public Guid CompanyId { get; set; }
    public SyncEventKind Kind { get; set; }
    public string Payload { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? EpochId { get; set; }
    public long? Seq { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset? AckedAt { get; set; }
    public DateTimeOffset? SupersededAt { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
}
