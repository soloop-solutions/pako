namespace Pako.Domain.Sync;

public class SyncMasterChange
{
    public long Id { get; set; }
    public Guid CompanyId { get; set; }
    public string EntityType { get; set; } = string.Empty;
    public Guid EntityId { get; set; }
    public ulong Xid { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
}
