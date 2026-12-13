using Pako.Domain.Sync;

namespace Pako.Api.Services.Sync;

public sealed class InterHomeTransferUnavailableException() : Exception(UnavailableInterHomeStockPoster.Code);

public sealed class UnavailableInterHomeStockPoster : IInterHomeStockPoster
{
    public const string Code = "InterHomeTransferUnavailable";

    public Task<Guid> PostOutAsync(Guid companyId, HomeTransfer t, CancellationToken ct) => throw new InterHomeTransferUnavailableException();

    public Task<Guid> PostInAsync(Guid companyId, HomeTransfer t, IReadOnlyList<HomeTransferLine> received, CancellationToken ct) =>
        throw new InterHomeTransferUnavailableException();
}
