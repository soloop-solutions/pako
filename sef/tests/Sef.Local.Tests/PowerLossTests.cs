using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sef.Core.Store;

namespace Sef.Local.Tests;

[Collection("Process")]
[Trait("Category", "Process")]
public class PowerLossTests
{
    private const int Clients = 4;
    private const int PerClient = 12;

    private static void CopyCrashImage(string from, string to, bool withWal)
    {
        Directory.CreateDirectory(to);
        using var gate = new SqliteConnection($"Data Source={Path.Combine(from, "sef.db")};Default Timeout=30;Pooling=False");
        gate.Open();
        using (var begin = gate.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE";
            begin.ExecuteNonQuery();
        }
        try
        {
            foreach (var name in withWal ? new[] { "sef.db", "sef.db-wal" } : new[] { "sef.db" })
            {
                var source = Path.Combine(from, name);
                if (!File.Exists(source)) continue;
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var output = File.Create(Path.Combine(to, name));
                input.CopyTo(output);
            }
        }
        finally
        {
            using var rollback = gate.CreateCommand();
            rollback.CommandText = "ROLLBACK";
            rollback.ExecuteNonQuery();
        }
    }

    private static async Task<List<SefCoupon>> IssueLoopAsync(LocalHost host, Guid[] registers, int snapshotAfter, Action snapshot)
    {
        var issued = 0;
        var taken = 0;
        var clients = Enumerable.Range(0, Clients).Select(client => Task.Run(async () =>
        {
            for (var n = 0; n < PerClient; n++)
            {
                await ClockGuardTests.Issued(host, registers[client % registers.Length], $"power-{client}-{n}");
                if (Interlocked.Increment(ref issued) >= snapshotAfter && Interlocked.Exchange(ref taken, 1) == 0) snapshot();
            }
        })).ToList();
        await Task.WhenAll(clients);
        Assert.Equal(1, taken);
        return await host.WithStoreAsync(db => db.Coupons.AsNoTracking().ToListAsync());
    }

    private static async Task<List<SefCoupon>> OpenAndCheckAsync(LocalStore store)
    {
        using (var raw = store.RawConnection(30))
        using (var check = raw.CreateCommand())
        {
            check.CommandText = "PRAGMA integrity_check";
            Assert.Equal("ok", (string?)check.ExecuteScalar());
        }
        await using var db = store.NewContext();
        return await db.Coupons.AsNoTracking().ToListAsync();
    }

    private static void AssertContiguousAndSigned(IEnumerable<SefCoupon> coupons)
    {
        foreach (var register in coupons.GroupBy(c => c.RegisterId))
        {
            var ids = register.Select(c => c.CouponId).Order().ToList();
            Assert.Equal(Enumerable.Range(0, ids.Count).Select(i => ids[0] + i), ids);
            var daily = register.Select(c => c.DailyNumber).Order().ToList();
            Assert.Equal(Enumerable.Range(1, daily.Count), daily);
        }
        Assert.All(coupons, c => Assert.False(string.IsNullOrEmpty(c.Signature)));
        Assert.All(coupons, c => Assert.False(string.IsNullOrEmpty(c.VerificationNo)));
    }

    private static void AssertPrefixOfLive(IReadOnlyCollection<SefCoupon> copy, IReadOnlyCollection<SefCoupon> live)
    {
        var byId = live.ToDictionary(c => c.Id);
        Assert.All(copy, c => Assert.Equal((byId[c.Id].CouponId, byId[c.Id].Signature, byId[c.Id].PosCouponDetails), (c.CouponId, c.Signature, c.PosCouponDetails)));
        foreach (var register in live.GroupBy(c => c.RegisterId))
        {
            var kept = copy.Where(c => c.RegisterId == register.Key).Select(c => c.CouponId).ToHashSet();
            var expected = register.Select(c => c.CouponId).Order().Take(kept.Count).ToHashSet();
            Assert.Equal(expected, kept);
        }
    }

    [Fact]
    public async Task Issue_WhileAnotherConnectionHoldsTheWriteLock_WaitsAndSucceeds()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        using var gate = new SqliteConnection($"Data Source={Path.Combine(host.Directory, "sef.db")};Pooling=False");
        gate.Open();
        using (var begin = gate.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE";
            begin.ExecuteNonQuery();
        }
        var issue = ClockGuardTests.Post(host, register, "held-lock");
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(issue.IsCompleted);
        using (var rollback = gate.CreateCommand())
        {
            rollback.CommandText = "ROLLBACK";
            rollback.ExecuteNonQuery();
        }
        using var response = await issue;
        Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task WalCrashImage_DuringIssueLoop_ReopensIntegrityOk_NoGap()
    {
        var image = LocalHost.NewDirectory();
        try
        {
            List<SefCoupon> live;
            Guid[] registers;
            Guid tenant;
            await using (var host = await LocalHost.StartAsync())
            {
                tenant = host.TenantId;
                registers = [await host.OnboardedRegisterAsync(1, 1), await host.OnboardedRegisterAsync(1, 2)];
                live = await IssueLoopAsync(host, registers, 20, () => CopyCrashImage(host.Directory, image, withWal: true));
            }
            Assert.Equal(Clients * PerClient, live.Count);

            var copy = await OpenAndCheckAsync(LocalStore.Open(image));
            LocalStore.ClearPool(image);
            Assert.InRange(copy.Count, 20, live.Count);
            AssertContiguousAndSigned(copy);
            AssertPrefixOfLive(copy, live);

            await using var reopened = await LocalHost.StartAsync(directory: image, tenantId: tenant);
            var next = await ClockGuardTests.Issued(reopened, registers[0], "after-power-loss");
            var kept = copy.Where(c => c.RegisterId == registers[0]).ToList();
            var expected = kept.Count > 0 ? kept.Max(c => c.CouponId) + 1 : live.Where(c => c.RegisterId == registers[0]).Min(c => c.CouponId);
            Assert.Equal(expected, next.CouponId);
        }
        finally
        {
            LocalStore.ClearPool(image);
            if (Directory.Exists(image)) Directory.Delete(image, true);
        }
    }

    [Fact]
    public async Task WalLost_DbOnly_ReopensAtEarlierConsistentPoint()
    {
        var image = LocalHost.NewDirectory();
        try
        {
            List<SefCoupon> live;
            var checkpointed = 0;
            await using (var host = await LocalHost.StartAsync())
            {
                var registers = new[] { await host.OnboardedRegisterAsync(1, 1), await host.OnboardedRegisterAsync(1, 2) };
                live = await IssueLoopAsync(host, registers, 24, () =>
                {
                    using (var raw = new SqliteConnection($"Data Source={Path.Combine(host.Directory, "sef.db")};Default Timeout=30;Pooling=False"))
                    {
                        raw.Open();
                        using var checkpoint = raw.CreateCommand();
                        checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                        checkpoint.ExecuteNonQuery();
                        using var count = raw.CreateCommand();
                        count.CommandText = "SELECT count(*) FROM coupons";
                        checkpointed = Convert.ToInt32(count.ExecuteScalar());
                    }
                });
                CopyCrashImage(host.Directory, image, withWal: false);
            }
            Assert.Equal(Clients * PerClient, live.Count);

            var copy = await OpenAndCheckAsync(LocalStore.Open(image));
            LocalStore.ClearPool(image);

            Assert.InRange(checkpointed, 24, live.Count);
            Assert.InRange(copy.Count, checkpointed, live.Count);
            AssertContiguousAndSigned(copy);
            AssertPrefixOfLive(copy, live);
        }
        finally
        {
            LocalStore.ClearPool(image);
            if (Directory.Exists(image)) Directory.Delete(image, true);
        }
    }
}
