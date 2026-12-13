using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Api.Services;
using Pako.Api.Services.Fiscal;
using Pako.Domain.Pos;
using Pako.Infrastructure;
using Sef.Fiscal.Xk.Issuing;

namespace Pako.Tests;

public partial class PosTests
{
    private sealed record Till(Guid CompanyId, Guid RegisterId, Guid StoreId, Guid SessionId, int Branch, int Pos);

    private async Task<(Co C, Till Till)> TillAsync()
    {
        var c = await SeedAsync();
        var (store, register) = await SetupAsync(c);
        var session = await OpenAsync(c, register.Id);
        var pos = await c.Db.PosRegisters.AsNoTracking().Where(r => r.Id == register.Id).Select(r => r.FiscalPosNumber).SingleAsync();
        return (c, new Till(c.Id, register.Id, store.Id, session.Id, store.FiscalBranchNumber, pos));
    }

    private static async Task<(ulong CouponId, int DailyNumber)> IssueAsync(PakoDbContext db, Till till, DateTimeOffset time)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var reserved = await new EfFiscalNumbering(db).ReserveNextAsync(till.CompanyId, till.RegisterId, till.Branch, till.Pos, time, CancellationToken.None);
        var order = new PosOrder
        {
            Id = Guid.NewGuid(), CompanyId = till.CompanyId, ClientUuid = Guid.NewGuid(), SessionId = till.SessionId, RegisterId = till.RegisterId,
            StoreId = till.StoreId, Number = $"K1-{reserved.CouponId}", OrderedAt = time.UtcDateTime, OperatorName = "Arta",
        };
        db.PosOrders.Add(order);
        db.FiscalDocuments.Add(new FiscalDocument
        {
            Id = Guid.NewGuid(), CompanyId = till.CompanyId, RegisterId = till.RegisterId, OrderId = order.Id, Type = FiscalDocumentType.Training,
            CouponId = (long)reserved.CouponId, DailyNumber = reserved.DailyNumber, VerificationNo = "0123456789ABCDEF", IssuedAt = time.UtcDateTime,
            PosCouponDetails = "x", Signature = "x", QrCode = "x", AtkStatus = AtkStatus.NotSent,
        });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        db.ChangeTracker.Clear();
        return reserved;
    }

    [Fact]
    public async Task ReserveNext_TwoConcurrentTransactionsOnOneRegister_NeverShareAnIdOrDailyNumber_Neni26_8()
    {
        var (c, till) = await TillAsync();
        var time = new DateTimeOffset(2026, 10, 31, 10, 0, 0, TimeSpan.Zero);

        async Task<(ulong CouponId, int DailyNumber)> Worker()
        {
            await using var db = PostgresTestDatabase.CreateAdditionalContext(c.Db);
            await Task.Yield();
            return await IssueAsync(db, till, time);
        }

        var rounds = Enumerable.Range(0, 20).Select(async _ => await Task.WhenAll(Worker(), Worker()));
        var results = (await Task.WhenAll(rounds)).SelectMany(pair => pair).ToList();

        var first = (ulong)PosService.CouponIdFor(till.Branch, till.Pos, 1);
        Assert.Equal(Enumerable.Range(0, 40).Select(i => first + (ulong)i), results.Select(r => r.CouponId).OrderBy(id => id));
        Assert.Equal(Enumerable.Range(1, 40), results.Select(r => r.DailyNumber).OrderBy(n => n));
    }

    [Fact]
    public async Task ReserveNext_TwoRegistersSharingABranchAndPos_NeverShareACouponId_Neni26_8()
    {
        var (c, till) = await TillAsync();
        var store = await c.Db.PosStores.AsNoTracking().SingleAsync(s => s.Id == till.StoreId);
        var cash = c.Account("100100");
        var old = (RegisterResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).CreateRegister(c.Id,
            new SaveRegisterRequest(store.Id, "K2", "Arka 2", RegisterProfile.Retail, FiscalMode.Training, 2, cash))).Result).Value!;
        Assert.IsType<OkObjectResult>((await Pos(c).UpdateRegister(c.Id, old.Id,
            new SaveRegisterRequest(store.Id, "K2", "Arka 2", RegisterProfile.Retail, FiscalMode.Training, 3, cash))).Result);
        var replacement = (RegisterResponse)Assert.IsAssignableFrom<ObjectResult>((await Pos(c).CreateRegister(c.Id,
            new SaveRegisterRequest(store.Id, "K3", "Arka 3", RegisterProfile.Retail, FiscalMode.Training, 2, cash))).Result).Value!;
        var range = till with { Pos = 2 };
        var time = new DateTimeOffset(2026, 10, 31, 10, 0, 0, TimeSpan.Zero);

        async Task<(ulong CouponId, int DailyNumber)> Worker(Guid registerId)
        {
            await using var db = PostgresTestDatabase.CreateAdditionalContext(c.Db);
            await Task.Yield();
            return await IssueAsync(db, range with { RegisterId = registerId }, time);
        }

        var rounds = Enumerable.Range(0, 20).Select(async _ => await Task.WhenAll(Worker(old.Id), Worker(replacement.Id)));
        var ids = (await Task.WhenAll(rounds)).SelectMany(pair => pair).Select(r => r.CouponId).ToList();

        var first = (ulong)PosService.CouponIdFor(range.Branch, range.Pos, 1);
        Assert.Equal(Enumerable.Range(0, 40).Select(i => first + (ulong)i), ids.OrderBy(id => id));
    }

    [Fact]
    public async Task ReserveNext_FirstCoupon_StartsAtSequenceOne_AndDailyNumberResetsEachKosovoDay()
    {
        var (c, till) = await TillAsync();
        var first = (ulong)PosService.CouponIdFor(till.Branch, till.Pos, 1);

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
            issued.Add(await IssueAsync(c.Db, till, at));
        }

        Assert.Equal(Enumerable.Range(0, 7).Select(i => first + (ulong)i), issued.Select(r => r.CouponId));
        Assert.Equal(new[] { 1, 2, 1, 2, 1, 2, 1 }, issued.Select(r => r.DailyNumber));
    }

    [Fact]
    public async Task ReserveNext_PastTheLastSequence_IsRefused_Neni26_8()
    {
        var (c, till) = await TillAsync();
        var time = new DateTimeOffset(2026, 10, 31, 10, 0, 0, TimeSpan.Zero);
        var order = new PosOrder
        {
            Id = Guid.NewGuid(), CompanyId = till.CompanyId, ClientUuid = Guid.NewGuid(), SessionId = till.SessionId, RegisterId = till.RegisterId,
            StoreId = till.StoreId, Number = "K1-LAST", OrderedAt = time.UtcDateTime, OperatorName = "Arta",
        };
        c.Db.PosOrders.Add(order);
        c.Db.FiscalDocuments.Add(new FiscalDocument
        {
            Id = Guid.NewGuid(), CompanyId = till.CompanyId, RegisterId = till.RegisterId, OrderId = order.Id, Type = FiscalDocumentType.Training,
            CouponId = PosService.CouponIdFor(till.Branch, till.Pos, 9_999_999_999L), DailyNumber = 1, VerificationNo = "0123456789ABCDEF",
            IssuedAt = time.UtcDateTime, PosCouponDetails = "x", Signature = "x", QrCode = "x", AtkStatus = AtkStatus.NotSent,
        });
        await c.Db.SaveChangesAsync();
        c.Db.ChangeTracker.Clear();

        await using var tx = await c.Db.Database.BeginTransactionAsync();
        await Assert.ThrowsAsync<FiscalCouponIdRangeExhaustedException>(() => new EfFiscalNumbering(c.Db)
            .ReserveNextAsync(till.CompanyId, till.RegisterId, till.Branch, till.Pos, time, CancellationToken.None));
    }

    [Fact]
    public async Task ReserveNext_WithoutATransaction_Throws()
    {
        var (c, till) = await TillAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => new EfFiscalNumbering(c.Db)
            .ReserveNextAsync(till.CompanyId, till.RegisterId, till.Branch, till.Pos, DateTimeOffset.UtcNow, CancellationToken.None));
    }
}
