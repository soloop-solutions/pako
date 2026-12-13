using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sef.Local.Data;

namespace Sef.Local;

public static class SchemaGuard
{
    public const int ExitNewerSchema = 78;

    public static async Task<string?> CheckAsync(string dataDirectory, CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(dataDirectory, "sef.db"))) return null;
        var connection = new SqliteConnectionStringBuilder(LocalDbContext.ConnectionString(dataDirectory)) { Pooling = false, Mode = SqliteOpenMode.ReadWrite };
        await using var db = new LocalDbContext(new DbContextOptionsBuilder<LocalDbContext>().UseSqlite(connection.ToString()).Options);
        var known = db.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
        List<string> unknown;
        try
        {
            unknown = (await db.Database.GetAppliedMigrationsAsync(ct)).Where(m => !known.Contains(m)).ToList();
        }
        catch (SqliteException ex)
        {
            return Unreadable(ex);
        }
        return unknown.Count == 0 ? null : Newer(unknown);
    }

    public static string Unreadable(SqliteException ex) =>
        $"sef.db cannot be read as a Sef.Local database: {ex.Message.ReplaceLineEndings(" ")}";

    public static string Newer(IEnumerable<string> unknown) =>
        $"sef.db was migrated by a newer Sef.Local ({string.Join(", ", unknown)}); install that version or newer, this build will not open it.";
}
