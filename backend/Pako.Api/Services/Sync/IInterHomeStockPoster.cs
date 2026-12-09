using Pako.Domain.Sync;

namespace Pako.Api.Services.Sync;

public interface IInterHomeStockPoster
{
    Task<Guid> PostOutAsync(Guid companyId, HomeTransfer t, CancellationToken ct);

    Task<Guid> PostInAsync(Guid companyId, HomeTransfer t, IReadOnlyList<HomeTransferLine> received, CancellationToken ct);
}
