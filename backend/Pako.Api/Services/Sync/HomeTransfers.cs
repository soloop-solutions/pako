using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pako.Api.Contracts;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Api.Services.Sync;

public sealed record TransferOutcome(HomeTransfer? Transfer, int Status, string? Code)
{
    public static TransferOutcome Ok(HomeTransfer t) => new(t, StatusCodes.Status200OK, null);
    public static readonly TransferOutcome NotFound = new(null, StatusCodes.Status404NotFound, null);
    public static TransferOutcome Fail(int status, string? code) => new(null, status, code);
}

public sealed class HomeTransfers(PakoDbContext db)
{
    public const string StateInvalid = "HomeTransferStateInvalid";
    public const string NotYourHome = "HomeTransferNotYourHome";
    public const string WarehouseInvalid = "HomeTransferWarehouseInvalid";
    public const string SameHome = "HomeTransferSameHome";
    public const string ItemUnknown = "HomeTransferItemUnknown";
    public const string LinesInvalid = "HomeTransferLinesInvalid";
    public const string Unknown = "TransferUnknown";
    public const string HalfForeign = "TransferHalfForeign";
    public const string HalfStateInvalid = "TransferStateInvalid";

    public const int MaxLines = 500;
    private const decimal MaxQuantity = 100_000_000_000_000m;

    public static void Register(IServiceCollection services)
    {
        services.AddScoped<HomeTransfers>();
        services.TryAddScoped<IInterHomeStockPoster, UnavailableInterHomeStockPoster>();
    }

    public static string? Lot(string? lotNumber) => string.IsNullOrWhiteSpace(lotNumber) ? null : lotNumber.Trim();

    public static bool ValidQuantity(decimal q, bool allowZero) =>
        (allowZero ? q >= 0 : q > 0) && q < MaxQuantity && decimal.Round(q, 4) == q;

    public static HomeTransferDto Dto(HomeTransfer t) =>
        new(t.Id, t.SourceWarehouseId, t.DestinationWarehouseId, t.SourceHomeId, t.DestinationHomeId, t.State.ToString(), t.RequestedAt, t.Note,
            t.Lines.OrderBy(l => l.ItemId).ThenBy(l => l.LotNumber).Select(l => new HomeTransferLineDto(l.ItemId, l.LotNumber, t.State == HomeTransferState.Shipped ? l.ShippedQuantity : l.Quantity)).ToList());

    public async Task<TransferOutcome> CreateAsync(Guid companyId, Guid? userId, CreateHomeTransferRequest request, CancellationToken ct)
    {
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is { Length: > 500 }) return TransferOutcome.Fail(StatusCodes.Status400BadRequest, null);
        var lines = request.Lines ?? [];
        if (lines.Count is 0 or > MaxLines || lines.Any(l => l is null || l.ItemId == Guid.Empty || !ValidQuantity(l.Quantity, false)
                || Lot(l.LotNumber) is { Length: > 64 })
            || lines.GroupBy(l => (l.ItemId, Lot(l.LotNumber))).Any(g => g.Count() > 1))
        {
            return TransferOutcome.Fail(StatusCodes.Status400BadRequest, LinesInvalid);
        }

        if (request.SourceWarehouseId == request.DestinationWarehouseId) return TransferOutcome.Fail(StatusCodes.Status400BadRequest, WarehouseInvalid);
        var warehouseIds = new[] { request.SourceWarehouseId, request.DestinationWarehouseId };
        if (await db.Warehouses.CountAsync(w => w.CompanyId == companyId && warehouseIds.Contains(w.Id), ct) != 2)
        {
            return TransferOutcome.Fail(StatusCodes.Status400BadRequest, WarehouseInvalid);
        }
        var homes = await db.WarehouseHomes.AsNoTracking()
            .Where(h => h.CompanyId == companyId && warehouseIds.Contains(h.WarehouseId))
            .ToDictionaryAsync(h => h.WarehouseId, h => h.HomeId, ct);
        Guid? sourceHome = homes.TryGetValue(request.SourceWarehouseId, out var s) ? s : null;
        Guid? destinationHome = homes.TryGetValue(request.DestinationWarehouseId, out var d) ? d : null;
        if (sourceHome == destinationHome) return TransferOutcome.Fail(StatusCodes.Status400BadRequest, SameHome);

        var itemIds = lines.Select(l => l.ItemId).Distinct().ToList();
        if (await db.Items.CountAsync(i => i.CompanyId == companyId && itemIds.Contains(i.Id), ct) != itemIds.Count)
        {
            return TransferOutcome.Fail(StatusCodes.Status400BadRequest, ItemUnknown);
        }

        var id = Guid.CreateVersion7();
        var transfer = new HomeTransfer
        {
            Id = id,
            CompanyId = companyId,
            SourceWarehouseId = request.SourceWarehouseId,
            DestinationWarehouseId = request.DestinationWarehouseId,
            SourceHomeId = sourceHome,
            DestinationHomeId = destinationHome,
            State = HomeTransferState.Requested,
            Note = note,
            RequestedAt = DateTimeOffset.UtcNow,
            RequestedByUserId = userId,
            Lines = lines.Select(l => new HomeTransferLine
            {
                Id = Guid.CreateVersion7(), TransferId = id, ItemId = l.ItemId, LotNumber = Lot(l.LotNumber), Quantity = l.Quantity,
            }).ToList(),
        };
        db.HomeTransfers.Add(transfer);
        await db.SaveChangesAsync(ct);
        return TransferOutcome.Ok(transfer);
    }

    public async Task<(List<HomeTransferResponse> Items, int Total)> ListAsync(
        Guid companyId, int page, int pageSize, HomeTransferState? state, Guid? homeId, CancellationToken ct)
    {
        var query = db.HomeTransfers.AsNoTracking().Where(t => t.CompanyId == companyId);
        if (state is { } st) query = query.Where(t => t.State == st);
        if (homeId is { } home) query = query.Where(t => t.SourceHomeId == home || t.DestinationHomeId == home);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(t => t.RequestedAt).ThenByDescending(t => t.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).Include(t => t.Lines).ToListAsync(ct);
        return (await ResponsesAsync(rows, ct), total);
    }

    public async Task<HomeTransferResponse> ResponseAsync(HomeTransfer transfer, CancellationToken ct) => (await ResponsesAsync([transfer], ct))[0];

    private async Task<List<HomeTransferResponse>> ResponsesAsync(IReadOnlyList<HomeTransfer> rows, CancellationToken ct)
    {
        var warehouseIds = rows.SelectMany(t => new[] { t.SourceWarehouseId, t.DestinationWarehouseId }).Distinct().ToList();
        var warehouses = await db.Warehouses.AsNoTracking().Where(w => warehouseIds.Contains(w.Id)).ToDictionaryAsync(w => w.Id, w => w.Name, ct);
        var userIds = rows.Where(t => t.RequestedByUserId != null).Select(t => t.RequestedByUserId!.Value).Distinct().ToList();
        var users = userIds.Count == 0
            ? new Dictionary<Guid, string?>()
            : await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => string.IsNullOrWhiteSpace(u.FullName) ? u.Email : u.FullName, ct);
        return rows.Select(t => new HomeTransferResponse(
            t.Id, t.SourceWarehouseId, warehouses.GetValueOrDefault(t.SourceWarehouseId) ?? string.Empty,
            t.DestinationWarehouseId, warehouses.GetValueOrDefault(t.DestinationWarehouseId) ?? string.Empty,
            t.SourceHomeId, t.DestinationHomeId, t.State.ToString(), t.Lines.Count,
            t.Lines.Sum(l => l.ShippedQuantity), t.Lines.Sum(l => l.ReceivedQuantity),
            t.RequestedAt, t.RequestedByUserId is { } u ? users.GetValueOrDefault(u) : null,
            t.ApprovedAt, t.ShippedAt, t.ReceivedAt, t.CancelledAt, t.Note)).ToList();
    }

    public Task<HomeTransfer?> FindAsync(Guid companyId, Guid id, CancellationToken ct) =>
        db.HomeTransfers.AsNoTracking().Include(t => t.Lines).SingleOrDefaultAsync(t => t.Id == id && t.CompanyId == companyId, ct);

    public Task<TransferOutcome> ApproveByHomeAsync(Guid companyId, Guid homeId, Guid id, CancellationToken ct) =>
        TransitionAsync(companyId, id, t =>
        {
            if (t.SourceHomeId != homeId) return TransferOutcome.Fail(StatusCodes.Status403Forbidden, NotYourHome);
            if (t.State != HomeTransferState.Requested) return TransferOutcome.Fail(StatusCodes.Status409Conflict, StateInvalid);
            t.State = HomeTransferState.Approved;
            t.ApprovedAt = DateTimeOffset.UtcNow;
            t.ApprovedByHomeId = homeId;
            return TransferOutcome.Ok(t);
        }, ct);

    public Task<TransferOutcome> ApproveByUserAsync(Guid companyId, Guid? userId, Guid id, CancellationToken ct) =>
        TransitionAsync(companyId, id, t =>
        {
            if (t.State != HomeTransferState.Requested) return TransferOutcome.Fail(StatusCodes.Status409Conflict, StateInvalid);
            t.State = HomeTransferState.Approved;
            t.ApprovedAt = DateTimeOffset.UtcNow;
            t.ApprovedByUserId = userId;
            return TransferOutcome.Ok(t);
        }, ct);

    public Task<TransferOutcome> CancelAsync(Guid companyId, Guid? userId, Guid id, CancellationToken ct) =>
        TransitionAsync(companyId, id, t =>
        {
            if (t.State is not (HomeTransferState.Requested or HomeTransferState.Approved))
            {
                return TransferOutcome.Fail(StatusCodes.Status409Conflict, StateInvalid);
            }
            t.State = HomeTransferState.Cancelled;
            t.CancelledAt = DateTimeOffset.UtcNow;
            t.CancelledByUserId = userId;
            return TransferOutcome.Ok(t);
        }, ct);

    private async Task<TransferOutcome> TransitionAsync(Guid companyId, Guid id, Func<HomeTransfer, TransferOutcome> change, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var transfer = await LockAsync(companyId, id, ct);
        if (transfer is null) return TransferOutcome.NotFound;
        var outcome = change(transfer);
        if (outcome.Transfer is null) return outcome;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return outcome;
    }

    private async Task<HomeTransfer?> LockAsync(Guid companyId, Guid id, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM home_transfers WHERE "Id" = {id} AND "CompanyId" = {companyId} FOR UPDATE""", ct);
        return await db.HomeTransfers.Include(t => t.Lines).SingleOrDefaultAsync(t => t.Id == id && t.CompanyId == companyId, ct);
    }

    public async Task<MirrorResult> ApplyHalfAsync(Guid companyId, Guid homeId, Guid epochId, long seq, TransferEventPayload p, CancellationToken ct)
    {
        var transfer = await LockAsync(companyId, p.TransferId, ct);
        if (transfer is null)
        {
            return Refuse(Unknown, Flag(companyId, homeId, epochId, seq, p.TransferId, DiscrepancyKind.TransferQuantity, null,
                $"{Unknown}: sequence {seq} carries the {p.Half} half of transfer {p.TransferId}, which this company does not have."));
        }

        var outHalf = p.Half == TransferEventPayload.Out;
        var expectedHome = outHalf ? transfer.SourceHomeId : transfer.DestinationHomeId;
        var warehouse = outHalf ? transfer.SourceWarehouseId : transfer.DestinationWarehouseId;
        if (expectedHome != homeId)
        {
            Detach(transfer);
            return Refuse(HalfForeign, Flag(companyId, homeId, epochId, seq, transfer.Id, DiscrepancyKind.WarehouseNotHomedHere, warehouse,
                $"{HalfForeign}: sequence {seq} carries the {p.Half} half of transfer {transfer.Id}, but warehouse {warehouse} is not homed at this PC."));
        }

        var quantities = p.Lines
            .GroupBy(l => (l.ItemId, Lot: Lot(l.LotNumber)))
            .ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var now = DateTimeOffset.UtcNow;
        var flags = new List<SyncDiscrepancy>();

        if (outHalf)
        {
            if (transfer.State is HomeTransferState.Shipped or HomeTransferState.Received)
            {
                var same = quantities.All(q => transfer.Lines.Any(l => l.ItemId == q.Key.ItemId && l.LotNumber == q.Key.Lot && l.ShippedQuantity == q.Value))
                    && transfer.Lines.Where(l => l.ShippedQuantity != 0).All(l => quantities.ContainsKey((l.ItemId, l.LotNumber)));
                if (same)
                {
                    Detach(transfer);
                    return MirrorResult.Done;
                }
                flags.Add(Flag(companyId, homeId, epochId, seq, transfer.Id, DiscrepancyKind.TransferQuantity, warehouse,
                    $"Transfer {transfer.Id}: a second out half with different quantities arrived after it was shipped; the first one stands."));
            }
            else
            {
                if (transfer.State == HomeTransferState.Requested)
                {
                    transfer.ApprovedAt = now;
                    transfer.ApprovedByHomeId = homeId;
                }
                if (transfer.State == HomeTransferState.Cancelled)
                {
                    flags.Add(Flag(companyId, homeId, epochId, seq, transfer.Id, DiscrepancyKind.TransferQuantity, warehouse,
                        $"Transfer {transfer.Id} was cancelled on the cloud at {transfer.CancelledAt:O}, but the PC shipped it at sequence {seq}."));
                }
                foreach (var (key, quantity) in quantities) LineFor(transfer, key).ShippedQuantity = quantity;
                transfer.State = HomeTransferState.Shipped;
                transfer.ShippedAt = now;
            }
        }
        else
        {
            if (transfer.State == HomeTransferState.Received)
            {
                Detach(transfer);
                return MirrorResult.Done;
            }
            if (transfer.State != HomeTransferState.Shipped)
            {
                var state = transfer.State;
                Detach(transfer);
                return Refuse(HalfStateInvalid, Flag(companyId, homeId, epochId, seq, transfer.Id, DiscrepancyKind.TransferQuantity, warehouse,
                    $"{HalfStateInvalid}: sequence {seq} receives transfer {transfer.Id}, which is {state}, not Shipped."));
            }
            foreach (var (key, quantity) in quantities) LineFor(transfer, key).ReceivedQuantity = quantity;
            transfer.State = HomeTransferState.Received;
            transfer.ReceivedAt = now;
            foreach (var line in transfer.Lines.Where(l => l.ReceivedQuantity != l.ShippedQuantity))
            {
                var flag = Flag(companyId, homeId, epochId, seq, transfer.Id, DiscrepancyKind.TransferQuantity, warehouse,
                    string.Create(CultureInfo.InvariantCulture, $"Transfer {transfer.Id}: {line.ShippedQuantity} shipped, {line.ReceivedQuantity} received."));
                flag.ItemId = line.ItemId;
                flag.LotNumber = line.LotNumber;
                flag.HomeQuantity = line.ReceivedQuantity;
                flag.MirrorQuantity = line.ShippedQuantity;
                flags.Add(flag);
            }
        }

        var known = await db.SyncDiscrepancies.AsNoTracking()
            .Where(d => d.CompanyId == companyId && d.TransferId == transfer.Id && d.Kind == DiscrepancyKind.TransferQuantity)
            .Select(d => new { d.ItemId, d.LotNumber, d.Detail }).ToListAsync(ct);
        db.SyncDiscrepancies.AddRange(flags.Where(f => !known.Any(k => k.ItemId == f.ItemId && k.LotNumber == f.LotNumber && k.Detail == f.Detail)));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            foreach (var flag in flags) db.Entry(flag).State = EntityState.Detached;
            Detach(transfer);
        }
        return MirrorResult.Done;
    }

    private HomeTransferLine LineFor(HomeTransfer transfer, (Guid ItemId, string? Lot) key)
    {
        var line = transfer.Lines.FirstOrDefault(l => l.ItemId == key.ItemId && l.LotNumber == key.Lot);
        if (line is not null) return line;
        line = new HomeTransferLine { Id = Guid.CreateVersion7(), TransferId = transfer.Id, ItemId = key.ItemId, LotNumber = key.Lot };
        db.HomeTransferLines.Add(line);
        if (!transfer.Lines.Contains(line)) transfer.Lines.Add(line);
        return line;
    }

    private void Detach(HomeTransfer transfer)
    {
        foreach (var line in transfer.Lines.ToList()) db.Entry(line).State = EntityState.Detached;
        db.Entry(transfer).State = EntityState.Detached;
    }

    private static MirrorResult Refuse(string reason, SyncDiscrepancy flag) => new(false, flag, reason);

    private static SyncDiscrepancy Flag(Guid companyId, Guid homeId, Guid epochId, long seq, Guid transferId, DiscrepancyKind kind, Guid? warehouseId,
        string detail) => new()
    {
        Id = Guid.CreateVersion7(),
        CompanyId = companyId,
        HomeId = homeId,
        Kind = kind,
        EpochId = epochId,
        WarehouseId = warehouseId,
        AsOfSeq = seq,
        TransferId = transferId,
        Detail = detail,
        DetectedAt = DateTimeOffset.UtcNow,
    };
}
