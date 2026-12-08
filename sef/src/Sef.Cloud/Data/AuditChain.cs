using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace Sef.Cloud.Data;

public static class AuditChain
{
    public static readonly string GenesisHash = new('0', 64);

    public static string LockKey(Guid tenantId) => $"sef-audit:{tenantId:D}";

    public static DateTime Normalize(DateTime at)
    {
        var utc = at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : at;
        return new DateTime(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc);
    }

    public static string ComputeHash(SefAuditEvent e)
    {
        var canonical = string.Join('|',
            e.PrevHash,
            e.TenantId.ToString("D"),
            e.Sequence.ToString(CultureInfo.InvariantCulture),
            e.Kind,
            e.At.ToString("O", CultureInfo.InvariantCulture),
            e.CredentialId?.ToString("D") ?? string.Empty,
            e.RegisterId?.ToString("D") ?? string.Empty,
            e.Detail ?? string.Empty);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    internal static async Task ChainAsync(SefDbContext db, List<SefAuditEvent> pending, CancellationToken ct)
    {
        foreach (var tenantId in pending.Select(e => e.TenantId).Distinct().Order())
        {
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({LockKey(tenantId)}, 0))", ct);
            var last = await db.AuditEvents.AsNoTracking()
                .Where(e => e.TenantId == tenantId)
                .OrderByDescending(e => e.Sequence)
                .Select(e => new { e.Sequence, e.Hash })
                .FirstOrDefaultAsync(ct);
            var sequence = last?.Sequence ?? 0;
            var previous = last?.Hash ?? GenesisHash;
            foreach (var row in pending.Where(e => e.TenantId == tenantId))
            {
                row.At = Normalize(row.At);
                row.Sequence = ++sequence;
                row.PrevHash = previous;
                row.Hash = ComputeHash(row);
                previous = row.Hash;
            }
        }
    }

    public static async Task<long?> VerifyAsync(SefDbContext db, Guid tenantId, CancellationToken ct)
    {
        var expected = 1L;
        var previous = GenesisHash;
        await foreach (var row in db.AuditEvents.AsNoTracking().Where(e => e.TenantId == tenantId).OrderBy(e => e.Sequence).AsAsyncEnumerable().WithCancellation(ct))
        {
            if (row.Sequence != expected) return expected;
            if (row.PrevHash != previous || ComputeHash(row) != row.Hash) return row.Sequence;
            previous = row.Hash;
            expected++;
        }
        return null;
    }
}
