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

    private static Task<(int Exit, string Output, string Error)> Run(params string[] args) => RunAt(null, args);

    private static async Task<(int Exit, string Output, string Error)> RunAt(TimeProvider? clock, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await LocalCli.RunAsync(args, output, error, clock);
        return (exit, output.ToString(), error.ToString());
    }

    private static async Task<DateTime?> RestoredAt(string directory)
    {
        await using (var db = Open(directory))
        {
            var restoredAt = (await db.Settings.AsNoTracking().SingleAsync()).RestoredAt;
            LocalStore.ClearPool(directory);
            return restoredAt;
        }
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
            LocalStore.ClearPool(target);
            Directory.Delete(target, true);
        }
    }

    [Fact]
    public async Task Snapshot_IsWal_SchemaGuardAndMarkRestoredAccept()
    {
        var target = LocalHost.NewDirectory();
        Directory.CreateDirectory(target);
        try
        {
            Guid tenant;
            await using (var host = await LocalHost.StartAsync())
            {
                tenant = host.TenantId;
                await host.OnboardedRegisterAsync(1, 1);
                await host.WithStoreAsync(async db =>
                {
                    db.AuditEvents.Add(Audit(host.TenantId, "one"));
                    db.AuditEvents.Add(Audit(host.TenantId, "two"));
                    return await db.SaveChangesAsync();
                });
                var (snapshotExit, _, snapshotError) = await Run("snapshot", "--data", host.Directory, "--to", Path.Combine(target, "sef.db"));
                Assert.True(snapshotExit == 0, snapshotError);
            }
            await using (var copy = Open(target))
            {
                Assert.Null(await AuditChain.VerifyAsync(copy, tenant, CancellationToken.None));
                Assert.Equal(2, await copy.AuditEvents.CountAsync(e => e.TenantId == tenant));
                var connection = copy.Database.GetDbConnection();
                await connection.OpenAsync();
                await using var check = connection.CreateCommand();
                check.CommandText = "PRAGMA integrity_check";
                Assert.Equal("ok", await check.ExecuteScalarAsync());
            }
            LocalStore.ClearPool(target);

            var header = new byte[20];
            await using (var file = File.OpenRead(Path.Combine(target, "sef.db"))) await file.ReadExactlyAsync(header);
            Assert.Equal(2, header[18]);
            Assert.Equal(2, header[19]);
            Assert.False(File.Exists(Path.Combine(target, "sef.db-wal")));
            Assert.Null(await SchemaGuard.CheckAsync(target, CancellationToken.None));
            var (exit, _, error) = await Run("mark-restored", "--data", target);
            Assert.True(exit == 0, error);
            Assert.NotNull(await RestoredAt(target));
        }
        finally
        {
            LocalStore.ClearPool(target);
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
            LocalStore.ClearPool(directory);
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
            LocalStore.ClearPool(directory);
            Directory.Delete(directory, true);
        }
    }

    private static string Utc(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<DateTimeOffset> IssueAheadAsync(string directory, Guid tenant, TimeSpan ahead)
    {
        await using var host = await LocalHost.StartAsync(directory: directory, tenantId: tenant);
        var register = await host.OnboardedRegisterAsync(1, 1);
        host.SetNow(host.Now + ahead);
        return (await ClockGuardTests.Issued(host, register, "ahead")).IssuedAt;
    }

    private static async Task<LocalSettings> Settings(string directory)
    {
        await using var db = Open(directory);
        var settings = await db.Settings.AsNoTracking().SingleAsync();
        LocalStore.ClearPool(directory);
        return settings;
    }

    [Fact]
    public async Task ResetClockFloor_WhileHostRunning_Exits75()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        await ClockGuardTests.Issued(host, register, "first");

        var (exit, _, error) = await Run("reset-clock-floor", "--data", host.Directory, "--to", Utc(host.Now.AddMinutes(-1)), "--reason", "ticket 1");

        Assert.Equal(75, exit);
        Assert.Contains("sef.lock", error);
        Assert.Null(await host.WithStoreAsync(async db => (await ((LocalDbContext)db).Settings.SingleAsync()).ClockFloor));
    }

    [Fact]
    public async Task ResetClockFloor_ForwardWrongClock_Lowered_Audited_SigningResumes_FloorKeptAcrossRestart()
    {
        var directory = LocalHost.NewDirectory();
        var tenant = Guid.NewGuid();
        try
        {
            var ahead = await IssueAheadAsync(directory, tenant, TimeSpan.FromDays(30));
            Guid register;
            DateTimeOffset to;
            await using (var refused = await LocalHost.StartAsync(directory: directory, tenantId: tenant))
            {
                register = await refused.WithStoreAsync(db => db.Registers.Select(r => r.Id).SingleAsync());
                var problem = await ClockGuardTests.Refused(await ClockGuardTests.Post(refused, register, "corrected-clock"), Sef.Contracts.ProblemCodes.ClockRejected);
                Assert.Contains("earlier than the last fiscal coupon", problem.Message);
                to = refused.Now.AddMinutes(-1);
            }

            var (exit, output, error) = await Run("reset-clock-floor", "--data", directory, "--to", Utc(to), "--reason", "Clock was a month ahead, ticket 42");
            Assert.True(exit == 0, error);
            Assert.Contains("lowered", output);

            var settings = await Settings(directory);
            Assert.Equal(Utc(to), Utc(settings.ClockFloor!.Value));
            await using (var db = Open(directory))
            {
                var audit = await db.AuditEvents.AsNoTracking().SingleAsync(e => e.Kind == AuditKinds.ClockFloorReset);
                Assert.Equal(tenant, audit.TenantId);
                Assert.Contains(ahead.UtcDateTime.ToString("O"), audit.Detail);
                Assert.Contains("ticket 42", audit.Detail);
                Assert.Null(await AuditChain.VerifyAsync(db, tenant, CancellationToken.None));
            }
            LocalStore.ClearPool(directory);

            DateTimeOffset resumed;
            await using (var host = await LocalHost.StartAsync(directory: directory, tenantId: tenant))
            {
                resumed = (await ClockGuardTests.Issued(host, register, "after-reset")).IssuedAt;
                host.SetNow(to.AddMinutes(-5));
                await ClockGuardTests.Refused(await ClockGuardTests.Post(host, register, "before-new-floor"), Sef.Contracts.ProblemCodes.ClockRejected);
            }

            await using (var restarted = await LocalHost.StartAsync(directory: directory, tenantId: tenant))
            {
                restarted.SetNow(resumed.AddSeconds(-30));
                var problem = await ClockGuardTests.Refused(await ClockGuardTests.Post(restarted, register, "behind-resumed"), Sef.Contracts.ProblemCodes.ClockRejected);
                Assert.Contains("earlier than the last fiscal coupon", problem.Message);
                restarted.SetNow(resumed.AddSeconds(5));
                await ClockGuardTests.Issued(restarted, register, "after-restart");
            }
        }
        finally
        {
            LocalStore.ClearPool(directory);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task MarkRestored_AfterResetClockFloor_UsesTheLoweredFloor_NewRegisterSigns()
    {
        var directory = LocalHost.NewDirectory();
        var tenant = Guid.NewGuid();
        try
        {
            var ahead = await IssueAheadAsync(directory, tenant, TimeSpan.FromDays(30));
            var to = DateTimeOffset.UtcNow.AddMinutes(-1);
            var (resetExit, _, resetError) = await Run("reset-clock-floor", "--data", directory, "--to", Utc(to), "--reason", "ticket 7");
            Assert.True(resetExit == 0, resetError);

            var (exit, _, error) = await Run("mark-restored", "--data", directory);
            Assert.True(exit == 0, error);
            Assert.True((await Settings(directory)).RestoredAt < ahead.UtcDateTime.AddDays(-29));

            await using var host = await LocalHost.StartAsync(directory: directory, tenantId: tenant);
            var fresh = await host.OnboardedRegisterAsync(1, 2);
            await ClockGuardTests.Issued(host, fresh, "new-till");
        }
        finally
        {
            LocalStore.ClearPool(directory);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ResetClockFloor_WithTrainingCoupons_NumberingStaysGapless()
    {
        var directory = LocalHost.NewDirectory();
        var tenant = Guid.NewGuid();
        try
        {
            Guid register;
            await using (var host = await LocalHost.StartAsync(directory: directory, tenantId: tenant))
            {
                register = await host.OnboardedRegisterAsync(1, 1);
                host.SetNow(host.Now.AddDays(30));
                await ClockGuardTests.Issued(host, register, "ahead-sale");
                await ClockGuardTests.Issued(host, register, "ahead-training", Sef.Contracts.CouponKind.Training);
            }
            var (resetExit, _, resetError) = await Run("reset-clock-floor", "--data", directory, "--to", Utc(DateTimeOffset.UtcNow.AddMinutes(-1)), "--reason", "ticket 8");
            Assert.True(resetExit == 0, resetError);

            await using (var host = await LocalHost.StartAsync(directory: directory, tenantId: tenant))
            {
                await ClockGuardTests.Issued(host, register, "training-after", Sef.Contracts.CouponKind.Training);
                await ClockGuardTests.Issued(host, register, "sale-after");
                await ClockGuardTests.Issued(host, register, "sale-after-2");
                var ids = await host.WithStoreAsync(db => db.Coupons.AsNoTracking()
                    .Where(c => c.RegisterId == register).OrderBy(c => c.CreatedAt).ThenBy(c => c.CouponId).Select(c => c.CouponId).ToListAsync());
                Assert.Equal(5, ids.Count);
                Assert.Equal(Enumerable.Range(0, 5).Select(i => ids.Min() + i), ids.Order());
                Assert.Equal(ids.Max(), await host.WithStoreAsync(db => db.Coupons.Where(c => c.IdempotencyKey == "sale-after-2").Select(c => c.CouponId).SingleAsync()));
            }
        }
        finally
        {
            LocalStore.ClearPool(directory);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task MarkRestored_PreMigrationStore_UpgradedAndMarked()
    {
        var directory = LocalHost.NewDirectory();
        Directory.CreateDirectory(directory);
        try
        {
            var tenant = Guid.NewGuid();
            await using (var db = Open(directory))
            {
                await Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(db)
                    .MigrateAsync("20261208181554_InitialLocalSchema");
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE local_settings SET \"TenantId\" = {tenant} WHERE \"Id\" = 1");
            }
            LocalStore.ClearPool(directory);

            var (exit, _, error) = await Run("mark-restored", "--data", directory);

            Assert.True(exit == 0, error);
            await using (var db = Open(directory))
            {
                Assert.Contains(await db.Database.GetAppliedMigrationsAsync(), m => m.EndsWith("_LocalClockFloorOverride", StringComparison.Ordinal));
                Assert.NotNull((await db.Settings.AsNoTracking().SingleAsync()).RestoredAt);
            }
        }
        finally
        {
            LocalStore.ClearPool(directory);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ResetClockFloor_Raising_Exits64_NothingWritten()
    {
        var directory = LocalHost.NewDirectory();
        var tenant = Guid.NewGuid();
        try
        {
            var ahead = await IssueAheadAsync(directory, tenant, TimeSpan.FromHours(1));

            var (exit, _, error) = await Run("reset-clock-floor", "--data", directory, "--to", Utc(ahead.AddMinutes(1)), "--reason", "raise");

            Assert.Equal(64, exit);
            Assert.Contains("only lowers", error);
            Assert.Null((await Settings(directory)).ClockFloor);
            await using var db = Open(directory);
            Assert.Equal(0, await db.AuditEvents.CountAsync(e => e.Kind == AuditKinds.ClockFloorReset));
        }
        finally
        {
            LocalStore.ClearPool(directory);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ResetClockFloor_BeforeAtkAcceptedCoupon_Exits64()
    {
        var directory = LocalHost.NewDirectory();
        var tenant = Guid.NewGuid();
        try
        {
            var ahead = await IssueAheadAsync(directory, tenant, TimeSpan.FromHours(1));
            await using (var db = Open(directory))
            {
                await db.Coupons.ExecuteUpdateAsync(u => u.SetProperty(c => c.State, CouponState.Accepted));
            }
            LocalStore.ClearPool(directory);

            var (refusedExit, _, refusedError) = await Run("reset-clock-floor", "--data", directory, "--to", Utc(ahead.AddMinutes(-3)), "--reason", "too far");
            Assert.Equal(64, refusedExit);
            Assert.Contains("ATK accepted", refusedError);
            Assert.Null((await Settings(directory)).ClockFloor);

            var (exit, _, error) = await Run("reset-clock-floor", "--data", directory, "--to", Utc(ahead.AddMinutes(-1)), "--reason", "within margin");
            Assert.True(exit == 0, error);
        }
        finally
        {
            LocalStore.ClearPool(directory);
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData("2026-12-08T09:30:00+01:00", "ticket")]
    [InlineData("2026-12-08T09:30:00", "ticket")]
    [InlineData("yesterday", "ticket")]
    [InlineData("2026-12-08T09:30:00Z", " ")]
    public async Task ResetClockFloor_BadArguments_Exits64(string to, string reason)
    {
        var directory = LocalHost.NewDirectory();
        var (exit, output, error) = await Run("reset-clock-floor", "--data", directory, "--to", to, "--reason", reason);

        Assert.Equal(64, exit);
        Assert.Equal("", output);
        Assert.Contains("Usage", error);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task ResetClockFloor_MissingReason_Exits64()
    {
        var (exit, _, error) = await Run("reset-clock-floor", "--data", LocalHost.NewDirectory(), "--to", "2026-12-08T09:30:00Z");

        Assert.Equal(64, exit);
        Assert.Contains("Usage", error);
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
            LocalStore.ClearPool(directory);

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
            LocalStore.ClearPool(directory);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task MarkRestored_ClockBehind_StillFreezesAllRegisters()
    {
        var directory = LocalHost.NewDirectory();
        var tenant = Guid.NewGuid();
        try
        {
            Guid first, second;
            DateTime latestCreated;
            await using (var host = await LocalHost.StartAsync(directory: directory, tenantId: tenant))
            {
                first = await host.OnboardedRegisterAsync(1, 1);
                second = await host.OnboardedRegisterAsync(1, 2);
                await ClockGuardTests.Issued(host, first, "sold");
                latestCreated = await host.WithStoreAsync(db => db.Registers.MaxAsync(r => r.CreatedAt));
            }

            var (exit, output, error) = await RunAt(new MutableClock(DateTimeOffset.UtcNow.AddDays(-3)), "mark-restored", "--data", directory);

            Assert.True(exit == 0, error);
            var restoredAt = await RestoredAt(directory);
            Assert.True(restoredAt >= latestCreated);
            Assert.Contains(restoredAt!.Value.ToString("O"), output);
            await using var restored = await LocalHost.StartAsync(directory: directory, tenantId: tenant);
            await ClockGuardTests.Refused(await ClockGuardTests.Post(restored, first, "first-after"), Sef.Contracts.ProblemCodes.RegisterRestored);
            await ClockGuardTests.Refused(await ClockGuardTests.Post(restored, second, "second-after"), Sef.Contracts.ProblemCodes.RegisterRestored);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task MarkRestored_Twice_NeverMovesBackwards()
    {
        var directory = LocalHost.NewDirectory();
        try
        {
            await using (var host = await LocalHost.StartAsync(directory: directory))
            {
                await host.OnboardedRegisterAsync(1, 1);
            }
            var later = new MutableClock(DateTimeOffset.UtcNow.AddDays(1));

            var (firstExit, _, _) = await RunAt(later, "mark-restored", "--data", directory);
            var first = await RestoredAt(directory);
            var (secondExit, secondOutput, _) = await RunAt(new MutableClock(DateTimeOffset.UtcNow.AddDays(-1)), "mark-restored", "--data", directory);
            var second = await RestoredAt(directory);

            Assert.Equal((0, 0), (firstExit, secondExit));
            Assert.Equal(later.UtcNow, first);
            Assert.Equal(first, second);
            Assert.Contains("already", secondOutput);
        }
        finally
        {
            LocalStore.ClearPool(directory);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task NotADatabase_Exits78_OneLine()
    {
        var directory = LocalHost.NewDirectory();
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "sef.db"), "this is not a database file at all, just text padding it out....");

            var message = await SchemaGuard.CheckAsync(directory, CancellationToken.None);
            var exit = await LocalProgram.Main(["--environment", "Testing", $"--SEF_LOCAL_DATA={directory}", $"--SEF_LOCAL_TOKEN={LocalHost.NewToken()}",
                "--urls", "http://127.0.0.1:5099", "--Sef:AllowDevKey=true"]);

            Assert.Equal(78, exit);
            Assert.NotNull(message);
            Assert.DoesNotContain('\n', message);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static async Task WithDirectory(Func<string, Task> body)
    {
        var directory = LocalHost.NewDirectory();
        Directory.CreateDirectory(directory);
        try
        {
            await body(directory);
        }
        finally
        {
            LocalStore.ClearPool(directory);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public Task IsPristine_NoDatabase_Pristine() => WithDirectory(async directory =>
    {
        var (exit, output, error) = await Run("is-pristine", "--data", directory);

        Assert.True(exit == 0, error);
        Assert.Equal("pristine", output.Trim());
        Assert.False(File.Exists(Path.Combine(directory, "sef.db")));
    });

    [Fact]
    public Task IsPristine_EmptyMigratedDatabase_Pristine() => WithDirectory(async directory =>
    {
        await using (var db = Open(directory)) await db.Database.MigrateAsync();
        LocalStore.ClearPool(directory);
        var before = await File.ReadAllBytesAsync(Path.Combine(directory, "sef.db"));

        var (exit, output, error) = await Run("is-pristine", "--data", directory);

        Assert.True(exit == 0, error);
        Assert.Equal("pristine", output.Trim());
        Assert.Equal(before, await File.ReadAllBytesAsync(Path.Combine(directory, "sef.db")));
    });

    [Fact]
    public Task IsPristine_TenantBoundOnly_Pristine_EvenWhileHostRuns() => WithDirectory(async directory =>
    {
        await using var host = await LocalHost.StartAsync(directory: directory);
        Assert.NotNull(await host.WithStoreAsync(async db => (await ((LocalDbContext)db).Settings.AsNoTracking().SingleAsync()).TenantId));

        var (exit, output, error) = await Run("is-pristine", "--data", directory);

        Assert.True(exit == 0, error);
        Assert.Equal("pristine", output.Trim());
    });

    [Fact]
    public Task IsPristine_WithRegister_NotPristine() => WithDirectory(async directory =>
    {
        await using (var host = await LocalHost.StartAsync(directory: directory)) await host.OnboardedRegisterAsync(1, 1);
        LocalStore.ClearPool(directory);

        var (exit, output, _) = await Run("is-pristine", "--data", directory);

        Assert.Equal(1, exit);
        Assert.StartsWith("not-pristine:", output.Trim());
        Assert.Contains("registers=1", output);
        Assert.Contains("coupons=0", output);
    });

    [Fact]
    public Task IsPristine_WithCoupon_NotPristine() => WithDirectory(async directory =>
    {
        await using (var host = await LocalHost.StartAsync(directory: directory))
        {
            var register = await host.OnboardedRegisterAsync(1, 1);
            await ClockGuardTests.Issued(host, register, "pristine-check");
        }
        LocalStore.ClearPool(directory);

        var (exit, output, _) = await Run("is-pristine", "--data", directory);

        Assert.Equal(1, exit);
        Assert.Contains("coupons=1", output);
    });

    [Fact]
    public Task IsPristine_NewerSchema_Exits78() => WithDirectory(async directory =>
    {
        await using (var db = Open(directory))
        {
            await db.Database.MigrateAsync();
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ('20991231000000_FromANewerBuild', '10.0.11')");
        }
        LocalStore.ClearPool(directory);

        var (exit, _, error) = await Run("is-pristine", "--data", directory);

        Assert.Equal(78, exit);
        Assert.Contains("20991231000000_FromANewerBuild", error);
    });

    [Fact]
    public Task IsPristine_GarbageFile_Exits78() => WithDirectory(async directory =>
    {
        await File.WriteAllTextAsync(Path.Combine(directory, "sef.db"), "this is not a database file at all, just text padding it out....");

        var (exit, output, error) = await Run("is-pristine", "--data", directory);

        Assert.Equal(78, exit);
        Assert.Equal("", output);
        Assert.DoesNotContain('\n', error.TrimEnd());
    });

    [Fact]
    public Task IsPristine_Exclusive_WhileHostRuns_Exits75() => WithDirectory(async directory =>
    {
        await using var host = await LocalHost.StartAsync(directory: directory);

        var (exit, output, error) = await Run("is-pristine", "--data", directory, "--exclusive");

        Assert.Equal(75, exit);
        Assert.Equal("", output);
        Assert.Contains("sef.lock", error);
    });

    [Fact]
    public Task IsPristine_Exclusive_NoHost_ReportsAndReleasesTheLock() => WithDirectory(async directory =>
    {
        var absent = await Run("is-pristine", "--data", directory, "--exclusive");
        Assert.Equal((0, "pristine"), (absent.Exit, absent.Output.Trim()));

        await using (var db = Open(directory)) await db.Database.MigrateAsync();
        LocalStore.ClearPool(directory);
        var empty = await Run("is-pristine", "--exclusive", "--data", directory);
        Assert.Equal((0, "pristine"), (empty.Exit, empty.Output.Trim()));

        await using (var host = await LocalHost.StartAsync(directory: directory)) await host.OnboardedRegisterAsync(1, 1);
        LocalStore.ClearPool(directory);
        var data = await Run("is-pristine", "--data", directory, "--exclusive");
        Assert.Equal(1, data.Exit);
        Assert.Contains("registers=1", data.Output);

        using var released = InstanceLock.TryAcquire(directory);
        Assert.NotNull(released);
    });

    [Fact]
    public Task IsPristine_LiveWal_LeavesEveryFileUnchanged() => WithDirectory(async directory =>
    {
        await using (var db = Open(directory)) await db.Database.MigrateAsync();
        LocalStore.ClearPool(directory);
        var writerString = new SqliteConnectionStringBuilder(LocalDbContext.ConnectionString(directory)) { Pooling = false }.ToString();
        await using var writer = new SqliteConnection(writerString);
        await writer.OpenAsync();
        await using (var command = writer.CreateCommand())
        {
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; UPDATE local_settings SET RestoredAt = NULL;";
            await command.ExecuteNonQueryAsync();
        }
        var files = new[] { "sef.db", "sef.db-wal", "sef.db-shm" }.Select(n => Path.Combine(directory, n)).ToArray();
        Assert.True(File.Exists(files[1]));
        var before = files.Select(f => File.Exists(f) ? Convert.ToHexString(File.ReadAllBytes(f)) : null).ToArray();

        var (exit, output, error) = await Run("is-pristine", "--data", directory);

        Assert.True(exit == 0, error);
        Assert.Equal("pristine", output.Trim());
        Assert.Equal(before[0], Convert.ToHexString(File.ReadAllBytes(files[0])));
        Assert.Equal(before[1], Convert.ToHexString(File.ReadAllBytes(files[1])));
    });

    [Fact]
    public async Task IsPristine_Usage_Exits64()
    {
        Assert.Equal(64, (await Run("mark-restored", "--data", Path.GetTempPath(), "--exclusive")).Exit);
        Assert.Equal(64, (await Run("snapshot", "--data", Path.GetTempPath(), "--to", Path.Combine(Path.GetTempPath(), "x.db"), "--exclusive")).Exit);
        Assert.Equal(64, (await Run("is-pristine", "--data", Path.GetTempPath(), "--exclusive", "--exclusive")).Exit);
        Assert.Equal(64, (await Run("is-pristine")).Exit);
        Assert.Equal(64, (await Run("is-pristine", "--data", "relative/dir")).Exit);
        Assert.Equal(64, (await Run("is-pristine", "--data", Path.GetTempPath(), "--to", Path.Combine(Path.GetTempPath(), "x.db"))).Exit);
    }
}
