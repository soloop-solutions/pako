namespace Pako.Domain.Sync;

public sealed record MoveLine(Guid MoveId, Guid ItemId, Guid WarehouseId, string LotNumber, decimal QuantityDelta, string Kind);

public sealed record StockPostedPayload(int V, string SourceType, Guid SourceId, string? Reference, DateOnly Date, IReadOnlyList<MoveLine> Lines);

public sealed record CouponIssuedPayload(int V, Guid RegisterId, int BranchNumber, int PosNumber, long CouponId, int DailyNumber, string Type,
    long? ReferenceCouponId, string VerificationNo, DateTimeOffset IssuedAt, string PosCouponDetails, string Signature, string QrCode, string AtkStatus);

public sealed record CouponStatusPayload(int V, Guid RegisterId, long CouponId, string AtkStatus, ulong? AtkTransactionNo, string? AtkError,
    DateTimeOffset? SentAt);

public sealed record RebaseBalance(Guid WarehouseId, Guid ItemId, string LotNumber, decimal Quantity);

public sealed record RebasePayload(int V, Guid? PreviousEpochId, string Reason, IReadOnlyList<RebaseBalance> Balances);

public sealed record CheckpointRow(Guid WarehouseId, Guid ItemId, string LotNumber, decimal Quantity);

public sealed record CheckpointPayload(int V, IReadOnlyList<CheckpointRow> Rows);

public sealed record TransferEventLine(Guid ItemId, string? LotNumber, decimal Quantity);

public sealed record TransferEventPayload(int V, Guid TransferId, string Half, IReadOnlyList<TransferEventLine> Lines)
{
    public const string Out = "out";
    public const string In = "in";
}
