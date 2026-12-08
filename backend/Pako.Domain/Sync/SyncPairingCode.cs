namespace Pako.Domain.Sync;

public class SyncPairingCode
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid HomeId { get; set; }
    public string CodeHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}
