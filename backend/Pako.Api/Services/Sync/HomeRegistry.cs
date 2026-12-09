using System.Collections.Concurrent;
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
    private const int AppVersionLength = 64;
    private const int CodeLength = 64;
    public const int MaxUnmappedCodes = 500;
    public const int MinOfflineAfterHours = 1;
    public const int MaxOfflineAfterHours = 168;
    public const string UnmappedItemPrefix = "UnmappedItem:";
    public const string CloudMovesInHomedWarehouse = "CloudMovesInHomedWarehouse";
    public static readonly TimeSpan RaceCheckInterval = TimeSpan.FromMinutes(15);
    private static readonly ConcurrentDictionary<Guid, (DateTimeOffset At, string Homed)> RaceChecks = new();
    public const string UnmappedItemResolvedNote = "Resolved: the PC no longer reports this item as unmapped.";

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

    public async Task HeartbeatAsync(Guid companyId, Guid homeId, HeartbeatRequest request, CancellationToken ct = default)
    {
        var receivedAt = clock.GetUtcNow();
        var skew = (long)Math.Round((request.ClockUtc - receivedAt).TotalMilliseconds);
        var fiscal = request.Fiscal;
        int? pending = fiscal is null ? null : Math.Max(0, fiscal.Pending);
        int? past24h = fiscal is null ? null : Math.Max(0, fiscal.Past24h);
        int? past36h = fiscal is null ? null : Math.Max(0, fiscal.Past36h);
        int? overdue = fiscal is null ? null : Math.Max(0, fiscal.Overdue);
        int? rejected = fiscal is null ? null : Math.Max(0, fiscal.Rejected);
        var version = string.IsNullOrWhiteSpace(request.AppVersion) ? null : request.AppVersion.Trim();
        if (version is { Length: > AppVersionLength }) version = version[..AppVersionLength];
        var codes = (request.UnmappedItemCodes ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Select(c => c.Length > CodeLength ? c[..CodeLength] : c)
            .Distinct()
            .Take(MaxUnmappedCodes)
            .ToList();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({SyncLockKeys.Heartbeat(homeId)}, 0))", ct);
        var updated = await db.SyncHomes.Where(h => h.Id == homeId && h.CompanyId == companyId && h.RevokedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(h => h.LastSeenAt, receivedAt)
                .SetProperty(h => h.LastClockUtc, request.ClockUtc)
                .SetProperty(h => h.ClockSkewMs, skew)
                .SetProperty(h => h.UnsentEvents, Math.Max(0, request.UnsentEvents))
                .SetProperty(h => h.OldestUnsentAt, request.OldestUnsentAt)
                .SetProperty(h => h.FiscalPending, pending)
                .SetProperty(h => h.FiscalPast24h, past24h)
                .SetProperty(h => h.FiscalPast36h, past36h)
                .SetProperty(h => h.FiscalOverdue, overdue)
                .SetProperty(h => h.FiscalRejected, rejected)
                .SetProperty(h => h.AppVersion, version)
                .SetProperty(h => h.HeldMasterRows, Math.Max(0, request.HeldMasterRows)), ct);
        if (updated == 0) return;

        await UnmappedItemsAsync(companyId, homeId, codes, receivedAt, ct);
        await CloudMovesInHomedWarehousesAsync(companyId, homeId, receivedAt, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public static string UnmappedItemDetail(string code) => $"{UnmappedItemPrefix}{code}: this item has no mapping at the PC; its stock events are held.";

    private async Task UnmappedItemsAsync(Guid companyId, Guid homeId, List<string> codes, DateTimeOffset now, CancellationToken ct)
    {
        var details = codes.ToDictionary(UnmappedItemDetail, c => c);
        var open = await db.SyncDiscrepancies
            .Where(d => d.HomeId == homeId && d.Kind == DiscrepancyKind.UnmappedItem && d.AcknowledgedAt == null)
            .ToListAsync(ct);
        foreach (var gone in open.Where(d => d.Detail is null || !details.ContainsKey(d.Detail)))
        {
            gone.AcknowledgedAt = now;
            gone.Note = UnmappedItemResolvedNote;
        }

        var keys = details.Keys.ToList();
        var acknowledged = await db.SyncDiscrepancies.AsNoTracking()
            .Where(d => d.HomeId == homeId && d.Kind == DiscrepancyKind.UnmappedItem && d.AcknowledgedAt != null && keys.Contains(d.Detail!))
            .GroupBy(d => d.Detail!)
            .Select(g => g.OrderByDescending(d => d.DetectedAt).First())
            .ToListAsync(ct);
        var missing = details
            .Where(p => open.All(d => d.Detail != p.Key)
                && acknowledged.All(d => d.Detail != p.Key || d.Note == UnmappedItemResolvedNote && d.AcknowledgedByUserId == null))
            .ToList();
        if (missing.Count == 0) return;
        var numbers = missing.Select(p => int.TryParse(p.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : (int?)null)
            .Where(n => n is not null).Select(n => n!.Value).ToList();
        var items = await db.Items.AsNoTracking()
            .Where(i => i.CompanyId == companyId && numbers.Contains(i.Code))
            .Select(i => new { i.Id, i.Code })
            .ToListAsync(ct);
        foreach (var (detail, code) in missing)
        {
            var item = items.FirstOrDefault(i => i.Code.ToString(System.Globalization.CultureInfo.InvariantCulture) == code);
            db.SyncDiscrepancies.Add(new SyncDiscrepancy
            {
                Id = Guid.CreateVersion7(),
                CompanyId = companyId,
                HomeId = homeId,
                Kind = DiscrepancyKind.UnmappedItem,
                ItemId = item?.Id,
                Detail = detail,
                DetectedAt = now,
            });
        }
    }

    private async Task CloudMovesInHomedWarehousesAsync(Guid companyId, Guid homeId, DateTimeOffset now, CancellationToken ct)
    {
        var homed = await db.WarehouseHomes.AsNoTracking()
            .Where(w => w.HomeId == homeId && w.CompanyId == companyId)
            .OrderBy(w => w.WarehouseId)
            .Select(w => w.WarehouseId)
            .ToListAsync(ct);
        var set = string.Join(",", homed);
        if (RaceChecks.TryGetValue(homeId, out var last) && last.Homed == set && now - last.At < RaceCheckInterval) return;
        if (homed.Count == 0)
        {
            RaceChecks[homeId] = (now, set);
            return;
        }

        var locations = await db.StockLocations.AsNoTracking()
            .Where(l => l.CompanyId == companyId && l.WarehouseId != null && homed.Contains(l.WarehouseId.Value))
            .OrderBy(l => l.WarehouseId).ThenBy(l => l.Id)
            .Select(l => new { l.Id, WarehouseId = l.WarehouseId!.Value })
            .ToListAsync(ct);
        var flagged = new List<Guid>();
        foreach (var location in locations)
        {
            if (flagged.Contains(location.WarehouseId)) continue;
            var id = location.Id;
            if (await db.StockMoves.AnyAsync(m => m.CompanyId == companyId && (m.FromLocationId == id || m.ToLocationId == id), ct)) flagged.Add(location.WarehouseId);
        }
        RaceChecks[homeId] = (now, set);
        foreach (var warehouseId in flagged)
        {
            var detail = $"{CloudMovesInHomedWarehouse}: the cloud holds stock moves in warehouse {warehouseId}, which is homed at this PC.";
            var exists = await db.SyncDiscrepancies.AsNoTracking().AnyAsync(d => d.HomeId == homeId && d.Kind == DiscrepancyKind.WarehouseNotHomedHere
                && d.WarehouseId == warehouseId && d.Detail == detail, ct);
            if (exists) continue;
            db.SyncDiscrepancies.Add(new SyncDiscrepancy
            {
                Id = Guid.CreateVersion7(),
                CompanyId = companyId,
                HomeId = homeId,
                Kind = DiscrepancyKind.WarehouseNotHomedHere,
                WarehouseId = warehouseId,
                Detail = detail,
                DetectedAt = now,
            });
        }
    }

    public async Task<(List<HomeResponse> Items, int Total)> ListAsync(Guid companyId, int page, int pageSize, CancellationToken ct = default)
    {
        var query = db.SyncHomes.AsNoTracking().Where(h => h.CompanyId == companyId);
        var total = await query.CountAsync(ct);
        var homes = await query.OrderBy(h => h.Name).ThenBy(h => h.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var responses = new List<HomeResponse>();
        foreach (var home in homes) responses.Add(await ResponseAsync(home, ct));
        return (responses, total);
    }

    public async Task<HomeResponse?> UpdateSettingsAsync(Guid companyId, Guid homeId, int offlineAfterHours, CancellationToken ct = default)
    {
        var home = await db.SyncHomes.FirstOrDefaultAsync(h => h.Id == homeId && h.CompanyId == companyId, ct);
        if (home is null) return null;
        home.OfflineAfterHours = offlineAfterHours;
        await db.SaveChangesAsync(ct);
        return await ResponseAsync(home, ct);
    }

    public async Task<HomeResponse> ResponseAsync(SyncHome home, CancellationToken ct = default)
    {
        var applied = home.CurrentEpochId is { } epochId
            ? await db.SyncHomeEpochs.AsNoTracking().Where(e => e.EpochId == epochId).Select(e => (long?)e.AppliedThroughSeq).SingleOrDefaultAsync(ct) ?? 0
            : 0;
        var fiscal = home.FiscalPending is null
            ? null
            : new SefOutboxBands(home.FiscalPending ?? 0, home.FiscalPast24h ?? 0, home.FiscalPast36h ?? 0, home.FiscalOverdue ?? 0, home.FiscalRejected ?? 0);
        var flags = HomeStatus.Evaluate(home, clock.GetUtcNow());
        return new HomeResponse(home.Id, home.Name, home.LastSeenAt, flags.Offline, home.ClockSkewMs,
            home.UnsentEvents, home.OldestUnsentAt, fiscal, home.CurrentEpochId, applied, home.RevokedAt, home.OfflineAfterHours, home.HeldMasterRows,
            flags.ClockSkew, flags.UnsentOld, flags.FiscalAttention, home.AppVersion);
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
