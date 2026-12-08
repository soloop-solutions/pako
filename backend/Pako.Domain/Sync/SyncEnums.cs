namespace Pako.Domain.Sync;

public enum SyncEventKind
{
    StockPosted,
    CouponIssued,
    CouponStatus,
    Checkpoint,
    Rebase,
    TransferEvent,
}

public enum DiscrepancyKind
{
    CheckpointMismatch,
    RestoreRebase,
    TransferQuantity,
    CouponMissingOnHome,
    UnmappedItem,
    CouponMismatch,
    WarehouseNotHomedHere,
    SequenceConflict,
}

public enum HomeTransferState
{
    Requested,
    Approved,
    Shipped,
    Received,
    Cancelled,
}
