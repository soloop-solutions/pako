namespace Pako.Domain.Sync;

public class MirrorStockMove
{
    public Guid MoveId { get; set; }
    public Guid WarehouseId { get; set; }
    public string LotKey { get; set; } = string.Empty;
    public Guid CompanyId { get; set; }
    public Guid HomeId { get; set; }
    public Guid EpochId { get; set; }
    public long Seq { get; set; }
    public Guid ItemId { get; set; }
    public DateOnly Date { get; set; }
    public decimal QuantityDelta { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string SourceType { get; set; } = string.Empty;
    public Guid? SourceId { get; set; }
    public string? Reference { get; set; }
}
