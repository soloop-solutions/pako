using Microsoft.EntityFrameworkCore;
using Npgsql;
using Sef.Cloud.Data;

namespace Sef.Tests;

internal sealed class SefDatabase : IAsyncDisposable
{
    private static readonly string AdminConnectionString =
        Environment.GetEnvironmentVariable("PAKO_TEST_POSTGRES_CONNECTION")
        ?? "Host=localhost;Port=5433;Database=pako_dev;Username=postgres;Password=postgres";

    private readonly string _name;

    private SefDatabase(string name, string connectionString)
    {
        _name = name;
        ConnectionString = connectionString;
    }

    public string ConnectionString { get; }

    public static async Task<SefDatabase> CreateAsync()
    {
        var name = $"sef_test_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(AdminConnectionString))
        {
            await admin.OpenAsync();
            await using var create = admin.CreateCommand();
            create.CommandText = $"CREATE DATABASE \"{name}\"";
            await create.ExecuteNonQueryAsync();
        }

        var connectionString = new NpgsqlConnectionStringBuilder(AdminConnectionString) { Database = name, Pooling = false }.ConnectionString;
        var database = new SefDatabase(name, connectionString);
        await using var db = database.CreateContext();
        await db.Database.MigrateAsync();
        return database;
    }

    public SefDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<SefDbContext>().UseNpgsql(ConnectionString).Options);

    public async ValueTask DisposeAsync()
    {
        await using var admin = new NpgsqlConnection(AdminConnectionString);
        await admin.OpenAsync();
        await using var drop = admin.CreateCommand();
        drop.CommandText = $"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)";
        await drop.ExecuteNonQueryAsync();
    }
}
