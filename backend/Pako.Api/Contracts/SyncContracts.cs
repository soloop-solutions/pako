using System.Text.Json;

namespace Pako.Api.Contracts;

public record SefOutboxBands(int Pending, int Past24h, int Past36h, int Overdue, int Rejected);

public record PairHomeRequest(string Code, string MachineName)
{
    public override string ToString() => $"PairHomeRequest {{ MachineName = {MachineName} }}";
}

public record PairHomeResponse(Guid HomeId, Guid CloudCompanyId, string Token)
{
    public override string ToString() => $"PairHomeResponse {{ HomeId = {HomeId}, CloudCompanyId = {CloudCompanyId} }}";
}

public record SyncEventDto(Guid EventId, long Seq, string Kind, DateTimeOffset OccurredAt, JsonElement Payload);

public record SyncEventsRequest(Guid HomeId, Guid EpochId, IReadOnlyList<SyncEventDto> Events);

public record SyncEventsResponse(long AppliedThrough, string Outcome, long? ExpectedSeq, string? Reason);

public record OpenEpochRequest(Guid EpochId, Guid? PreviousEpochId, string Reason);

public record HeartbeatRequest(
    DateTimeOffset ClockUtc,
    int UnsentEvents,
    DateTimeOffset? OldestUnsentAt,
    SefOutboxBands? Fiscal,
    string AppVersion,
    int HeldMasterRows,
    IReadOnlyList<string>? UnmappedItemCodes);

public record MasterItemDto(
    Guid Id,
    int Code,
    string Name,
    string Unit,
    string Type,
    bool TrackInventory,
    bool TrackLots,
    string? RevenueAccountCode,
    string? ExpenseAccountCode,
    string? InventoryAccountCode,
    string? TaxCode,
    decimal? DefaultUnitPrice,
    bool IsActive,
    long Version);

public record MasterPriceListLineDto(Guid ItemId, decimal Price, decimal MinQuantity, DateOnly ValidFrom);

public record MasterPriceListDto(
    Guid Id,
    string Name,
    Guid? WarehouseId,
    bool IsCustomerList,
    bool IsActive,
    long Version,
    IReadOnlyList<MasterPriceListLineDto> Lines);

public record MasterTaxDto(string Code, string Name, decimal Rate, string Type, bool IsActive, long Version);

public record MasterWarehouseDto(Guid Id, string Code, string Name, bool IsActive, Guid? HomeId, long Version);

public record HomeTransferLineDto(Guid ItemId, string? LotNumber, decimal Quantity);

public record HomeTransferDto(
    Guid Id,
    Guid SourceWarehouseId,
    Guid DestinationWarehouseId,
    Guid? SourceHomeId,
    Guid? DestinationHomeId,
    string State,
    DateTimeOffset RequestedAt,
    string? Note,
    IReadOnlyList<HomeTransferLineDto> Lines);

public record MasterDataResponse(
    long Cursor,
    IReadOnlyList<MasterItemDto> Items,
    IReadOnlyList<MasterPriceListDto> PriceLists,
    IReadOnlyList<MasterTaxDto> Taxes,
    IReadOnlyList<MasterWarehouseDto> Warehouses,
    IReadOnlyList<HomeTransferDto> Inbox,
    bool HasMore);

public record CreateHomeTransferRequest(
    Guid SourceWarehouseId,
    Guid DestinationWarehouseId,
    string? Note,
    IReadOnlyList<HomeTransferLineDto> Lines);

public record HomeTransferResponse(
    Guid Id,
    Guid SourceWarehouseId,
    string SourceWarehouseName,
    Guid DestinationWarehouseId,
    string DestinationWarehouseName,
    Guid? SourceHomeId,
    Guid? DestinationHomeId,
    string State,
    int LineCount,
    decimal ShippedQuantity,
    decimal ReceivedQuantity,
    DateTimeOffset RequestedAt,
    string? RequestedBy,
    DateTimeOffset? ApprovedAt,
    DateTimeOffset? ShippedAt,
    DateTimeOffset? ReceivedAt,
    DateTimeOffset? CancelledAt,
    string? Note);

public record ReceiveHomeTransferRequest(IReadOnlyList<HomeTransferLineDto> Lines);

public record HomeResponse(
    Guid Id,
    string Name,
    DateTimeOffset? LastSeenAt,
    bool Offline,
    long? ClockSkewMs,
    int UnsentEvents,
    DateTimeOffset? OldestUnsentAt,
    SefOutboxBands? Fiscal,
    Guid? CurrentEpochId,
    long AppliedThrough,
    DateTimeOffset? RevokedAt,
    int OfflineAfterHours,
    int HeldMasterRows,
    bool ClockSkew,
    bool UnsentOld,
    bool FiscalAttention,
    string? AppVersion);

public record CreateHomeRequest(string Name);

public record PairingCodeResponse(string Code, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"PairingCodeResponse {{ ExpiresAt = {ExpiresAt:O} }}";
}

public record HomeSettingsRequest(int OfflineAfterHours);

public record WarehouseHomeRequest(Guid? HomeId);

public record WarehouseHomeResponse(Guid WarehouseId, Guid HomeId);

public record DiscrepancyResponse(
    Guid Id,
    Guid HomeId,
    string Kind,
    Guid? WarehouseId,
    Guid? ItemId,
    string? LotNumber,
    decimal? HomeQuantity,
    decimal? MirrorQuantity,
    long? AsOfSeq,
    DateTimeOffset DetectedAt,
    DateTimeOffset? AcknowledgedAt,
    string? AcknowledgedBy,
    string? Note,
    Guid? TransferId);

public record AcknowledgeRequest(string? Note);

public record NetworkStockRow(
    Guid WarehouseId,
    Guid ItemId,
    string ItemCode,
    string ItemName,
    decimal Quantity,
    decimal InTransit,
    Guid? HomeId,
    DateTimeOffset? AsOf);

public record DesktopSyncStatusResponse(
    bool Paired,
    Guid? HomeId,
    string? CloudUrl,
    Guid? EpochId,
    long LastAckedSeq,
    int Unsent,
    DateTimeOffset? OldestUnsentAt,
    DateTimeOffset? LastAckAt,
    string? LastError,
    int HeldMasterRows,
    int MovesInUnhomedWarehouses);

public record PilotPlanRequest(Guid HomeId, List<Guid> WarehouseIds);

public record PilotWarehouseLine(
    Guid WarehouseId,
    string Code,
    string Name,
    Guid? HomeId,
    string Status,
    decimal CloudQuantity,
    decimal CloudValue,
    int DraftDocuments,
    int OpenTransfers);

public record PilotStockLeftLine(
    Guid WarehouseId,
    Guid ItemId,
    int ItemCode,
    string ItemName,
    string? LotNumber,
    decimal Quantity,
    decimal Value);

public record PilotUnmappedItem(Guid ItemId, int ItemCode, string ItemName, string Reason);

public record PilotRegisterCoupons(
    Guid RegisterId,
    string RegisterCode,
    string RegisterName,
    Guid WarehouseId,
    int Coupons,
    int Unsent,
    int Rejected,
    long? LastCouponId);

public record PilotPlanResponse(
    List<PilotWarehouseLine> Warehouses,
    List<PilotStockLeftLine> StockLeftBehind,
    List<PilotUnmappedItem> UnmappedItems,
    List<PilotRegisterCoupons> Coupons,
    List<SaveStockDocumentRequest> OpeningDocuments,
    List<string> Blockers);

public record PilotApplyResponse(List<Guid> Homed, List<Guid> AlreadyHomed);

public record PilotRollbackRequest(Guid HomeId, List<Guid> WarehouseIds);

public record PilotRollbackResponse(List<Guid> Unhomed, List<Guid> NotHomedHere);
