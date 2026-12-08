using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Services.Fiscal;
using Pako.Domain.Pos;
using Pako.Infrastructure;

namespace Pako.Api.Services.Sef;

public sealed class SefCredentialMissingException(Guid companyId) : InvalidOperationException($"No SEF credential is stored for company {companyId}.");

public sealed partial class SefCredentialStore(PakoDbContext db, IFiscalKeyProtector keys)
{
    public const string Purpose = "pako-sef-credential";

    public static bool IsWellFormed(string? token) => token is not null && TokenShape().IsMatch(token);

    public Task<SefCredential?> FindAsync(Guid companyId, CancellationToken ct) =>
        db.SefCredentials.AsNoTracking().SingleOrDefaultAsync(c => c.CompanyId == companyId, ct);

    public async Task<string> GetTokenAsync(Guid companyId, CancellationToken ct)
    {
        var credential = await FindAsync(companyId, ct) ?? throw new SefCredentialMissingException(companyId);
        return keys.Unprotect(credential.ProtectedToken, Purpose, companyId);
    }

    public async Task<SefCredential> SetAsync(Guid companyId, string token, Guid tenantId, Guid userId, DateTime now, CancellationToken ct)
    {
        var credential = await db.SefCredentials.SingleOrDefaultAsync(c => c.CompanyId == companyId, ct);
        if (credential is null)
        {
            credential = new SefCredential { CompanyId = companyId };
            db.SefCredentials.Add(credential);
        }
        credential.ProtectedToken = keys.Protect(token, Purpose, companyId);
        credential.TenantId = tenantId;
        credential.SetAt = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMicrosecond, DateTimeKind.Utc);
        credential.SetByUserId = userId;
        return credential;
    }

    public async Task<bool> RemoveAsync(Guid companyId, CancellationToken ct)
    {
        var credential = await db.SefCredentials.SingleOrDefaultAsync(c => c.CompanyId == companyId, ct);
        if (credential is null) return false;
        db.SefCredentials.Remove(credential);
        return true;
    }

    [GeneratedRegex("^sef_[0-9a-f]{32}_[A-Za-z0-9_-]{43}$")]
    private static partial Regex TokenShape();
}
