using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Sef.Core.Issuing;
using Sef.Core.Store;
using Sef.Fiscal.Xk.Issuing;
using Sef.Local.Data;

namespace Sef.Local.Tests;

public class LocalStoreTests
{
    private const string WriteOnceFragment = "write-once";

    private static async Task<object?> Scalar(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private static async Task<object?> Scalar(LocalDbContext db, string sql)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            return await Scalar(db.Database.GetDbConnection(), sql);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task<List<string>> Names(LocalStore store, string type)
    {
        await using var db = store.NewContext();
        return await db.Database.SqlQueryRaw<string>("SELECT name AS \"Value\" FROM sqlite_master WHERE type = {0} ORDER BY name", type).ToListAsync();
    }

    [Fact]
    public async Task Pragmas_WalAndSynchronousFull_OnEveryConnection()
    {
        await using var store = await LocalStore.CreateAsync();

        for (var n = 0; n < 2; n++)
        {
            await using (var tamper = store.NewContext())
            {
                await Scalar(tamper, "PRAGMA synchronous=OFF; PRAGMA foreign_keys=OFF; PRAGMA recursive_triggers=OFF;");
            }

            await using var db = store.NewContext();
            await db.Database.OpenConnectionAsync();
            var connection = db.Database.GetDbConnection();
            Assert.Equal("wal", await Scalar(connection, "PRAGMA journal_mode"));
            Assert.Equal(2L, await Scalar(connection, "PRAGMA synchronous"));
            Assert.Equal(1L, await Scalar(connection, "PRAGMA foreign_keys"));
            Assert.Equal(1L, await Scalar(connection, "PRAGMA recursive_triggers"));
        }
    }

    [Fact]
    public async Task Model_NoPendingChanges()
    {
        await using var store = await LocalStore.CreateAsync();
        await using var db = store.NewContext();

        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal(["InitialLocalSchema", "LocalClockFloorOverride"], db.Database.GetAppliedMigrations().Select(m => m[(m.IndexOf('_') + 1)..]));
        Assert.Equal(
            ["__EFMigrationsHistory", "__EFMigrationsLock", "api_credentials", "audit_events", "coupons", "local_settings", "register_certificates", "registers", "transmission_log"],
            (await Names(store, "table")).Where(n => !n.StartsWith("sqlite_")).Order(StringComparer.Ordinal));
        var settings = await db.Settings.AsNoTracking().SingleAsync();
        Assert.Equal((1, null, null, null), (settings.Id, settings.TenantId, settings.BoundAt, settings.RestoredAt));
    }

    [Fact]
    public async Task ClockFloorMigration_ExistingStore_KeepsDataAndTriggers()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sef-local-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var tenant = Guid.NewGuid();
            await using (var db = new LocalDbContext(new DbContextOptionsBuilder<LocalDbContext>().UseSqlite(LocalDbContext.ConnectionString(directory)).Options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>().MigrateAsync("20261208181554_InitialLocalSchema");
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE local_settings SET \"TenantId\" = {tenant} WHERE \"Id\" = 1");
                Assert.Equal(["20261208181554_InitialLocalSchema"], await db.Database.GetAppliedMigrationsAsync());

                await db.Database.MigrateAsync();

                var settings = await db.Settings.AsNoTracking().SingleAsync();
                Assert.Equal((tenant, (DateTime?)null, (string?)null), (settings.TenantId!.Value, settings.ClockFloor, settings.ClockFloorMarks));
                var changed = await Record.ExceptionAsync(() => db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE local_settings SET \"TenantId\" = {Guid.NewGuid()} WHERE \"Id\" = 1"));
                Assert.Contains(WriteOnceFragment, changed?.Message);
            }
        }
        finally
        {
            LocalStore.ClearPool(directory);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Indexes_MatchModel_UniqueAndPartial()
    {
        await using var store = await LocalStore.CreateAsync();
        await using var db = store.NewContext();
        await db.Database.OpenConnectionAsync();
        var connection = (SqliteConnection)db.Database.GetDbConnection();

        var indexes = db.Model.GetEntityTypes().SelectMany(t => t.GetIndexes()).ToList();
        Assert.NotEmpty(indexes);
        foreach (var index in indexes)
        {
            var table = index.DeclaringEntityType.GetTableName()!;
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT \"unique\", partial FROM pragma_index_list($table) WHERE name = $name";
            command.Parameters.AddWithValue("$table", table);
            command.Parameters.AddWithValue("$name", index.GetDatabaseName());
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync(), index.GetDatabaseName());
            Assert.Equal((index.IsUnique ? 1L : 0L, index.GetFilter() is null ? 0L : 1L), (reader.GetInt64(0), reader.GetInt64(1)));
        }
        Assert.Contains(indexes, i => i.GetDatabaseName() == "IX_registers_TenantId_Branch_Pos" && i.IsUnique && i.GetFilter() == "\"IsActive\"");
        Assert.Contains(indexes, i => i.GetDatabaseName() == "IX_coupons_TenantId_IdempotencyKey" && i.IsUnique);
    }

    [Fact]
    public async Task Triggers_PresentForCouponsCertificatesAuditSettings()
    {
        await using var store = await LocalStore.CreateAsync();

        Assert.Equal(
            [
                "trg_audit_events_no_delete", "trg_audit_events_no_update", "trg_coupons_no_delete", "trg_coupons_write_once",
                "trg_local_settings_no_delete", "trg_local_settings_tenant_set_once", "trg_register_certificates_no_delete",
                "trg_register_certificates_no_update",
            ],
            await Names(store, "trigger"));
    }

    public static TheoryData<string> SignedColumnNames() => new(SignedColumns.Coupons);

    [Theory]
    [MemberData(nameof(SignedColumnNames))]
    public async Task Triggers_RefuseSignedColumnUpdate_And_Delete_WithWriteOnceMessage(string column)
    {
        await using var store = await LocalStore.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await store.AddRegisterAsync(tenant, 1, 1);
        var other = await store.AddRegisterAsync(tenant, 1, 2);
        var coupon = await store.AddCouponAsync(LocalStore.Coupon(register, CouponIds.CouponIdFor(1, 1, 1), DateTime.UtcNow));

        await using var db = store.NewContext();
        var property = db.Model.FindEntityType(typeof(SefCoupon))!.FindProperty(column)!;
        var columnName = property.GetColumnName();
        Task<string?> Read(string name) => db.Database
            .SqlQueryRaw<string>("SELECT CAST(\"" + name + "\" AS TEXT) AS \"Value\" FROM coupons WHERE \"Id\" = {0}", coupon.Id)
            .SingleOrDefaultAsync();
        var before = await Read(columnName);
        Assert.NotNull(await Read("Id"));

        Assert.Equal(1, await db.Database.ExecuteSqlRawAsync("UPDATE coupons SET \"Attempts\" = {0} WHERE \"Id\" = {1}", 3, coupon.Id));
        Assert.Equal("3", await Read("Attempts"));

        var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        object value = column == nameof(SefCoupon.RegisterId) ? other.Id
            : type == typeof(Guid) ? Guid.NewGuid()
            : type == typeof(long) ? 987654321L
            : type == typeof(int) ? 987654
            : type == typeof(DateTime) ? DateTime.UtcNow.AddYears(1)
            : "tampered";
        var refused = await Assert.ThrowsAsync<SqliteException>(() =>
            db.Database.ExecuteSqlRawAsync("UPDATE coupons SET \"" + columnName + "\" = {0} WHERE \"Id\" = {1}", value, coupon.Id));
        Assert.Contains(WriteOnceFragment, refused.Message);
        Assert.Equal(before, await Read(columnName));

        var deleted = await Assert.ThrowsAsync<SqliteException>(() =>
            db.Database.ExecuteSqlRawAsync("DELETE FROM coupons WHERE \"Id\" = {0}", coupon.Id));
        Assert.Contains(WriteOnceFragment, deleted.Message);
        Assert.NotNull(await Read("Id"));
    }

    private static async Task<string> CopyRowSql(LocalDbContext db, string table, Dictionary<string, string> overrides)
    {
        var columns = await db.Database.SqlQueryRaw<string>("SELECT name AS \"Value\" FROM pragma_table_info({0}) ORDER BY cid", table).ToListAsync();
        return "SELECT " + string.Join(", ", columns.Select(c => overrides.TryGetValue(c, out var value) ? value : "\"" + c + "\"")) + " FROM " + table;
    }

    private static Task<string?> Fingerprint(LocalDbContext db, string table, string columns) =>
        db.Database.SqlQueryRaw<string>("SELECT group_concat(" + columns + ", ';') AS \"Value\" FROM " + table).SingleOrDefaultAsync();

    private static async Task AssertRefusedUnchanged(LocalStore store, string table, string columns, Func<LocalDbContext, Task<string>> statement)
    {
        await using var db = store.NewContext();
        var before = await Fingerprint(db, table, columns);
        Assert.NotNull(before);
        var sql = await statement(db);
        var refused = await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(sql));
        Assert.Contains(WriteOnceFragment, refused.Message);
        Assert.Equal(before, await Fingerprint(db, table, columns));
    }

    private static async Task<(LocalStore Store, SefRegister Register, SefCoupon Coupon)> StoreWithCouponAsync()
    {
        var store = await LocalStore.CreateAsync();
        var register = await store.AddRegisterAsync(Guid.NewGuid(), 1, 1);
        var coupon = await store.AddCouponAsync(LocalStore.Coupon(register, CouponIds.CouponIdFor(1, 1, 1), DateTime.UtcNow));
        return (store, register, coupon);
    }

    private const string CouponColumns = "\"Id\" || '|' || \"IdempotencyKey\" || '|' || \"CouponId\" || '|' || \"Signature\"";

    [Fact]
    public async Task Replace_Coupon_SameId_RefusedWriteOnce()
    {
        var (store, _, _) = await StoreWithCouponAsync();
        await using var _store = store;
        await AssertRefusedUnchanged(store, "coupons", CouponColumns, async db =>
            "INSERT OR REPLACE INTO coupons " + await CopyRowSql(db, "coupons", new() { ["Signature"] = "'tampered'" }));
    }

    [Fact]
    public async Task Replace_Coupon_SameTenantCouponId_RefusedWriteOnce()
    {
        var (store, _, _) = await StoreWithCouponAsync();
        await using var _store = store;
        await AssertRefusedUnchanged(store, "coupons", CouponColumns, async db =>
            "REPLACE INTO coupons " + await CopyRowSql(db, "coupons", new()
            {
                ["Id"] = "'" + Guid.NewGuid().ToString().ToUpperInvariant() + "'", ["IdempotencyKey"] = "'replacement'",
                ["Signature"] = "'tampered'",
            }));
    }

    [Fact]
    public async Task Upsert_Coupon_SignedColumn_RefusedWriteOnce()
    {
        var (store, _, _) = await StoreWithCouponAsync();
        await using var _store = store;
        await AssertRefusedUnchanged(store, "coupons", CouponColumns, async db =>
            "INSERT INTO coupons " + await CopyRowSql(db, "coupons", []) + " WHERE true ON CONFLICT (\"Id\") DO UPDATE SET \"Signature\" = 'tampered'");
    }

    [Fact]
    public async Task Replace_AuditEvent_SameSequence_Refused()
    {
        await using var store = await LocalStore.CreateAsync();
        await using (var seed = store.NewContext())
        {
            seed.AuditEvents.Add(new SefAuditEvent { Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Kind = AuditKinds.RegisterCreated, At = DateTime.UtcNow, Detail = "original" });
            await seed.SaveChangesAsync();
        }
        await AssertRefusedUnchanged(store, "audit_events", "\"Id\" || '|' || \"Sequence\" || '|' || \"Detail\" || '|' || \"Hash\"", async db =>
            "INSERT OR REPLACE INTO audit_events " + await CopyRowSql(db, "audit_events", new()
            {
                ["Id"] = "'" + Guid.NewGuid().ToString().ToUpperInvariant() + "'", ["Detail"] = "'rewritten'",
            }));
    }

    [Fact]
    public async Task Replace_LocalSettings_Row1_Refused()
    {
        await using var store = await LocalStore.CreateAsync();
        var tenant = Guid.NewGuid();
        await using (var bind = store.NewContext())
        {
            (await bind.Settings.SingleAsync()).TenantId = tenant;
            await bind.SaveChangesAsync();
        }
        await AssertRefusedUnchanged(store, "local_settings", "\"Id\" || '|' || \"TenantId\"", _ =>
            Task.FromResult("INSERT OR REPLACE INTO local_settings (\"Id\", \"TenantId\") VALUES (1, '" + Guid.NewGuid().ToString().ToUpperInvariant() + "')"));
    }

    [Fact]
    public async Task Replace_RegisterCertificate_Refused()
    {
        var (store, register, _) = await StoreWithCouponAsync();
        await using var _store = store;
        await using (var seed = store.NewContext())
        {
            seed.RegisterCertificates.Add(new SefRegisterCertificate
            {
                Id = Guid.NewGuid(), TenantId = register.TenantId, RegisterId = register.Id, CertificatePem = "pem", Thumbprint = "original", ReplacedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }
        await AssertRefusedUnchanged(store, "register_certificates", "\"Id\" || '|' || \"CertificatePem\" || '|' || \"Thumbprint\"", async db =>
            "INSERT OR REPLACE INTO register_certificates " + await CopyRowSql(db, "register_certificates", new() { ["Thumbprint"] = "'tampered'" }));
    }

    [Fact]
    public async Task Triggers_RefuseCertificateAndAuditUpdateDelete_WithWriteOnceMessage()
    {
        await using var store = await LocalStore.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await store.AddRegisterAsync(tenant, 1, 1);
        await using (var seed = store.NewContext())
        {
            seed.RegisterCertificates.Add(new SefRegisterCertificate
            {
                Id = Guid.NewGuid(), TenantId = tenant, RegisterId = register.Id, CertificatePem = "pem", ReplacedAt = DateTime.UtcNow,
            });
            seed.AuditEvents.Add(new SefAuditEvent { Id = Guid.NewGuid(), TenantId = tenant, Kind = AuditKinds.RegisterCreated, At = DateTime.UtcNow });
            await seed.SaveChangesAsync();
        }

        await using var db = store.NewContext();
        string[] statements =
        [
            "UPDATE register_certificates SET \"Thumbprint\" = 'x'",
            "DELETE FROM register_certificates",
            "UPDATE audit_events SET \"Detail\" = 'rewritten'",
            "DELETE FROM audit_events",
        ];
        foreach (var sql in statements)
        {
            var refused = await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(sql));
            Assert.Contains(WriteOnceFragment, refused.Message);
        }
        Assert.Equal(1, await db.RegisterCertificates.CountAsync(c => c.Thumbprint == null));
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Detail == null));
    }

    [Fact]
    public async Task Ulong_MaxValue_RoundTrips()
    {
        await using var store = await LocalStore.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await store.AddRegisterAsync(tenant, 1, 1);
        await using (var write = store.NewContext())
        {
            var row = await write.Registers.SingleAsync(r => r.Id == register.Id);
            row.BusinessId = ulong.MaxValue;
            row.ApplicationId = ulong.MaxValue - 1;
            await write.SaveChangesAsync();
        }
        var coupon = LocalStore.Coupon(register, CouponIds.CouponIdFor(1, 1, 1), DateTime.UtcNow);
        coupon.AtkTransactionNo = ulong.MaxValue;
        await store.AddCouponAsync(coupon);

        await using var db = store.NewContext();
        var loaded = await db.Registers.AsNoTracking().SingleAsync(r => r.BusinessId == ulong.MaxValue);
        Assert.Equal((ulong.MaxValue, ulong.MaxValue - 1), (loaded.BusinessId, loaded.ApplicationId));
        Assert.Equal(ulong.MaxValue, (await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id)).AtkTransactionNo);
        Assert.Equal("text", await Scalar(db, "SELECT typeof(\"BusinessId\") FROM registers"));
    }

    [Fact]
    public async Task CouponIdRangeMax_LargeIds_Correct()
    {
        await using var store = await LocalStore.CreateAsync();
        var tenant = Guid.NewGuid();
        var low = await store.AddRegisterAsync(tenant, 1, 1);
        var high = await store.AddRegisterAsync(tenant, 999, 999);
        var mid = await store.AddRegisterAsync(tenant, 42, 7);
        var now = DateTime.UtcNow;
        long[] lowIds = [CouponIds.CouponIdFor(1, 1, 1), CouponIds.CouponIdFor(1, 1, 9_999_999_998L)];
        long[] highIds = [CouponIds.CouponIdFor(999, 999, 3), CouponIds.CouponIdFor(999, 999, CouponIds.LastSequence - 1)];
        foreach (var id in lowIds) await store.AddCouponAsync(LocalStore.Coupon(low, id, now));
        foreach (var id in highIds) await store.AddCouponAsync(LocalStore.Coupon(high, id, now));
        await store.AddCouponAsync(LocalStore.Coupon(mid, CouponIds.CouponIdFor(42, 7, 12), now));

        await using var db = store.NewContext();
        Assert.Equal(lowIds.Max(), await SefNumbering.RangeMaxAsync(db, tenant, 1, 1, CancellationToken.None));
        Assert.Equal(highIds.Max(), await SefNumbering.RangeMaxAsync(db, tenant, 999, 999, CancellationToken.None));
        Assert.Equal(CouponIds.CouponIdFor(42, 7, 12), await SefNumbering.RangeMaxAsync(db, tenant, 42, 7, CancellationToken.None));
        Assert.Null(await SefNumbering.RangeMaxAsync(db, tenant, 42, 8, CancellationToken.None));
        Assert.Equal("integer", await Scalar(db, "SELECT DISTINCT typeof(\"CouponId\") FROM coupons"));
    }

    [Fact]
    public async Task DateTimes_ReadBackAsUtc()
    {
        await using var store = await LocalStore.CreateAsync();
        await using (var meta = store.NewContext())
        {
            var dateTimes = meta.Model.GetEntityTypes().SelectMany(t => t.GetProperties())
                .Where(p => (Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType) == typeof(DateTime)).ToList();
            Assert.True(dateTimes.Count >= 15);
            Assert.All(dateTimes, p => Assert.NotNull(p.GetValueConverter()));
        }

        var tenant = Guid.NewGuid();
        var register = await store.AddRegisterAsync(tenant, 1, 1);
        var issuedAt = new DateTime(2026, 12, 8, 10, 15, 30, DateTimeKind.Utc).AddTicks(1234567);
        var coupon = LocalStore.Coupon(register, CouponIds.CouponIdFor(1, 1, 1), issuedAt);
        coupon.NextRetryAt = issuedAt.AddMinutes(5);
        coupon.SentAt = issuedAt.AddMinutes(1);
        await store.AddCouponAsync(coupon);

        await using var db = store.NewContext();
        var loaded = await db.Coupons.AsNoTracking().SingleAsync(c => c.Id == coupon.Id);
        DateTime?[] values = [loaded.IssuedAt, loaded.CreatedAt, loaded.SendBy, loaded.NextRetryAt, loaded.SentAt];
        Assert.All(values, v => Assert.Equal(DateTimeKind.Utc, v!.Value.Kind));
        Assert.Equal(issuedAt.Ticks, loaded.IssuedAt.Ticks);
        Assert.Equal(issuedAt.AddMinutes(5), loaded.NextRetryAt);
        var projected = await db.Coupons.Where(c => c.Id == coupon.Id).Select(c => c.SendBy).SingleAsync();
        Assert.Equal(DateTimeKind.Utc, projected!.Value.Kind);
        Assert.Equal(DateTimeKind.Utc, (await db.Registers.AsNoTracking().SingleAsync()).CreatedAt.Kind);
    }

    [Fact]
    public async Task AuditChain_VerifiesAfterReload_OnSqlite()
    {
        await using var store = await LocalStore.CreateAsync();
        var tenant = Guid.NewGuid();
        var at = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc).AddTicks(9876543);
        for (var n = 0; n < 5; n++)
        {
            await using var write = store.NewContext();
            write.AuditEvents.Add(new SefAuditEvent
            {
                Id = Guid.NewGuid(), TenantId = tenant, Kind = AuditKinds.RejectedQueueViewed, At = at.AddMinutes(n), Detail = $"view {n}",
            });
            await write.SaveChangesAsync();
        }

        await using var db = store.NewContext();
        var events = await db.AuditEvents.AsNoTracking().OrderBy(e => e.Sequence).ToListAsync();
        Assert.Equal([1L, 2, 3, 4, 5], events.Select(e => e.Sequence));
        Assert.All(events, e => Assert.Equal(DateTimeKind.Utc, e.At.Kind));
        Assert.All(events, e => Assert.Equal(e.Hash, AuditChain.ComputeHash(e)));
        Assert.Null(await AuditChain.VerifyAsync(db, tenant, CancellationToken.None));
    }

    [Fact]
    public async Task BeginWrite_IsImmediate_SecondWriterWaitsNotBusy()
    {
        await using var store = await LocalStore.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await store.AddRegisterAsync(tenant, 1, 1);

        await using var first = store.NewContext();
        await using var held = await first.Dialect.BeginWriteAsync(first, CancellationToken.None);

        await using (var probe = store.RawConnection(1))
        {
            var busy = await Assert.ThrowsAsync<SqliteException>(() => Scalar(probe, "UPDATE registers SET \"StoreLocation\" = 'probe'"));
            Assert.Equal(5, busy.SqliteErrorCode);
        }

        var secondStarted = new TaskCompletionSource();
        var second = Task.Run(async () =>
        {
            await using var db = store.NewContext();
            secondStarted.SetResult();
            await using var tx = await db.Dialect.BeginWriteAsync(db, CancellationToken.None);
            var location = await db.Registers.AsNoTracking().Select(r => r.StoreLocation).SingleAsync();
            var row = await db.Registers.SingleAsync();
            row.StoreLocation = "second";
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return location;
        });
        await secondStarted.Task;
        await Task.Delay(1500);
        Assert.False(second.IsCompleted);

        var mine = await first.Registers.SingleAsync(r => r.Id == register.Id);
        mine.StoreLocation = "first";
        await first.SaveChangesAsync();
        await held.CommitAsync();

        Assert.Equal("first", await second.WaitAsync(TimeSpan.FromSeconds(20)));
        await using var check = store.NewContext();
        Assert.Equal("second", await check.Registers.Select(r => r.StoreLocation).SingleAsync());
    }

    [Fact]
    public async Task BeginWrite_DisposeWithoutCommit_RollsBack_ContextReusable()
    {
        await using var store = await LocalStore.CreateAsync();
        var register = await store.AddRegisterAsync(Guid.NewGuid(), 1, 1);

        await using var db = store.NewContext();
        await using (await db.Dialect.BeginWriteAsync(db, CancellationToken.None))
        {
            var row = await db.Registers.SingleAsync(r => r.Id == register.Id);
            row.StoreLocation = "rolled back";
            await db.SaveChangesAsync();
        }
        Assert.Null(db.Database.CurrentTransaction);
        db.ChangeTracker.Clear();

        await using (var other = store.NewContext())
        {
            Assert.Equal("Prishtine", await other.Registers.Select(r => r.StoreLocation).SingleAsync());
        }

        var again = await db.Registers.SingleAsync(r => r.Id == register.Id);
        again.StoreLocation = "kept";
        await db.SaveChangesAsync();
        await using var after = store.NewContext();
        Assert.Equal("kept", await after.Registers.Select(r => r.StoreLocation).SingleAsync());
    }

    [Fact]
    public async Task NumberingAndAuditLocks_RequireOpenTransaction()
    {
        await using var store = await LocalStore.CreateAsync();
        await using var db = store.NewContext();
        var tenant = Guid.NewGuid();

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.Dialect.LockNumberingAsync(db, tenant, 1, 1, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.Dialect.LockAuditChainAsync(db, tenant, CancellationToken.None));

        await using var tx = await db.Dialect.BeginWriteAsync(db, CancellationToken.None);
        await db.Dialect.LockNumberingAsync(db, tenant, 1, 1, CancellationToken.None);
        await db.Dialect.LockAuditChainAsync(db, tenant, CancellationToken.None);
    }

    [Fact]
    public async Task ClaimDue_OldestFirst_LeaseCommittedBeforeReturn()
    {
        await using var store = await LocalStore.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await store.AddRegisterAsync(tenant, 1, 1);
        var now = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        var lease = now.AddMinutes(5);
        var ids = new Dictionary<string, Guid>();
        async Task Add(string name, DateTime issuedAt, DateTime sendBy, DateTime? next = null, CouponState state = CouponState.Pending)
        {
            var coupon = LocalStore.Coupon(register, CouponIds.CouponIdFor(1, 1, ids.Count + 1), issuedAt);
            coupon.SendBy = sendBy;
            coupon.NextRetryAt = next;
            coupon.State = state;
            ids[name] = (await store.AddCouponAsync(coupon)).Id;
        }
        await Add("youngest", now.AddHours(-1), now.AddHours(47));
        await Add("tieLater", now.AddHours(-3).AddSeconds(1), now.AddHours(45));
        await Add("oldest", now.AddHours(-5), now.AddHours(43));
        await Add("tieEarlier", now.AddHours(-3), now.AddHours(45));
        await Add("retryDue", now.AddHours(-2), now.AddHours(46), now.AddTicks(-1));
        await Add("retryLater", now.AddHours(-10), now.AddHours(38), now.AddTicks(1));
        await Add("accepted", now.AddHours(-20), now.AddHours(28), null, CouponState.Accepted);

        await using var db = store.NewContext();
        var claimed = await db.Dialect.ClaimDueAsync(db, now, lease, 3, CancellationToken.None);

        Assert.Null(db.Database.CurrentTransaction);
        Assert.Equal([ids["oldest"], ids["tieEarlier"], ids["tieLater"]], claimed.OrderBy(c => c.SendBy).ThenBy(c => c.IssuedAt).Select(c => c.Id));
        Assert.All(claimed, c => Assert.Equal(lease, c.NextRetryAt));

        await using var second = store.NewContext();
        var leased = await second.Coupons.AsNoTracking().Where(c => c.NextRetryAt == lease).Select(c => c.Id).ToListAsync();
        Assert.Equal(claimed.Select(c => c.Id).Order(), leased.Order());
        var rest = await second.Dialect.ClaimDueAsync(second, now, lease, 10, CancellationToken.None);
        Assert.Equal([ids["retryDue"], ids["youngest"]], rest.OrderBy(c => c.SendBy).ThenBy(c => c.IssuedAt).Select(c => c.Id));
    }

    [Fact]
    public async Task TryAcquire_SameKeyTwice_SecondNull_ReleasedOnDispose()
    {
        await using var store = await LocalStore.CreateAsync();
        await using var one = store.NewContext();
        await using var two = store.NewContext();
        var key = $"sef-send:{Guid.NewGuid():D}:{Guid.NewGuid():D}";

        var held = await one.Dialect.TryAcquireAsync(one, key, CancellationToken.None);
        Assert.NotNull(held);
        Assert.Null(await two.Dialect.TryAcquireAsync(two, key, CancellationToken.None));
        var other = await two.Dialect.TryAcquireAsync(two, key + ":other", CancellationToken.None);
        Assert.NotNull(other);
        await other.DisposeAsync();

        await held.DisposeAsync();
        await held.DisposeAsync();
        var again = await two.Dialect.TryAcquireAsync(two, key, CancellationToken.None);
        Assert.NotNull(again);
        Assert.Null(await one.Dialect.TryAcquireAsync(one, key, CancellationToken.None));
        await again.DisposeAsync();
    }

    [Fact]
    public async Task UniqueViolation_IdempotencyIndex_Recognised()
    {
        await using var store = await LocalStore.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await store.AddRegisterAsync(tenant, 1, 1);
        await store.AddCouponAsync(LocalStore.Coupon(register, CouponIds.CouponIdFor(1, 1, 1), DateTime.UtcNow, "same-key"));

        await using var db = store.NewContext();
        db.Coupons.Add(LocalStore.Coupon(register, CouponIds.CouponIdFor(1, 1, 2), DateTime.UtcNow, "same-key"));
        var duplicateKey = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.True(db.Dialect.IsUniqueViolation(duplicateKey, "IX_coupons_TenantId_IdempotencyKey"));
        Assert.False(db.Dialect.IsUniqueViolation(duplicateKey, "IX_coupons_TenantId_CouponId"));
        Assert.False(db.Dialect.IsUniqueViolation(duplicateKey, "IX_registers_TenantId_Branch_Pos"));

        db.ChangeTracker.Clear();
        db.Coupons.Add(LocalStore.Coupon(register, CouponIds.CouponIdFor(1, 1, 1), DateTime.UtcNow, "other-key"));
        var duplicateId = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.False(db.Dialect.IsUniqueViolation(duplicateId, "IX_coupons_TenantId_IdempotencyKey"));
        Assert.True(db.Dialect.IsUniqueViolation(duplicateId, "IX_coupons_TenantId_CouponId"));
    }

    [Fact]
    public async Task Dialect_UniqueViolation_RegisterIndex_Recognised()
    {
        await using var store = await LocalStore.CreateAsync();
        var tenant = Guid.NewGuid();
        await store.AddRegisterAsync(tenant, 3, 4);
        await store.AddRegisterAsync(tenant, 3, 4, active: false);
        await store.AddRegisterAsync(Guid.NewGuid(), 3, 4);

        await using var db = store.NewContext();
        db.Registers.Add(new SefRegister
        {
            Id = Guid.NewGuid(), TenantId = tenant, Branch = 3, Pos = 4, NuiOrFiscalNo = "1", StoreLocation = "x", CreatedAt = DateTime.UtcNow,
        });
        db.AuditEvents.Add(new SefAuditEvent { Id = Guid.NewGuid(), TenantId = tenant, Kind = AuditKinds.RegisterCreated, At = DateTime.UtcNow });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        Assert.True(db.Dialect.IsUniqueViolation(ex, "IX_registers_TenantId_Branch_Pos"));
        Assert.False(db.Dialect.IsUniqueViolation(ex, "IX_coupons_TenantId_IdempotencyKey"));
        Assert.False(db.Dialect.IsUniqueViolation(new DbUpdateException("x", new InvalidOperationException()), "IX_registers_TenantId_Branch_Pos"));
    }

    [Fact]
    public async Task TenantId_SetOnce()
    {
        await using var store = await LocalStore.CreateAsync();
        var tenant = Guid.NewGuid();

        await using (var bind = store.NewContext())
        {
            var settings = await bind.Settings.SingleAsync();
            settings.TenantId = tenant;
            settings.BoundAt = DateTime.UtcNow;
            await bind.SaveChangesAsync();
        }
        await using (var same = store.NewContext())
        {
            var settings = await same.Settings.SingleAsync();
            settings.TenantId = tenant;
            settings.RestoredAt = DateTime.UtcNow;
            await same.SaveChangesAsync();
        }

        await using var db = store.NewContext();
        string[] refusedStatements =
        [
            "UPDATE local_settings SET \"TenantId\" = '" + Guid.NewGuid().ToString().ToUpperInvariant() + "'",
            "UPDATE local_settings SET \"TenantId\" = NULL",
            "DELETE FROM local_settings",
        ];
        foreach (var sql in refusedStatements)
        {
            var refused = await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(sql));
            Assert.Contains(WriteOnceFragment, refused.Message);
        }
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("INSERT INTO local_settings (\"Id\") VALUES (2)"));

        var stored = await db.Settings.AsNoTracking().SingleAsync();
        Assert.Equal((1, tenant), (stored.Id, stored.TenantId));
        Assert.NotNull(stored.RestoredAt);
    }
}
