using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Api.Services.Sync;

public class HomeRegistry(PakoDbContext db, TimeProvider clock)
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);
    private const string Crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int MachineNameLength = 120;

    public async Task<SyncHome> CreateAsync(Guid companyId, string name)
    {
        var home = new SyncHome
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            Name = name.Trim(),
            CreatedAt = clock.GetUtcNow()
        };
        db.SyncHomes.Add(home);
        await db.SaveChangesAsync();
        return home;
    }

    public async Task<(string Code, DateTimeOffset ExpiresAt)?> IssuePairingCodeAsync(Guid companyId, Guid homeId)
    {
        if (!await db.SyncHomes.AnyAsync(h => h.Id == homeId && h.CompanyId == companyId)) return null;
        var now = clock.GetUtcNow();
        var code = NewCode();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.SyncPairingCodes
            .Where(c => c.HomeId == homeId && c.UsedAt == null && c.RevokedAt == null)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.RevokedAt, now));
        var row = new SyncPairingCode
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            HomeId = homeId,
            CodeHash = HomeTokens.Hash(Normalize(code)!),
            CreatedAt = now,
            ExpiresAt = now + CodeLifetime
        };
        db.SyncPairingCodes.Add(row);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return ($"{code[..4]}-{code[4..]}", row.ExpiresAt);
    }

    public async Task<PairHomeResponse?> PairAsync(string? code, string? machineName)
    {
        var normalized = Normalize(code);
        if (normalized is null) return null;
        var hash = HomeTokens.Hash(normalized);
        var now = clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var pairing = await db.SyncPairingCodes.AsNoTracking()
            .Where(c => c.CodeHash == hash && c.UsedAt == null && c.RevokedAt == null && c.ExpiresAt > now)
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync();
        if (pairing is null) return null;
        var claimed = await db.SyncPairingCodes
            .Where(c => c.Id == pairing.Id && c.UsedAt == null && c.RevokedAt == null)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.UsedAt, now));
        if (claimed != 1) return null;

        var home = await db.SyncHomes.FirstAsync(h => h.Id == pairing.HomeId);
        await db.SyncHomeCredentials
            .Where(c => c.HomeId == home.Id && c.RevokedAt == null)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.RevokedAt, now));
        var machine = string.IsNullOrWhiteSpace(machineName) ? null : machineName.Trim();
        if (machine is { Length: > MachineNameLength }) machine = machine[..MachineNameLength];
        var (token, tokenHash) = HomeTokens.Generate();
        db.SyncHomeCredentials.Add(new SyncHomeCredential
        {
            Id = HomeTokens.CredentialId(token),
            CompanyId = home.CompanyId,
            HomeId = home.Id,
            TokenHash = tokenHash,
            MachineName = machine,
            CreatedAt = now
        });
        home.MachineName = machine;
        home.PairedAt = now;
        home.RevokedAt = null;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return new PairHomeResponse(home.Id, home.CompanyId, token);
    }

    public async Task<bool> RevokeAsync(Guid companyId, Guid homeId)
    {
        var home = await db.SyncHomes.FirstOrDefaultAsync(h => h.Id == homeId && h.CompanyId == companyId);
        if (home is null) return false;
        var now = clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.SyncHomeCredentials
            .Where(c => c.HomeId == homeId && c.RevokedAt == null)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.RevokedAt, now));
        await db.SyncPairingCodes
            .Where(c => c.HomeId == homeId && c.UsedAt == null && c.RevokedAt == null)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.RevokedAt, now));
        home.RevokedAt ??= now;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return true;
    }

    private static string NewCode() =>
        string.Create(8, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++) span[i] = Crockford[RandomNumberGenerator.GetInt32(Crockford.Length)];
        });

    private static string? Normalize(string? code)
    {
        if (code is null) return null;
        var chars = new List<char>(8);
        foreach (var raw in code)
        {
            if (raw is '-' or ' ') continue;
            var c = char.ToUpperInvariant(raw) switch
            {
                'O' => '0',
                'I' or 'L' => '1',
                var other => other
            };
            if (!Crockford.Contains(c) || chars.Count == 8) return null;
            chars.Add(c);
        }
        return chars.Count == 8 ? new string(chars.ToArray()) : null;
    }
}
