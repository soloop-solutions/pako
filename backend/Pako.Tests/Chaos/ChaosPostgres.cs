using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pako.Infrastructure;

namespace Pako.Tests.Chaos;

internal sealed class ChaosPostgres : IAsyncDisposable
{
    public const string EnvironmentVariable = "PAKO_CHAOS_DOCKER";
    public const string Container = "pako-chaos-pg";
    public const int Port = 5435;

    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);

    public static bool Enabled => Environment.GetEnvironmentVariable(EnvironmentVariable) == "1";

    public string ConnectionString { get; } =
        $"Host=localhost;Port={Port};Database=postgres;Username=postgres;Password=postgres;Pooling=false;Timeout=5";

    public static async Task<ChaosPostgres> StartAsync()
    {
        await DockerAsync($"rm -f {Container}", allowFailure: true);
        await DockerAsync($"run -d --name {Container} --shm-size=256m -e POSTGRES_PASSWORD=postgres -p {Port}:5432 postgres:16-alpine -c max_connections=200");
        var server = new ChaosPostgres();
        await server.WaitReadyAsync();
        await server.ExecAsync("CREATE EXTENSION IF NOT EXISTS pg_trgm SCHEMA public");
        return server;
    }

    public Task KillAsync() => DockerAsync($"kill -s KILL {Container}");

    public async Task StartAgainAsync()
    {
        await DockerAsync($"start {Container}");
        await WaitReadyAsync();
    }

    public async Task<PakoDbContext> CreateDatabaseAsync()
    {
        var schema = $"test_{Guid.NewGuid():N}";
        await ExecAsync($"CREATE SCHEMA \"{schema}\"");
        var cs = new NpgsqlConnectionStringBuilder(ConnectionString) { SearchPath = schema }.ConnectionString;
        var db = new PakoDbContext(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(cs).Options);
        await db.Database.MigrateAsync();
        return db;
    }

    public async ValueTask DisposeAsync() => await DockerAsync($"rm -f {Container}", allowFailure: true);

    private async Task ExecAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task WaitReadyAsync()
    {
        var deadline = DateTime.UtcNow + ReadyTimeout;
        while (true)
        {
            try
            {
                await ExecAsync("SELECT 1");
                return;
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException or IOException && DateTime.UtcNow < deadline)
            {
                await Task.Delay(200);
            }
        }
    }

    private static async Task DockerAsync(string arguments, bool allowFailure = false)
    {
        var info = new ProcessStartInfo("docker", arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var process = Process.Start(info)!;
        var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0 && !allowFailure) throw new InvalidOperationException($"docker {arguments} failed: {await stderr}");
    }
}

public sealed class ChaosDockerFactAttribute : FactAttribute
{
    public ChaosDockerFactAttribute()
    {
        if (!ChaosPostgres.Enabled) Skip = $"Needs Docker: set {ChaosPostgres.EnvironmentVariable}=1 to kill a private Postgres container ({ChaosPostgres.Container}, :{ChaosPostgres.Port}).";
    }
}
