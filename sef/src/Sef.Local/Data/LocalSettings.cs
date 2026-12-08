namespace Sef.Local.Data;

public class LocalSettings
{
    public int Id { get; set; }
    public Guid? TenantId { get; set; }
    public DateTime? BoundAt { get; set; }
    public DateTime? RestoredAt { get; set; }
    public DateTime? ClockFloor { get; set; }
    public string? ClockFloorMarks { get; set; }
}
