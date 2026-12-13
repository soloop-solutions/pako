namespace Pako.Domain.Sync;

public class WarehouseHome
{
    public Guid WarehouseId { get; set; }
    public Guid CompanyId { get; set; }
    public Guid HomeId { get; set; }
    public DateTimeOffset AssignedAt { get; set; }
}
