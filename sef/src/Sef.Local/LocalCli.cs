using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sef.Core.Store;
using Sef.Local.Data;

namespace Sef.Local;

public static class LocalCli
{
    private const string Snapshot = "snapshot";
    private const string MarkRestored = "mark-restored";
    private const string Usage =
        "Usage: Sef.Local snapshot --data <dir> --to <file> | Sef.Local mark-restored --data <dir> (both paths fully qualified)";

    public static bool IsCommand(string[] args) => args.Length > 0 && args[0] is Snapshot or MarkRestored;

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error)
    {
        if (!IsCommand(args) || !TryParse(args[1..], out var values) || !values.TryGetValue("--data", out var data)
            || (args[0] == Snapshot) != values.ContainsKey("--to") || values.Values.Any(v => !Path.IsPathFullyQualified(v)))
        {
            await error.WriteLineAsync(Usage);
            return LocalOptions.ExitUsage;
        }
        if (!File.Exists(DatabasePath(data)))
        {
            await error.WriteLineAsync($"{DatabasePath(data)} does not exist.");
            return 1;
        }
        try
        {
            return args[0] == Snapshot
                ? await SnapshotAsync(data, values["--to"], output, error)
                : await MarkRestoredAsync(data, output, error);
        }
        catch (SqliteException ex)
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
        await using (var connection = new SqliteConnection(ConnectionString(data)))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "VACUUM INTO @target";
            command.Parameters.AddWithValue("@target", target);
            await command.ExecuteNonQueryAsync();
        }
        await using (var written = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            written.Flush(true);
        }
        await output.WriteLineAsync($"Snapshot of {DatabasePath(data)} written to {target}.");
        return 0;
    }

    private static async Task<int> MarkRestoredAsync(string data, TextWriter output, TextWriter error)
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
        await using var tx = await db.Dialect.BeginWriteAsync(db, CancellationToken.None);
        var settings = await db.Settings.SingleAsync();
        var now = DateTime.UtcNow;
        var registers = settings.TenantId is { } tenant ? await db.Registers.CountAsync(r => r.TenantId == tenant) : 0;
        settings.RestoredAt = now;
        if (settings.TenantId is { } tenantId)
        {
            db.AuditEvents.Add(new SefAuditEvent
            {
                Id = Guid.NewGuid(), TenantId = tenantId, Kind = AuditKinds.RegistersRestored, At = now,
                Detail = $"Marked as restored from a backup; {registers} register(s) can no longer issue.",
            });
        }
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await output.WriteLineAsync($"Marked as restored at {now:O}: {registers} register(s) can no longer issue; sending continues. Onboard a new POS number to sell.");
        return 0;
    }

    private static string DatabasePath(string data) => Path.Combine(data, "sef.db");

    private static string ConnectionString(string data) =>
        new SqliteConnectionStringBuilder(LocalDbContext.ConnectionString(data)) { Pooling = false, Mode = SqliteOpenMode.ReadWrite }.ToString();

    private static bool TryParse(string[] args, out Dictionary<string, string> values)
    {
        values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is not ("--data" or "--to") || i + 1 >= args.Length || values.ContainsKey(args[i])) return false;
            values[args[i]] = args[++i];
        }
        return true;
    }
}
