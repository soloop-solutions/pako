using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sef.Core.Store;
using Sef.Local.Data;

namespace Sef.Local.Tests;

public class LocalCliTests
{
    private static LocalDbContext Open(string directory) =>
        new(new DbContextOptionsBuilder<LocalDbContext>().UseSqlite(LocalDbContext.ConnectionString(directory)).Options);

    private static SefAuditEvent Audit(Guid tenantId, string detail) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenantId, Kind = AuditKinds.TenantBound, At = DateTime.UtcNow, Detail = detail,
    };

    private static async Task<(int Exit, string Output, string Error)> Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await LocalCli.RunAsync(args, output, error);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Snapshot_WhileIssuing_ProducesVerifiableCopy()
    {
        var target = LocalHost.NewDirectory();
        Directory.CreateDirectory(target);
        try
        {
            await using var host = await LocalHost.StartAsync();
            var register = await host.OnboardedRegisterAsync(1, 1);
            await host.WithStoreAsync(async db =>
            {
                db.AuditEvents.Add(Audit(host.TenantId, "one"));
                db.AuditEvents.Add(Audit(host.TenantId, "two"));
                return await db.SaveChangesAsync();
            });
            for (var n = 0; n < 5; n++) await ClockGuardTests.Issued(host, register, $"before-{n}");
            var before = await host.WithStoreAsync(db => db.Coupons.CountAsync());

            using var stop = new CancellationTokenSource();
            var issuing = Task.Run(async () =>
            {
                var n = 0;
                while (!stop.IsCancellationRequested) await ClockGuardTests.Issued(host, register, $"during-{n++}");
                return n;
            });
            await Task.Delay(100);
            var (exit, output, error) = await Run("snapshot", "--data", host.Directory, "--to", Path.Combine(target, "sef.db"));
            stop.Cancel();
            var during = await issuing;

            Assert.True(exit == 0, error);
            Assert.Contains("sef.db", output);
            Assert.True(during > 0);
            await using var copy = Open(target);
            Assert.True(await copy.Coupons.CountAsync() >= before);
            Assert.Null(await AuditChain.VerifyAsync(copy, host.TenantId, CancellationToken.None));
            Assert.Equal(2, await copy.AuditEvents.CountAsync());
            var connection = copy.Database.GetDbConnection();
            await connection.OpenAsync();
            await using var check = connection.CreateCommand();
            check.CommandText = "PRAGMA integrity_check";
            Assert.Equal("ok", await check.ExecuteScalarAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(target, true);
        }
    }

    [Fact]
    public async Task Snapshot_ExistingTarget_Refused()
    {
        await using var host = await LocalHost.StartAsync();
        var target = Path.Combine(Path.GetTempPath(), "sef-local-host-tests", $"{Guid.NewGuid():N}.db");
        await File.WriteAllTextAsync(target, "keep me");
        try
        {
            var (exit, _, error) = await Run("snapshot", "--data", host.Directory, "--to", target);

            Assert.Equal(1, exit);
            Assert.Contains("already exists", error);
            Assert.Equal("keep me", await File.ReadAllTextAsync(target));
        }
        finally
        {
            File.Delete(target);
        }
    }

    [Fact]
    public async Task MarkRestored_Audited()
    {
        var directory = LocalHost.NewDirectory();
        var tenant = Guid.NewGuid();
        try
        {
            await using (var host = await LocalHost.StartAsync(directory: directory, tenantId: tenant))
            {
                await host.OnboardedRegisterAsync(1, 1);
                await host.OnboardedRegisterAsync(1, 2);
            }
            var startedAt = DateTime.UtcNow;

            var (exit, output, error) = await Run("mark-restored", "--data", directory);

            Assert.True(exit == 0, error);
            Assert.Contains("2", output);
            SqliteConnection.ClearAllPools();
            await using var db = Open(directory);
            var settings = await db.Settings.SingleAsync();
            Assert.NotNull(settings.RestoredAt);
            Assert.True(settings.RestoredAt >= startedAt);
            var audit = await db.AuditEvents.SingleAsync(e => e.Kind == AuditKinds.RegistersRestored);
            Assert.Equal(tenant, audit.TenantId);
            Assert.Contains("2", audit.Detail);
            Assert.Null(await AuditChain.VerifyAsync(db, tenant, CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task MarkRestored_WhileHostRunning_Refused()
    {
        await using var host = await LocalHost.StartAsync();
        await host.OnboardedRegisterAsync(1, 1);

        var (exit, _, error) = await Run("mark-restored", "--data", host.Directory);

        Assert.Equal(75, exit);
        Assert.Contains("sef.lock", error);
        Assert.Single(error.Trim().Split('\n'));
        Assert.Null(await host.WithStoreAsync(async db => (await ((LocalDbContext)db).Settings.SingleAsync()).RestoredAt));
    }

    [Fact]
    public async Task NewerSchema_Exits78()
    {
        var directory = LocalHost.NewDirectory();
        Directory.CreateDirectory(directory);
        try
        {
            await using (var db = Open(directory))
            {
                await db.Database.MigrateAsync();
                await db.Database.ExecuteSqlRawAsync(
                    "INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ('20991231000000_FromANewerBuild', '10.0.11')");
            }
            SqliteConnection.ClearAllPools();

            var message = await SchemaGuard.CheckAsync(directory, CancellationToken.None);
            var exit = await LocalProgram.Main(["--environment", "Testing", $"--SEF_LOCAL_DATA={directory}", $"--SEF_LOCAL_TOKEN={LocalHost.NewToken()}",
                "--urls", "http://127.0.0.1:5099", "--Sef:AllowDevKey=true"]);

            Assert.Equal(78, exit);
            Assert.Contains("20991231000000_FromANewerBuild", message);
            using var released = InstanceLock.TryAcquire(directory);
            Assert.NotNull(released);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }
}
