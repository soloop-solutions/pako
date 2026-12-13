namespace Pako.Domain.Sync;

public class MirrorStockBalance
{
    public Guid HomeId { get; set; }
    public Guid WarehouseId { get; set; }
    public Guid ItemId { get; set; }
    public string LotKey { get; set; } = string.Empty;
    public Guid CompanyId { get; set; }
    public decimal Quantity { get; set; }
    public long AsOfSeq { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
