namespace Pako.Domain.Sync;

public class SyncHome
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? MachineName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PairedAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset? LastClockUtc { get; set; }
    public long? ClockSkewMs { get; set; }
    public int UnsentEvents { get; set; }
    public DateTimeOffset? OldestUnsentAt { get; set; }
    public int? FiscalPending { get; set; }
    public int? FiscalPast24h { get; set; }
    public int? FiscalPast36h { get; set; }
    public int? FiscalOverdue { get; set; }
    public int? FiscalRejected { get; set; }
    public string? AppVersion { get; set; }
    public int HeldMasterRows { get; set; }
    public int OfflineAfterHours { get; set; } = 6;
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? CurrentEpochId { get; set; }
    public DateTimeOffset? LastAppliedAt { get; set; }
    public bool NotifiedOffline { get; set; }
    public bool NotifiedClockSkew { get; set; }
    public bool NotifiedUnsentOld { get; set; }
    public bool NotifiedFiscalAttention { get; set; }
}
