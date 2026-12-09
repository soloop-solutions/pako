using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sef.Core.Store;
using Sef.Local.Data;

namespace Sef.Local;

public static class LocalCli
{
    private const string Snapshot = "snapshot";
    private const string MarkRestored = "mark-restored";
    private const string IsPristine = "is-pristine";
    private const string ResetClockFloor = "reset-clock-floor";
    private const int MaxReasonLength = 500;
    private static readonly TimeSpan AcceptedMargin = TimeSpan.FromMinutes(2);
    private const string Usage =
        "Usage: Sef.Local snapshot --data <dir> --to <file> | Sef.Local mark-restored --data <dir> | Sef.Local is-pristine --data <dir> [--exclusive]"
        + " | Sef.Local reset-clock-floor --data <dir> --to <ISO-8601 UTC time, e.g. 2026-12-08T09:30:00Z> --reason <text> (all paths fully qualified)";

    public static bool IsCommand(string[] args) => args.Length > 0 && args[0] is Snapshot or MarkRestored or IsPristine or ResetClockFloor;

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, TimeProvider? clock = null)
    {
        if (!IsCommand(args) || !TryParse(args[1..], out var values, out var exclusive) || !values.TryGetValue("--data", out var data)
            || !Path.IsPathFullyQualified(data)
            || (args[0] is Snapshot or ResetClockFloor) != values.ContainsKey("--to") || (args[0] == ResetClockFloor) != values.ContainsKey("--reason")
            || (exclusive && args[0] != IsPristine)
            || (args[0] == Snapshot && !Path.IsPathFullyQualified(values["--to"])))
        {
            await error.WriteLineAsync(Usage);
            return LocalOptions.ExitUsage;
        }
        var floor = default(DateTime);
        var reason = string.Empty;
        if (args[0] == ResetClockFloor && !TryParseReset(values["--to"], values["--reason"], out floor, out reason))
        {
            await error.WriteLineAsync($"--to must be an ISO-8601 UTC time ending in Z and --reason 1-{MaxReasonLength} characters. {Usage}");
            return LocalOptions.ExitUsage;
        }
        if (args[0] != IsPristine && !File.Exists(DatabasePath(data)))
        {
            await error.WriteLineAsync($"{DatabasePath(data)} does not exist.");
            return 1;
        }
        try
        {
            return args[0] switch
            {
                Snapshot => await SnapshotAsync(data, values["--to"], output, error),
                IsPristine => await IsPristineAsync(data, exclusive, output, error),
                ResetClockFloor => await ResetClockFloorAsync(data, floor, reason, output, error, clock ?? TimeProvider.System),
                _ => await MarkRestoredAsync(data, output, error, clock ?? TimeProvider.System),
            };
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync($"{args[0]} failed: {ex.Message.ReplaceLineEndings(" ")}");
            return 1;
        }
    }

    private static async Task<int> SnapshotAsync(string data, string target, TextWriter output, TextWriter error)
    {
        if (File.Exists(target) || Directory.Exists(target))
        {
            await error.WriteLineAsync($"{target} already exists; choose a new file.");
            return 1;
        }
        try
        {
            await using (var connection = new SqliteConnection(ConnectionString(data)))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "VACUUM INTO @target";
                command.Parameters.AddWithValue("@target", target);
                await command.ExecuteNonQueryAsync();
            }
            var copy = new SqliteConnectionStringBuilder { DataSource = target, Pooling = false, Mode = SqliteOpenMode.ReadWrite };
            await using (var connection = new SqliteConnection(copy.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA journal_mode=WAL";
                await command.ExecuteNonQueryAsync();
            }
            await using var written = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            written.Flush(true);
        }
        catch
        {
            File.Delete(target);
            throw;
        }
        await output.WriteLineAsync($"Snapshot of {DatabasePath(data)} written to {target}.");
        return 0;
    }

    private static async Task<int> MarkRestoredAsync(string data, TextWriter output, TextWriter error, TimeProvider clock)
    {
        using var instanceLock = InstanceLock.TryAcquire(data);
        if (instanceLock is null)
        {
            await error.WriteLineAsync($"Another Sef.Local instance holds {Path.Combine(data, "sef.lock")}; stop it before mark-restored.");
            return LocalOptions.ExitLocked;
        }
        if (await SchemaGuard.CheckAsync(data, CancellationToken.None) is { } newer)
        {
            await error.WriteLineAsync(newer);
            return SchemaGuard.ExitNewerSchema;
        }

        await using var db = new LocalDbContext(new DbContextOptionsBuilder<LocalDbContext>().UseSqlite(ConnectionString(data)).Options);
        await db.Database.MigrateAsync();
        await using var tx = await db.Dialect.BeginWriteAsync(db, CancellationToken.None);
        var settings = await db.Settings.SingleAsync();
        var now = clock.GetUtcNow().UtcDateTime;
        var previous = settings.RestoredAt;
        var latestRegister = await db.Registers.MaxAsync(r => (DateTime?)r.CreatedAt);
        var floor = settings.TenantId is { } bound ? await new LocalClockFloor().HighestAsync(db, bound, CancellationToken.None) : DateTimeOffset.MinValue;
        var latestCoupon = floor == DateTimeOffset.MinValue ? now : floor.UtcDateTime;
        var effective = new[] { now, latestRegister ?? now, latestCoupon, previous ?? now }.Max();
        var registers = settings.TenantId is { } tenant ? await db.Registers.CountAsync(r => r.TenantId == tenant) : 0;
        settings.RestoredAt = effective;
        if (settings.TenantId is { } tenantId)
        {
            db.AuditEvents.Add(new SefAuditEvent
            {
                Id = Guid.NewGuid(), TenantId = tenantId, Kind = AuditKinds.RegistersRestored, At = now,
                Detail = $"Marked as restored from a backup at {effective:O}; {registers} register(s) can no longer issue.",
            });
        }
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        var again = previous is { } earlier
            ? $" It was already marked at {earlier:O}; the mark only moves later, so registers onboarded since then are frozen too."
            : string.Empty;
        await output.WriteLineAsync(
            $"Marked as restored at {effective:O}: {registers} register(s) can no longer issue; sending continues. Onboard a new POS number to sell.{again}");
        return 0;
    }

    private static bool TryParseReset(string toText, string reasonText, out DateTime to, out string reason)
    {
        reason = reasonText.ReplaceLineEndings(" ").Trim();
        return DateTime.TryParse(toText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out to) && to.Kind == DateTimeKind.Utc
            && reason.Length is > 0 and <= MaxReasonLength;
    }

    private static async Task<int> ResetClockFloorAsync(string data, DateTime to, string reason, TextWriter output, TextWriter error, TimeProvider clock)
    {
        using var instanceLock = InstanceLock.TryAcquire(data);
        if (instanceLock is null)
        {
            await error.WriteLineAsync($"Another Sef.Local instance holds {Path.Combine(data, "sef.lock")}; stop it before reset-clock-floor.");
            return LocalOptions.ExitLocked;
        }
        if (await SchemaGuard.CheckAsync(data, CancellationToken.None) is { } newer)
        {
            await error.WriteLineAsync(newer);
            return SchemaGuard.ExitNewerSchema;
        }

        await using var db = new LocalDbContext(new DbContextOptionsBuilder<LocalDbContext>().UseSqlite(ConnectionString(data)).Options);
        await db.Database.MigrateAsync();
        await using var tx = await db.Dialect.BeginWriteAsync(db, CancellationToken.None);
        var settings = await db.Settings.SingleAsync();
        if (settings.TenantId is not { } tenant)
        {
            await error.WriteLineAsync("This Sef.Local store is not bound to a company; it has no clock floor.");
            return 1;
        }
        var current = await new LocalClockFloor().HighestAsync(db, tenant, CancellationToken.None);
        if (current == DateTimeOffset.MinValue || to > current.UtcDateTime)
        {
            await error.WriteLineAsync(current == DateTimeOffset.MinValue
                ? "No fiscal coupon has been issued, so there is no clock floor to lower."
                : $"The clock floor is {current:O}; reset-clock-floor only lowers it, so --to must not be later.");
            return LocalOptions.ExitUsage;
        }
        var training = Sef.Contracts.CouponKind.Training.ToString();
        var accepted = await db.Coupons.AsNoTracking()
            .Where(c => c.TenantId == tenant && c.Kind != training && c.State == CouponState.Accepted)
            .MaxAsync(c => (DateTime?)c.IssuedAt);
        if (accepted is { } atk && to < atk - AcceptedMargin)
        {
            await error.WriteLineAsync(
                $"ATK accepted a coupon issued at {atk:O}; --to may be at most {AcceptedMargin.TotalMinutes:0} minutes before it.");
            return LocalOptions.ExitUsage;
        }

        settings.ClockFloor = to;
        settings.ClockFloorMarks = await LocalClockFloor.MarksAsync(db, tenant, CancellationToken.None);
        db.AuditEvents.Add(new SefAuditEvent
        {
            Id = Guid.NewGuid(), TenantId = tenant, Kind = AuditKinds.ClockFloorReset, At = clock.GetUtcNow().UtcDateTime,
            Detail = $"Clock floor lowered from {current.UtcDateTime:O} to {to:O}. Reason: {reason}",
        });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await output.WriteLineAsync($"Clock floor lowered from {current.UtcDateTime:O} to {to:O}; start PAKO and issue a coupon to confirm.");
        return 0;
    }

    private static async Task<int> IsPristineAsync(string data, bool exclusive, TextWriter output, TextWriter error)
    {
        using var instanceLock = exclusive ? InstanceLock.TryAcquire(data) : null;
        if (exclusive && instanceLock is null)
        {
            await error.WriteLineAsync($"Another Sef.Local instance holds {Path.Combine(data, "sef.lock")}; stop it before is-pristine --exclusive.");
            return LocalOptions.ExitLocked;
        }
        if (!File.Exists(DatabasePath(data)))
        {
            await output.WriteLineAsync("pristine");
            return 0;
        }
        var readOnly = new SqliteConnectionStringBuilder(LocalDbContext.ConnectionString(data)) { Pooling = false, Mode = SqliteOpenMode.ReadOnly };
        await using var connection = new SqliteConnection(readOnly.ToString());
        List<string> unknown;
        try
        {
            await connection.OpenAsync();
            unknown = await UnknownMigrationsAsync(connection, readOnly.ToString());
        }
        catch (SqliteException ex)
        {
            await error.WriteLineAsync(SchemaGuard.Unreadable(ex));
            return SchemaGuard.ExitNewerSchema;
        }
        if (unknown.Count > 0)
        {
            await error.WriteLineAsync(SchemaGuard.Newer(unknown));
            return SchemaGuard.ExitNewerSchema;
        }
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT (SELECT count(*) FROM coupons), (SELECT count(*) FROM registers), (SELECT count(*) FROM register_certificates), (SELECT count(*) FROM transmission_log)";
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        long coupons = reader.GetInt64(0), registers = reader.GetInt64(1), certificates = reader.GetInt64(2), transmissions = reader.GetInt64(3);
        if (coupons + registers + certificates + transmissions == 0)
        {
            await output.WriteLineAsync("pristine");
            return 0;
        }
        await output.WriteLineAsync(
            $"not-pristine: coupons={coupons} registers={registers} register_certificates={certificates} transmission_log={transmissions}");
        return 1;
    }

    private static async Task<List<string>> UnknownMigrationsAsync(SqliteConnection connection, string connectionString)
    {
        var applied = new List<string>();
        await using (var exists = connection.CreateCommand())
        {
            exists.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsHistory'";
            if ((long)(await exists.ExecuteScalarAsync())! == 0) return applied;
        }
        await using (var history = connection.CreateCommand())
        {
            history.CommandText = "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\"";
            await using var reader = await history.ExecuteReaderAsync();
            while (await reader.ReadAsync()) applied.Add(reader.GetString(0));
        }
        await using var db = new LocalDbContext(new DbContextOptionsBuilder<LocalDbContext>().UseSqlite(connectionString).Options);
        var known = db.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
        return applied.Where(m => !known.Contains(m)).ToList();
    }

    private static string DatabasePath(string data) => Path.Combine(data, "sef.db");

    private static string ConnectionString(string data) =>
        new SqliteConnectionStringBuilder(LocalDbContext.ConnectionString(data)) { Pooling = false, Mode = SqliteOpenMode.ReadWrite }.ToString();

    private static bool TryParse(string[] args, out Dictionary<string, string> values, out bool exclusive)
    {
        values = new Dictionary<string, string>(StringComparer.Ordinal);
        exclusive = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--exclusive")
            {
                if (exclusive) return false;
                exclusive = true;
                continue;
            }
            if (args[i] is not ("--data" or "--to" or "--reason") || i + 1 >= args.Length || values.ContainsKey(args[i])) return false;
            values[args[i]] = args[++i];
        }
        return true;
    }
}
