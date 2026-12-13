using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sef.Client;
using Sef.Core;
using Sef.Core.Atk;
using Sef.Core.Issuing;
using Sef.Contracts;
using Sef.Core.Store;
using Sef.Fiscal.Xk.Issuing;
using CouponState = Sef.Core.Store.CouponState;

namespace Sef.Tests;

public class NumberingFloorTests
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private static readonly DateOnly Today = DateOnly.FromDateTime(KosovoTime.LocalTime(DateTime.UtcNow));
    private static readonly long First = CouponIds.CouponIdFor(1, 1, 1);
    private static readonly long Last = CouponIds.CouponIdFor(1, 1, CouponIds.LastSequence);

    private static async Task<SefRegister> FloorAsync(SefApi api, SefRegister register, long couponIdFloor, int dailyFloor = 0, DateOnly? date = null)
    {
        await using var db = api.Database.CreateContext();
        var row = await db.Registers.SingleAsync(r => r.Id == register.Id);
        row.CouponIdFloor = couponIdFloor;
        row.DailyNumberFloor = dailyFloor;
        row.DailyNumberFloorDate = date;
        await db.SaveChangesAsync();
        return row;
    }

    private static async Task<(ulong CouponId, int DailyNumber)> ReserveAsync(SefApi api, SefRegister register, DateTimeOffset time)
    {
        await using var db = api.Database.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var reserved = await new SefNumbering(db).ReserveNextAsync(register.TenantId, register.Id, register.Branch, register.Pos, time, CancellationToken.None);
        await tx.CommitAsync();
        return reserved;
    }

    private static Task<HttpResponseMessage> PutFloor(HttpClient client, Guid registerId, NumberingFloorRequest request) =>
        client.PutAsJsonAsync($"/v1/registers/{registerId}/numbering-floor", request, Json);

    private static async Task<ProblemResponse> Problem(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ProblemResponse>(Json))!;
    }

    private static async Task<SefRegister> Row(SefApi api, Guid id)
    {
        await using var db = api.Database.CreateContext();
        return await db.Registers.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    [Fact]
    public async Task Reserve_StartsAboveFloor()
    {
        await using var api = await SefApi.CreateAsync();
        var register = await FloorAsync(api, await api.AddRegisterAsync(Guid.NewGuid()), First + 41);

        var reserved = await ReserveAsync(api, register, DateTimeOffset.UtcNow);
        await api.AddCouponAsync(register, DateTime.UtcNow, null, couponId: (long)reserved.CouponId);
        var next = await ReserveAsync(api, register, DateTimeOffset.UtcNow);

        Assert.Equal((ulong)(First + 42), reserved.CouponId);
        Assert.Equal((ulong)(First + 43), next.CouponId);
    }

    [Fact]
    public async Task Reserve_FloorBelowRangeMax_RangeMaxWins()
    {
        await using var api = await SefApi.CreateAsync();
        var register = await api.AddRegisterAsync(Guid.NewGuid());
        await api.AddCouponAsync(register, DateTime.UtcNow, null, couponId: First + 99);
        await FloorAsync(api, register, First + 10);

        Assert.Equal((ulong)(First + 100), (await ReserveAsync(api, register, DateTimeOffset.UtcNow)).CouponId);
    }

    [Fact]
    public async Task Reserve_DailyFloorOnlyForThatDay()
    {
        await using var api = await SefApi.CreateAsync();
        var day = new DateOnly(2026, 12, 8);
        var register = await FloorAsync(api, await api.AddRegisterAsync(Guid.NewGuid()), 0, 17, day);
        var noonThatDay = new DateTimeOffset(2026, 12, 8, 11, 0, 0, TimeSpan.Zero);
        var lateEveningThatDay = new DateTimeOffset(2026, 12, 8, 22, 30, 0, TimeSpan.Zero);
        var utcSameDayKosovoNextDay = new DateTimeOffset(2026, 12, 8, 23, 30, 0, TimeSpan.Zero);
        var nextDay = new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);
        var dayBefore = new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

        Assert.Equal(18, (await ReserveAsync(api, register, noonThatDay)).DailyNumber);
        Assert.Equal(18, (await ReserveAsync(api, register, lateEveningThatDay)).DailyNumber);
        Assert.Equal(1, (await ReserveAsync(api, register, utcSameDayKosovoNextDay)).DailyNumber);
        Assert.Equal(1, (await ReserveAsync(api, register, nextDay)).DailyNumber);
        Assert.Equal(1, (await ReserveAsync(api, register, dayBefore)).DailyNumber);
    }

    [Fact]
    public async Task Reserve_DailyFloorToday_ContinuesFromHighestIssued()
    {
        await using var api = await SefApi.CreateAsync();
        var register = await FloorAsync(api, await api.AddRegisterAsync(Guid.NewGuid()), First + 16, 17, Today);

        var first = await ReserveAsync(api, register, DateTimeOffset.UtcNow);
        await api.AddCouponAsync(register, DateTime.UtcNow, null, couponId: (long)first.CouponId, dailyNumber: first.DailyNumber);
        var second = await ReserveAsync(api, register, DateTimeOffset.UtcNow);
        await api.AddCouponAsync(register, DateTime.UtcNow, null, couponId: (long)second.CouponId, dailyNumber: second.DailyNumber);
        var third = await ReserveAsync(api, register, DateTimeOffset.UtcNow);

        Assert.Equal((18, 19, 20), (first.DailyNumber, second.DailyNumber, third.DailyNumber));
    }

    [Fact]
    public async Task Reserve_FloorAtRangeEnd_Exhausted()
    {
        await using var api = await SefApi.CreateAsync();
        var register = await FloorAsync(api, await api.AddRegisterAsync(Guid.NewGuid()), Last);

        await Assert.ThrowsAsync<FiscalCouponIdRangeExhaustedException>(() => ReserveAsync(api, register, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Floor_Set_AppliedToNextReservation()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);

        var response = await PutFloor(api.ClientFor(tenant), register.Id, new NumberingFloorRequest(First + 500, 9, Today));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<RegisterResponse>(Json))!;
        Assert.Equal(((long?)(First + 500), (int?)9, (DateOnly?)Today), (body.CouponIdFloor, body.DailyNumberFloor, body.DailyNumberFloorDate));
        var row = await Row(api, register.Id);
        Assert.Equal((First + 500, 9, (DateOnly?)Today), (row.CouponIdFloor, row.DailyNumberFloor, row.DailyNumberFloorDate));
        var reserved = await ReserveAsync(api, row, DateTimeOffset.UtcNow);
        Assert.Equal(((ulong)(First + 501), 10), reserved);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(1L)]
    [InlineData(10_000_000_000_000L)]
    [InlineData(10_000_000_000_000L + 2 * 10_000_000_000L + 1)]
    public async Task Floor_OutsideRange_409(long floor)
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);

        var response = await PutFloor(api.ClientFor(tenant), register.Id, new NumberingFloorRequest(floor, 0, Today));

        Assert.Equal(ProblemCodes.Validation, (await Problem(response, HttpStatusCode.Conflict)).Code);
        Assert.Equal(0, (await Row(api, register.Id)).CouponIdFloor);
    }

    [Fact]
    public async Task Floor_NegativeDailyNumber_409()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);

        var response = await PutFloor(api.ClientFor(tenant), register.Id, new NumberingFloorRequest(First, -1, Today));

        Assert.Equal(ProblemCodes.Validation, (await Problem(response, HttpStatusCode.Conflict)).Code);
    }

    [Fact]
    public async Task Floor_Lowered_409()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = api.ClientFor(tenant);
        Assert.Equal(HttpStatusCode.OK, (await PutFloor(client, register.Id, new NumberingFloorRequest(First + 50, 5, Today))).StatusCode);

        var lower = await PutFloor(client, register.Id, new NumberingFloorRequest(First + 49, 5, Today));
        var earlierDay = await PutFloor(client, register.Id, new NumberingFloorRequest(First + 60, 9, Today.AddDays(-1)));
        var lowerDaily = await PutFloor(client, register.Id, new NumberingFloorRequest(First + 50, 4, Today));
        var same = await PutFloor(client, register.Id, new NumberingFloorRequest(First + 50, 5, Today));

        Assert.Equal(ProblemCodes.Validation, (await Problem(lower, HttpStatusCode.Conflict)).Code);
        Assert.Equal(ProblemCodes.Validation, (await Problem(earlierDay, HttpStatusCode.Conflict)).Code);
        Assert.Equal(HttpStatusCode.OK, lowerDaily.StatusCode);
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        var row = await Row(api, register.Id);
        Assert.Equal((First + 50, 5, (DateOnly?)Today), (row.CouponIdFloor, row.DailyNumberFloor, row.DailyNumberFloorDate));
        var raisedLowerDaily = await PutFloor(client, register.Id, new NumberingFloorRequest(First + 51, 2, Today));
        Assert.Equal(HttpStatusCode.OK, raisedLowerDaily.StatusCode);
        row = await Row(api, register.Id);
        Assert.Equal((First + 51, 5), (row.CouponIdFloor, row.DailyNumberFloor));
        var nextDay = await PutFloor(client, register.Id, new NumberingFloorRequest(First + 52, 1, Today.AddDays(1)));
        Assert.Equal(HttpStatusCode.OK, nextDay.StatusCode);
        row = await Row(api, register.Id);
        Assert.Equal((First + 52, 1, (DateOnly?)Today.AddDays(1)), (row.CouponIdFloor, row.DailyNumberFloor, row.DailyNumberFloorDate));
    }

    [Fact]
    public async Task Floor_BelowRangeMax_409()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        await api.AddCouponAsync(register, DateTime.UtcNow, null, CouponState.NotSent, couponId: First + 20, kind: "Training");

        var below = await PutFloor(api.ClientFor(tenant), register.Id, new NumberingFloorRequest(First + 19, 0, Today));
        var atMax = await PutFloor(api.ClientFor(tenant), register.Id, new NumberingFloorRequest(First + 20, 0, Today));

        Assert.Equal(ProblemCodes.NumberingFloorBelowRange, (await Problem(below, HttpStatusCode.Conflict)).Code);
        Assert.Equal(HttpStatusCode.OK, atMax.StatusCode);
    }

    [Fact]
    public async Task Floor_RaiseAfterRealCoupon_Allowed()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        await api.AddCouponAsync(register, DateTime.UtcNow, null, couponId: First + 10);

        var response = await PutFloor(api.ClientFor(tenant), register.Id, new NumberingFloorRequest(First + 100, 0, Today));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(First + 100, (await Row(api, register.Id)).CouponIdFloor);
    }

    [Fact]
    public async Task Floor_Lowering_AfterRealCoupon_409()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = api.ClientFor(tenant);
        Assert.Equal(HttpStatusCode.OK, (await PutFloor(client, register.Id, new NumberingFloorRequest(First + 100, 0, Today))).StatusCode);
        await api.AddCouponAsync(register, DateTime.UtcNow, null, couponId: First + 105);

        var lower = await PutFloor(client, register.Id, new NumberingFloorRequest(First + 99, 0, Today));
        var belowIssued = await PutFloor(client, register.Id, new NumberingFloorRequest(First + 103, 0, Today));
        var sameAsCurrent = await PutFloor(client, register.Id, new NumberingFloorRequest(First + 100, 0, Today));
        var atIssued = await PutFloor(client, register.Id, new NumberingFloorRequest(First + 105, 0, Today));

        Assert.Equal(ProblemCodes.Validation, (await Problem(lower, HttpStatusCode.Conflict)).Code);
        Assert.Equal(ProblemCodes.NumberingFloorBelowRange, (await Problem(belowIssued, HttpStatusCode.Conflict)).Code);
        Assert.Equal(HttpStatusCode.OK, sameAsCurrent.StatusCode);
        Assert.Equal(HttpStatusCode.OK, atIssued.StatusCode);
        Assert.Equal(First + 105, (await Row(api, register.Id)).CouponIdFloor);
        await using var db = api.Database.CreateContext();
        Assert.Equal(2, await db.AuditEvents.CountAsync(e => e.Kind == AuditKinds.NumberingFloorSet));
    }

    [Fact]
    public async Task Reserve_AfterFloorRaised_StartsAboveNewFloor_AfterRealCoupons()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var first = await ReserveAsync(api, register, DateTimeOffset.UtcNow);
        await api.AddCouponAsync(register, DateTime.UtcNow, null, couponId: (long)first.CouponId);

        Assert.Equal(HttpStatusCode.OK, (await PutFloor(api.ClientFor(tenant), register.Id, new NumberingFloorRequest(First + 250, 0, Today))).StatusCode);
        var next = await ReserveAsync(api, register, DateTimeOffset.UtcNow);

        Assert.Equal((ulong)First, first.CouponId);
        Assert.Equal((ulong)(First + 251), next.CouponId);
    }

    [Fact]
    public async Task Floor_AfterTrainingOnly_Allowed()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        await api.AddCouponAsync(register, DateTime.UtcNow, null, CouponState.NotSent, couponId: First, kind: "Training");

        var response = await PutFloor(api.ClientFor(tenant), register.Id, new NumberingFloorRequest(First + 100, 0, Today));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(First + 100, (await Row(api, register.Id)).CouponIdFloor);
    }

    [Fact]
    public async Task Floor_Audited()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var (credential, token) = api.Mint(tenant);
        var client = api.ClientWithToken(token);

        Assert.Equal(HttpStatusCode.OK, (await PutFloor(client, register.Id, new NumberingFloorRequest(First + 7, 3, Today))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PutFloor(client, register.Id, new NumberingFloorRequest(First + 6, 3, Today))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutFloor(client, register.Id, new NumberingFloorRequest(First + 7, 3, Today))).StatusCode);

        await using var db = api.Database.CreateContext();
        var audit = Assert.Single(await db.AuditEvents.AsNoTracking().Where(e => e.Kind == AuditKinds.NumberingFloorSet).ToListAsync());
        Assert.Equal((tenant, (Guid?)credential.Id, (Guid?)register.Id), (audit.TenantId, audit.CredentialId, audit.RegisterId));
        Assert.Contains((First + 7).ToString(), audit.Detail);
        Assert.Contains("daily number 3", audit.Detail);
        Assert.Contains(Today.ToString("yyyy-MM-dd"), audit.Detail);
        Assert.DoesNotContain(token, audit.Detail);
    }

    [Fact]
    public async Task Floor_RegisterScopedCredential_403()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);

        var response = await PutFloor(api.ClientFor(tenant, register.Id), register.Id, new NumberingFloorRequest(First + 7, 0, Today));

        Assert.Equal(ProblemCodes.Forbidden, (await Problem(response, HttpStatusCode.Forbidden)).Code);
        Assert.Equal(0, (await Row(api, register.Id)).CouponIdFloor);
    }

    [Fact]
    public async Task Floor_ForeignTenantRegister_404()
    {
        await using var api = await SefApi.CreateAsync();
        var register = await api.AddRegisterAsync(Guid.NewGuid());

        var response = await PutFloor(api.ClientFor(Guid.NewGuid()), register.Id, new NumberingFloorRequest(First + 7, 0, Today));

        Assert.Equal(ProblemCodes.NotFound, (await Problem(response, HttpStatusCode.NotFound)).Code);
    }

    [Fact]
    public async Task Floor_AtCreate_Applied()
    {
        await using var api = await SefApi.CreateAsync(services: s => s.AddSingleton(new SefAtkOptions { ApplicationId = 77 }));
        var tenant = Guid.NewGuid();
        var client = api.ClientFor(tenant);

        var created = await client.PostAsJsonAsync("/v1/registers",
            new CreateRegisterRequest(1, 1, 811234567, "FN-1", "Prishtinë", First + 300, 12, Today), Json);
        var outside = await client.PostAsJsonAsync("/v1/registers",
            new CreateRegisterRequest(1, 2, 811234567, "FN-2", "Prishtinë", First + 300, 0, Today), Json);
        var plain = await client.PostAsJsonAsync("/v1/registers", new CreateRegisterRequest(1, 3, 811234567, "FN-3", "Prishtinë"), Json);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<RegisterResponse>(Json))!.Id;
        var row = await Row(api, id);
        Assert.Equal((First + 300, 12, (DateOnly?)Today), (row.CouponIdFloor, row.DailyNumberFloor, row.DailyNumberFloorDate));
        Assert.Equal(((ulong)(First + 301), 13), await ReserveAsync(api, row, DateTimeOffset.UtcNow));
        Assert.Equal(ProblemCodes.Validation, (await Problem(outside, HttpStatusCode.Conflict)).Code);
        Assert.Equal(HttpStatusCode.Created, plain.StatusCode);
        var plainRow = await Row(api, (await plain.Content.ReadFromJsonAsync<RegisterResponse>(Json))!.Id);
        Assert.Equal((0L, 0, (DateOnly?)null), (plainRow.CouponIdFloor, plainRow.DailyNumberFloor, plainRow.DailyNumberFloorDate));
        await using var db = api.Database.CreateContext();
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Kind == AuditKinds.NumberingFloorSet));
    }

    [Fact]
    public async Task Floor_AtCreate_WithoutDailyDate_AuditOmitsDailyNumber()
    {
        await using var api = await SefApi.CreateAsync(services: s => s.AddSingleton(new SefAtkOptions { ApplicationId = 77 }));

        var created = await api.ClientFor(Guid.NewGuid()).PostAsJsonAsync("/v1/registers",
            new CreateRegisterRequest(1, 1, 811234567, "FN-1", "Prishtinë", First + 30), Json);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await using var db = api.Database.CreateContext();
        var audit = await db.AuditEvents.AsNoTracking().SingleAsync(e => e.Kind == AuditKinds.NumberingFloorSet);
        Assert.Equal($"Numbering floor set to coupon id {First + 30}, no daily number floor.", audit.Detail);
    }

    [Fact]
    public async Task Client_SetNumberingFloor_RoundTrips()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = new SefClient(api.ClientFor(tenant));

        var response = await client.SetNumberingFloorAsync(register.Id, new NumberingFloorRequest(First + 3, 2, Today), CancellationToken.None);
        var refused = await Assert.ThrowsAsync<Sef.Client.SefProblemException>(() =>
            client.SetNumberingFloorAsync(register.Id, new NumberingFloorRequest(First + 2, 2, Today), CancellationToken.None));

        Assert.Equal(register.Id, response.Id);
        Assert.Equal(ProblemCodes.Validation, refused.Code);
        Assert.Equal(First + 3, (await Row(api, register.Id)).CouponIdFloor);
    }
}
