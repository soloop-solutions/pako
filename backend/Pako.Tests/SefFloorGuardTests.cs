using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pako.Api.Contracts;
using Pako.Api.Services;
using Pako.Api.Services.Fiscal;
using Pako.Domain.Pos;
using Sef.Contracts;
using SefRegisterResponse = Sef.Contracts.RegisterResponse;

namespace Pako.Tests;

public partial class PosTests
{
    private static async Task SetSefFloorAsync(Co c, long? floor, Guid? sefRegisterId = null)
    {
        var entity = await c.Db.PosRegisters.SingleAsync();
        entity.SefCouponIdFloor = floor;
        if (sefRegisterId is { } id) entity.SefRegisterId = id;
        await c.Db.SaveChangesAsync();
        c.Db.ChangeTracker.Clear();
    }

    private static async Task AddLocalCouponAsync(Co c, Guid registerId, Guid sessionId, long couponId)
    {
        await AddFiscalDocumentAsync(c, registerId, sessionId, couponId, 1, TillNow.AddMinutes(-5), FiscalDocumentType.Sale);
        await c.Db.FiscalDocuments.Where(d => d.CouponId == couponId).ExecuteUpdateAsync(s => s.SetProperty(d => d.AtkStatus, AtkStatus.Pending));
    }

    private static async Task AssertFloorStaleAsync(Co c, FakeSef fake, ActionResult<PosOrderResponse> result, int ordersBefore)
    {
        var error = Assert.IsAssignableFrom<ObjectResult>(result.Result);
        Assert.Equal((409, (object?)Text("PosSefFloorStale")), (error.StatusCode, error.Value));
        Assert.Empty(fake.Issued);
        Assert.DoesNotContain(fake.Paths, p => p.StartsWith("POST", StringComparison.Ordinal));
        Assert.Equal(ordersBefore, await c.Db.PosOrders.AsNoTracking().CountAsync());
        Assert.DoesNotContain(await c.Db.FiscalDocuments.AsNoTracking().ToListAsync(), d => d.AtkStatus == AtkStatus.SefManaged);
    }

    [Fact]
    public async Task Remote_Sale_AfterLocalIssueAboveFloor_RefusedBeforeSefCall()
    {
        var (c, register, session) = await RemoteRegisterAsync();
        await SetSefFloorAsync(c, PosService.CouponIdFor(1, 1, 5));
        await AddLocalCouponAsync(c, register.Id, session.Id, PosService.CouponIdFor(1, 1, 6));
        var fake = new FakeSef();

        var result = await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.NewGuid()));

        await AssertFloorStaleAsync(c, fake, result, 1);
    }

    [Fact]
    public async Task Remote_Sale_FloorUnknown_Refused()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        await SetSefFloorAsync(c, null);
        var fake = new FakeSef();

        var result = await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.NewGuid()));

        await AssertFloorStaleAsync(c, fake, result, 0);
    }

    [Fact]
    public async Task Remote_Sale_AfterReseed_Allowed()
    {
        var (c, register, session) = await RemoteRegisterAsync();
        var registers = new FakeSefRegisters();
        var held = PosService.CouponIdFor(1, 1, 5);
        var local = PosService.CouponIdFor(1, 1, 6);
        registers.Existing.Add(new SefRegisterResponse(registers.SefId, 1, 1, null, null, true, true, null, null, held, 0, null));
        await SetSefFloorAsync(c, held, registers.SefId);
        var entity = await c.Db.PosRegisters.SingleAsync();
        entity.FiscalizationNumber = "FN-1";
        await c.Db.SaveChangesAsync();
        c.Db.ChangeTracker.Clear();
        await AddLocalCouponAsync(c, register.Id, session.Id, local);
        var fake = new FakeSef();
        await AssertFloorStaleAsync(c, fake,
            await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.NewGuid())), 1);

        var verified = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), new AtkOptions { ApplicationId = 77 }, RemoteMode,
            SefOver(c, registers));
        Assert.IsType<OkObjectResult>(verified.Result);
        Assert.Equal(local, (await ReloadRegisterAsync(c)).SefCouponIdFloor);

        var first = await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.NewGuid()));
        var second = await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.NewGuid()));
        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(first.Result).StatusCode);
        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(second.Result).StatusCode);
        Assert.Equal(2, fake.Issued.Count);
    }

    [Fact]
    public async Task Remote_Sale_SyncedSefCouponAboveFloor_NotCountedAsLocal()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var fake = new FakeSef();
        var first = await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.NewGuid()));
        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(first.Result).StatusCode);
        c.Db.ChangeTracker.Clear();
        await c.Db.FiscalDocuments.ExecuteUpdateAsync(s => s.SetProperty(d => d.AtkStatus, AtkStatus.Accepted));

        var second = await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.NewGuid()));

        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(second.Result).StatusCode);
    }

    [Fact]
    public async Task Remote_Sale_SefCouponIdTakenByPako_Conflict_NotCouponIdTaken()
    {
        var (c, register, session) = await RemoteRegisterAsync();
        var taken = PosService.CouponIdFor(1, 1, 1);
        await SetSefFloorAsync(c, taken);
        await AddLocalCouponAsync(c, register.Id, session.Id, taken);
        var logger = new ListLogger<Pako.Api.Controllers.PosController>();

        var result = await OrderingController(c, Remote(c, new FakeSef()), logger, TillNow).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.NewGuid()));

        var error = Assert.IsAssignableFrom<ObjectResult>(result.Result);
        Assert.Equal((409, (object?)Text("PosSefCouponIdCollision")), (error.StatusCode, error.Value));
        var logged = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("SefCouponIdCollision", StringComparison.Ordinal));
        Assert.Contains(taken.ToString(System.Globalization.CultureInfo.InvariantCulture), logged.Message);
        Assert.Single(await c.Db.FiscalDocuments.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Remote_Link_StoresSeededFloor()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var session = await OpenAsync(c, register.Id);
        await AddFiscalDocumentAsync(c, register.Id, session.Id, PosService.CouponIdFor(1, 1, 9), 4, DateTime.UtcNow, FiscalDocumentType.Sale);

        var result = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), new AtkOptions { ApplicationId = 77 }, RemoteMode,
            SefOver(c, new FakeSefRegisters()));

        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(PosService.CouponIdFor(1, 1, 9), (await ReloadRegisterAsync(c)).SefCouponIdFloor);
    }

    [Fact]
    public async Task Remote_Link_NoDocuments_StoresZeroFloor()
    {
        var (c, register) = await UnlinkedRegisterAsync();

        var result = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), new AtkOptions { ApplicationId = 77 }, RemoteMode,
            SefOver(c, new FakeSefRegisters()));

        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(0L, (await ReloadRegisterAsync(c)).SefCouponIdFloor);
    }

    [Fact]
    public async Task Relink_SefFloorAlreadyHigher_StoresSefFloor()
    {
        var (c, register, fake) = await LinkedAfterRollbackAsync(PosService.CouponIdFor(1, 1, 30));

        var result = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), new AtkOptions { ApplicationId = 77 }, RemoteMode, SefOver(c, fake));

        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(PosService.CouponIdFor(1, 1, 30), (await ReloadRegisterAsync(c)).SefCouponIdFloor);
    }

    [Fact]
    public async Task Relink_SefAlreadyAhead_StillSucceeds()
    {
        var (c, register, fake) = await LinkedAfterRollbackAsync(PosService.CouponIdFor(1, 1, 5));
        fake.ProblemOn = "/numbering-floor";
        fake.Problem = new ProblemResponse(ProblemCodes.NumberingFloorBelowRange, "below issued");
        fake.ProblemStatus = HttpStatusCode.Conflict;

        var result = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), new AtkOptions { ApplicationId = 77 }, RemoteMode, SefOver(c, fake));

        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(["GET /v1/registers", $"PUT /v1/registers/{fake.SefId}/numbering-floor", $"POST /v1/registers/{fake.SefId}/verify"], fake.Paths);
        Assert.Equal(PosService.CouponIdFor(1, 1, 20), (await ReloadRegisterAsync(c)).SefCouponIdFloor);
    }

    [Fact]
    public async Task Relink_OtherRefusal_StillSurfaces502()
    {
        var (c, register, fake) = await LinkedAfterRollbackAsync(PosService.CouponIdFor(1, 1, 5));
        fake.ProblemOn = "/numbering-floor";
        fake.Problem = new ProblemResponse(ProblemCodes.Validation, "cannot be lowered");
        fake.ProblemStatus = HttpStatusCode.Conflict;

        var result = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), new AtkOptions { ApplicationId = 77 }, RemoteMode, SefOver(c, fake));

        var error = Assert.IsAssignableFrom<ObjectResult>(result.Result);
        Assert.Equal((502, (object?)Text("PosSefRefused")), (error.StatusCode, error.Value));
        Assert.Null((await ReloadRegisterAsync(c)).SefCouponIdFloor);
    }

    [Fact]
    public void SefFloor_Messages_InBothLanguages()
    {
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            foreach (var key in new[] { "PosSefFloorStale", "PosSefCouponIdCollision" })
            {
                System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en");
                var en = Text(key);
                System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("sq");
                Assert.NotEqual(key, en);
                Assert.NotEqual(key, Text(key));
                Assert.NotEqual(en, Text(key));
            }
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = previous;
        }
    }
}
