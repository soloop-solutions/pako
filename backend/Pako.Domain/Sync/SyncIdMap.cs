namespace Pako.Domain.Sync;

public class SyncIdMap
{
    public string EntityType { get; set; } = string.Empty;
    public Guid LocalId { get; set; }
    public Guid CloudId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
