namespace Pako.Domain.Sync;

public class HomeTransfer
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid SourceWarehouseId { get; set; }
    public Guid DestinationWarehouseId { get; set; }
    public Guid? SourceHomeId { get; set; }
    public Guid? DestinationHomeId { get; set; }
    public HomeTransferState State { get; set; } = HomeTransferState.Requested;
    public string? Note { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public Guid? RequestedByUserId { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public Guid? ApprovedByUserId { get; set; }
    public Guid? ApprovedByHomeId { get; set; }
    public DateTimeOffset? ShippedAt { get; set; }
    public DateTimeOffset? ReceivedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public Guid? CancelledByUserId { get; set; }
    public List<HomeTransferLine> Lines { get; set; } = new();
}

public class HomeTransferLine
{
    public Guid Id { get; set; }
    public Guid TransferId { get; set; }
    public Guid ItemId { get; set; }
    public string? LotNumber { get; set; }
    public decimal Quantity { get; set; }
    public decimal ShippedQuantity { get; set; }
    public decimal ReceivedQuantity { get; set; }
}
