using Microsoft.EntityFrameworkCore;
using Sef.Cloud.Data;
using Sef.Cloud.Services;
using Sef.Core.Store;
using Sef.Fiscal.Xk.Issuing;

namespace Sef.Tests;

public class SefNumberingTests
{
    private const int Branch = 1;
    private const int Pos = 2;

    private static async Task<SefRegister> AddRegister(SefDbContext db, Guid tenantId, int branch = Branch, int pos = Pos, bool active = true)
    {
        var register = new SefRegister
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Branch = branch, Pos = pos, BusinessId = 810000001,
            NuiOrFiscalNo = "810000001", StoreLocation = "Prishtine", ApplicationId = 1, IsActive = active,
        };
        db.Registers.Add(register);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return register;
    }

    private static SefCoupon Coupon(SefRegister register, long couponId, int dailyNumber, DateTimeOffset time) => new()
    {
        Id = Guid.NewGuid(), TenantId = register.TenantId, RegisterId = register.Id, IdempotencyKey = Guid.NewGuid().ToString("N"),
        RequestHash = "hash", Kind = "Sale", CouponId = couponId, DailyNumber = dailyNumber, VerificationNo = "0123456789ABCDEF",
        IssuedAt = time.UtcDateTime, PosCouponDetails = "x", Signature = "x", QrCode = "x", State = CouponState.Pending,
    };

    private static async Task<(ulong CouponId, int DailyNumber)> IssueAsync(SefDbContext db, SefRegister register, DateTimeOffset time)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var reserved = await new SefNumbering(db).ReserveNextAsync(register.TenantId, register.Id, register.Branch, register.Pos, time, CancellationToken.None);
        db.Coupons.Add(Coupon(register, (long)reserved.CouponId, reserved.DailyNumber, time));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        db.ChangeTracker.Clear();
        return reserved;
    }

    [Fact]
    public async Task ReserveNext_FirstCoupon_StartsAtSequenceOne_AndDailyNumberResetsEachKosovoDay()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var register = await AddRegister(db, Guid.NewGuid());
        var first = (ulong)CouponIds.CouponIdFor(Branch, Pos, 1);

        var issued = new List<(ulong CouponId, int DailyNumber)>();
        foreach (var at in new[]
        {
            new DateTimeOffset(2026, 1, 15, 22, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 1, 15, 22, 50, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 1, 15, 23, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 1, 16, 0, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 7, 15, 21, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 7, 15, 21, 45, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 7, 15, 22, 15, 0, TimeSpan.Zero),
        })
        {
            issued.Add(await IssueAsync(db, register, at));
        }

        Assert.Equal(Enumerable.Range(0, 7).Select(i => first + (ulong)i), issued.Select(r => r.CouponId));
        Assert.Equal(new[] { 1, 2, 1, 2, 1, 2, 1 }, issued.Select(r => r.DailyNumber));
    }

    [Fact]
    public async Task ReserveNext_Concurrent_NeverIssuesTheSameId()
    {
        await using var database = await SefDatabase.CreateAsync();
        SefRegister register;
        await using (var setup = database.CreateContext())
        {
            register = await AddRegister(setup, Guid.NewGuid());
        }
        var time = new DateTimeOffset(2026, 10, 31, 10, 0, 0, TimeSpan.Zero);

        async Task<(ulong CouponId, int DailyNumber)> Worker()
        {
            await using var db = database.CreateContext();
            await Task.Yield();
            return await IssueAsync(db, register, time);
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Worker()));

        var first = (ulong)CouponIds.CouponIdFor(Branch, Pos, 1);
        Assert.Equal(Enumerable.Range(0, 8).Select(i => first + (ulong)i), results.Select(r => r.CouponId).OrderBy(id => id));
        Assert.Equal(Enumerable.Range(1, 8), results.Select(r => r.DailyNumber).OrderBy(n => n));
    }

    [Fact]
    public async Task ReserveNext_TwoRegistersSharingABranchAndPos_NeverShareACouponId_Neni26_8()
    {
        await using var database = await SefDatabase.CreateAsync();
        var tenantId = Guid.NewGuid();
        SefRegister old, replacement;
        await using (var setup = database.CreateContext())
        {
            old = await AddRegister(setup, tenantId, active: false);
            replacement = await AddRegister(setup, tenantId);
        }
        var time = new DateTimeOffset(2026, 10, 31, 10, 0, 0, TimeSpan.Zero);

        async Task<(ulong CouponId, int DailyNumber)> Worker(SefRegister register)
        {
            await using var db = database.CreateContext();
            await Task.Yield();
            return await IssueAsync(db, register, time);
        }

        var rounds = Enumerable.Range(0, 10).Select(async _ => await Task.WhenAll(Worker(old), Worker(replacement)));
        var ids = (await Task.WhenAll(rounds)).SelectMany(pair => pair).Select(r => r.CouponId).ToList();

        var first = (ulong)CouponIds.CouponIdFor(Branch, Pos, 1);
        Assert.Equal(Enumerable.Range(0, 20).Select(i => first + (ulong)i), ids.OrderBy(id => id));
    }

    [Fact]
    public async Task ReserveNext_IsScopedPerTenant()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var a = await AddRegister(db, Guid.NewGuid());
        var b = await AddRegister(db, Guid.NewGuid());
        var time = new DateTimeOffset(2026, 10, 31, 10, 0, 0, TimeSpan.Zero);
        var first = (ulong)CouponIds.CouponIdFor(Branch, Pos, 1);

        var a1 = await IssueAsync(db, a, time);
        var a2 = await IssueAsync(db, a, time);
        var b1 = await IssueAsync(db, b, time);

        Assert.Equal((first, 1), a1);
        Assert.Equal((first + 1, 2), a2);
        Assert.Equal((first, 1), b1);
    }

    [Fact]
    public async Task ReserveNext_PastTheLastSequence_IsRefused_Neni26_8()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var register = await AddRegister(db, Guid.NewGuid());
        var time = new DateTimeOffset(2026, 10, 31, 10, 0, 0, TimeSpan.Zero);
        db.Coupons.Add(Coupon(register, CouponIds.CouponIdFor(Branch, Pos, 9_999_999_999L), 1, time));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await using var tx = await db.Database.BeginTransactionAsync();
        await Assert.ThrowsAsync<FiscalCouponIdRangeExhaustedException>(() => new SefNumbering(db)
            .ReserveNextAsync(register.TenantId, register.Id, Branch, Pos, time, CancellationToken.None));
    }

    [Fact]
    public async Task ReserveNext_WithoutATransaction_Throws()
    {
        await using var database = await SefDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var register = await AddRegister(db, Guid.NewGuid());

        await Assert.ThrowsAsync<InvalidOperationException>(() => new SefNumbering(db)
            .ReserveNextAsync(register.TenantId, register.Id, Branch, Pos, DateTimeOffset.UtcNow, CancellationToken.None));
    }
}
