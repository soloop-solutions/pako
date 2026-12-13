using System.Security.Cryptography;
using Sef.Fiscal.Xk.Issuing;

namespace Pako.Api.Services.Sef;

public sealed record SefIssue(IssueRequest Request, string IdempotencyKey, bool Training, ECDsa? Key, Guid? OrderId = null, Guid? SefRegisterId = null);

public interface ISefGateway
{
    bool HoldsKeysLocally { get; }

    Task<IssuedCoupon> IssueAsync(SefIssue issue, CancellationToken ct);
}
