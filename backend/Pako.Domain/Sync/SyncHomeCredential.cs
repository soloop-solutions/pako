namespace Pako.Domain.Sync;

public class SyncHomeCredential
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid HomeId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public string? MachineName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}
