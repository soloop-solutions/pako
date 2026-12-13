namespace Pako.Domain.Sync;

public class SyncLink
{
    public int Id { get; set; } = 1;
    public Guid HomeId { get; set; }
    public Guid CloudCompanyId { get; set; }
    public Guid LocalCompanyId { get; set; }
    public string CloudUrl { get; set; } = string.Empty;
    public Guid? CurrentEpochId { get; set; }
    public bool EpochAnnounced { get; set; }
    public long NextSeq { get; set; } = 1;
    public string? NewEpochReason { get; set; }
    public long MasterCursor { get; set; }
    public string HeldMasterItems { get; set; } = "[]";
    public DateTimeOffset? LastAckAt { get; set; }
    public string? LastError { get; set; }
    public int FailureCount { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? LastHeartbeatAt { get; set; }
    public DateOnly? LastCheckpointOn { get; set; }
    public DateTimeOffset PairedAt { get; set; }
}
