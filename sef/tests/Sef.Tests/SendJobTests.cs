using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sef.Cloud.Services;
using Sef.Contracts;
using Sef.Core.Sending;
using Sef.Core.Store;
using DataState = Sef.Core.Store.CouponState;

namespace Sef.Tests;

public class SendJobTests
{
    private static async Task<(SefApi Api, MutableClock Clock, FakeAtk Atk)> CreateAsync()
    {
        var clock = MutableClock.StartingNow();
        var atk = new FakeAtk();
        return (await SefApi.CreateAsync(clock, atk), clock, atk);
    }

    private static async Task<IReadOnlyList<CouponResponse>> RejectedQueue(SefApi api, Guid tenantId)
    {
        using var scope = api.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<CouponDispatcher>().ListRejectedAsync(tenantId, null, CancellationToken.None)).Items;
    }

    [Fact]
    public async Task Send_Accepted_StoresTransactionNo_AndLogsAttempt()
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var coupon = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), clock.UtcNow.AddSeconds(-1));

        await api.NewJob().RunOnceAsync(CancellationToken.None);

        var row = await api.CouponAsync(coupon.Id);
        Assert.Equal(DataState.Accepted, row.State);
        Assert.Equal(5001UL, row.AtkTransactionNo);
        Assert.Equal(clock.UtcNow, row.SentAt);
        Assert.Equal(1, row.Attempts);
        Assert.Null(row.NextRetryAt);
        Assert.Null(row.AtkError);
        var log = Assert.Single(await api.LogAsync());
        Assert.Equal((tenant, register.Id, coupon.CouponId), (log.TenantId, log.RegisterId, log.CouponId));
        Assert.Equal((SefTransmissionResult.Accepted, 200, "5001", 1, 3.00m), (log.Result, log.HttpStatus, log.AtkMessage, log.AttemptNumber, log.CouponTotal));
    }

    [Fact]
    public async Task Send_Rejected_IsTerminal_AndAppearsInTheRejectedQueue_Neni44()
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;
        atk.Respond = _ => FakeAtk.Reject("invalid signature");
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var coupon = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), clock.UtcNow.AddSeconds(-1));

        await api.NewJob().RunOnceAsync(CancellationToken.None);
        clock.Now = clock.Now.AddDays(1);
        await api.NewJob().RunOnceAsync(CancellationToken.None);

        Assert.Equal(1, atk.Calls);
        var row = await api.CouponAsync(coupon.Id);
        Assert.Equal((DataState.Rejected, "invalid signature", 1), (row.State, row.AtkError, row.Attempts));
        Assert.Null(row.NextRetryAt);
        var log = Assert.Single(await api.LogAsync());
        Assert.Equal((SefTransmissionResult.Rejected, 400, "invalid signature"), (log.Result, log.HttpStatus, log.AtkMessage));
        var queued = Assert.Single(await RejectedQueue(api, tenant));
        Assert.Equal((coupon.Id, Sef.Contracts.CouponState.Rejected), (queued.Id, queued.State));
        Assert.Empty(await RejectedQueue(api, Guid.NewGuid()));
    }

    [Fact]
    public async Task Send_Unavailable_BacksOffOneFiveFifteenSixty()
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;
        atk.Respond = _ => FakeAtk.Unavailable();
        var register = await api.AddRegisterAsync(Guid.NewGuid());
        var coupon = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), clock.UtcNow.AddSeconds(-1));
        int[] backoff = [1, 5, 15, 60, 60, 60, 60, 60, 60, 60, 60, 60];

        for (var attempt = 1; attempt <= backoff.Length; attempt++)
        {
            await api.NewJob().RunOnceAsync(CancellationToken.None);
            var row = await api.CouponAsync(coupon.Id);
            Assert.Equal((DataState.Pending, attempt), (row.State, row.Attempts));
            Assert.Equal(clock.UtcNow.AddMinutes(backoff[attempt - 1]), row.NextRetryAt);
            clock.Now = clock.Now.AddMinutes(backoff[attempt - 1] - 1);
            await api.NewJob().RunOnceAsync(CancellationToken.None);
            Assert.Equal(attempt, atk.Calls);
            clock.Now = clock.Now.AddMinutes(1);
        }

        var log = await api.LogAsync();
        Assert.Equal(Enumerable.Range(1, backoff.Length), log.Select(l => l.AttemptNumber));
        Assert.All(log, l => Assert.Equal((SefTransmissionResult.Unavailable, (int?)null), (l.Result, l.HttpStatus)));
    }

    [Fact]
    public async Task Job_KeepsRetryingAfterTenAttempts_Neni44()
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;
        atk.Respond = n => n < 3 ? FakeAtk.Unavailable() : FakeAtk.Accept(n);
        var register = await api.AddRegisterAsync(Guid.NewGuid());
        var coupon = await api.AddCouponAsync(register, clock.UtcNow.AddHours(-7), clock.UtcNow.AddSeconds(-1), attempts: SendPolicy.MaxAttempts);

        for (var n = 1; n <= 3; n++)
        {
            await api.NewJob().RunOnceAsync(CancellationToken.None);
            Assert.Equal(n, atk.Calls);
            clock.Now = clock.Now.AddHours(1);
        }

        var row = await api.CouponAsync(coupon.Id);
        Assert.Equal((DataState.Accepted, SendPolicy.MaxAttempts + 3), (row.State, row.Attempts));
    }

    private static async Task<SefCoupon> SendOnceWith(SefApi api, MutableClock clock, FakeAtk atk, Func<int, HttpResponseMessage> respond)
    {
        atk.Respond = respond;
        var register = await api.AddRegisterAsync(Guid.NewGuid());
        var coupon = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), null);
        await api.NewJob().RunOnceAsync(CancellationToken.None);
        return await api.CouponAsync(coupon.Id);
    }

    [Fact]
    public async Task Send_429_StaysPending()
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;

        var row = await SendOnceWith(api, clock, atk, _ => FakeAtk.Status(429));

        Assert.Equal((DataState.Pending, 1, clock.UtcNow.AddMinutes(1)), (row.State, row.Attempts, row.NextRetryAt));
        var log = Assert.Single(await api.LogAsync());
        Assert.Equal((SefTransmissionResult.Unavailable, (int?)429), (log.Result, log.HttpStatus));
    }

    [Fact]
    public async Task Send_401_StaysPending_AndDoesNotRejectTheBatch()
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;
        atk.Respond = _ => FakeAtk.Status(401);
        var register = await api.AddRegisterAsync(Guid.NewGuid());
        var first = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-20), null);
        var second = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), null);

        await api.NewJob().RunOnceAsync(CancellationToken.None);

        Assert.Equal(2, atk.Calls);
        foreach (var c in new[] { first, second })
        {
            var row = await api.CouponAsync(c.Id);
            Assert.Equal((DataState.Pending, 1, clock.UtcNow.AddMinutes(1)), (row.State, row.Attempts, row.NextRetryAt));
        }
        Assert.All(await api.LogAsync(), l => Assert.Equal((SefTransmissionResult.Unavailable, (int?)401), (l.Result, l.HttpStatus)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{not json")]
    public async Task Send_EmptyOk_StaysPending(string body)
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;

        var row = await SendOnceWith(api, clock, atk, _ => FakeAtk.Status(200, body));

        Assert.Equal((DataState.Pending, 1, clock.UtcNow.AddMinutes(1)), (row.State, row.Attempts, row.NextRetryAt));
        Assert.Null(row.AtkTransactionNo);
        var log = Assert.Single(await api.LogAsync());
        Assert.Equal((SefTransmissionResult.Unavailable, (int?)200), (log.Result, log.HttpStatus));
    }

    [Theory]
    [InlineData(400)]
    [InlineData(409)]
    [InlineData(422)]
    public async Task Send_400_IsTerminalRejected(int status)
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;

        var row = await SendOnceWith(api, clock, atk, _ => FakeAtk.Status(status));

        Assert.Equal((DataState.Rejected, "refused", (DateTime?)null), (row.State, row.AtkError, row.NextRetryAt));
        var log = Assert.Single(await api.LogAsync());
        Assert.Equal((SefTransmissionResult.Rejected, (int?)status), (log.Result, log.HttpStatus));
    }

    [Fact]
    public async Task Job_LeaseExpiresDuringSend_SecondInstanceDoesNotDoubleSend()
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;
        atk.Respond = _ => FakeAtk.Unavailable();
        var register = await api.AddRegisterAsync(Guid.NewGuid());
        var slow = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-30), clock.UtcNow.AddHours(1));
        var coupon = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), null);
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? second = null;
        atk.OnSend = async details =>
        {
            if (details == slow.PosCouponDetails)
            {
                slowStarted.SetResult();
                await firstDone.Task;
                return;
            }
            if (second is not null) return;
            await using (var db = api.Database.CreateContext())
            {
                await db.Database.ExecuteSqlRawAsync("UPDATE sef.coupons SET \"NextRetryAt\" = {0}", clock.UtcNow.AddMinutes(-1));
            }
            second = Task.Run(() => api.NewJob().RunOnceAsync(CancellationToken.None));
            await slowStarted.Task;
        };

        await api.NewJob().RunOnceAsync(CancellationToken.None);
        firstDone.SetResult();
        await second!;

        Assert.Equal(1, atk.CallsFor(coupon.PosCouponDetails));
        Assert.Equal(1, atk.CallsFor(slow.PosCouponDetails));
        Assert.Equal(1, (await api.CouponAsync(coupon.Id)).Attempts);
    }

    [Fact]
    public async Task Send_TwoJobInstances_SendEachCouponOnce()
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;
        atk.Delay = TimeSpan.FromMilliseconds(300);
        var register = await api.AddRegisterAsync(Guid.NewGuid());
        var coupons = new List<SefCoupon>();
        for (var n = 0; n < 3; n++) coupons.Add(await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10 + n), null));

        await Task.WhenAll(api.NewJob().RunOnceAsync(CancellationToken.None), api.NewJob().RunOnceAsync(CancellationToken.None));

        Assert.Equal(3, atk.Calls);
        Assert.All(coupons, c => Assert.Equal(1, atk.CallsFor(c.PosCouponDetails)));
        foreach (var c in coupons) Assert.Equal(DataState.Accepted, (await api.CouponAsync(c.Id)).State);
        Assert.Equal(3, (await api.LogAsync()).Count);
    }

    [Fact]
    public async Task Job_SkipsACouponInsideTheGraceWindow()
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var request = new IssueCouponRequest("grace", register.Id, CouponKind.Sale, clock.Now, "operator-1",
            [new IssueLine("Kafe", 2m, 1.50m, 3.00m, "E", "TT", "ITEM-001", "cope")], [new IssuePayment(PaymentKind.Cash, 3.00m)], null, 0m);
        var issued = await api.ClientFor(tenant).PostAsJsonAsync("/v1/coupons", request, JsonSerializerOptions.Web);
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        var coupon = (await issued.Content.ReadFromJsonAsync<CouponResponse>(JsonSerializerOptions.Web))!;
        Assert.Equal(clock.UtcNow + SendPolicy.Grace, (await api.CouponAsync(coupon.Id)).NextRetryAt);

        clock.Now = clock.Now.AddMinutes(1);
        await api.NewJob().RunOnceAsync(CancellationToken.None);
        Assert.Equal(0, atk.Calls);

        clock.Now = clock.Now.AddMinutes(1);
        await api.NewJob().RunOnceAsync(CancellationToken.None);
        Assert.Equal(1, atk.Calls);
        Assert.Equal(DataState.Accepted, (await api.CouponAsync(coupon.Id)).State);
    }

    [Fact]
    public async Task Job_ClaimLeaseIsCommittedBeforeTheSend()
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;
        var register = await api.AddRegisterAsync(Guid.NewGuid());
        var coupon = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), null);
        var leases = new List<DateTime?>();
        Exception? lockError = null;
        atk.OnSend = async _ =>
        {
            try
            {
                await using var observer = api.Database.CreateContext();
                var rows = await observer.Coupons.FromSqlRaw("SELECT * FROM sef.coupons FOR UPDATE NOWAIT").AsNoTracking().ToListAsync();
                leases.AddRange(rows.Select(r => r.NextRetryAt));
            }
            catch (Exception ex)
            {
                lockError = ex;
            }
        };

        await api.NewJob().RunOnceAsync(CancellationToken.None);

        Assert.Null(lockError);
        Assert.Equal(clock.UtcNow + SendPolicy.Lease, Assert.Single(leases));
        Assert.Equal(DataState.Accepted, (await api.CouponAsync(coupon.Id)).State);
    }

    [Fact]
    public async Task Job_NeverSendsTrainingOrNotSent()
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var training = new IssueCouponRequest("training", register.Id, CouponKind.Training, clock.Now, "operator-1",
            [new IssueLine("Kafe", 1m, 3.00m, 3.00m, "E", "TT", "ITEM-001", "cope")], [new IssuePayment(PaymentKind.Cash, 3.00m)], null, 0m);
        Assert.Equal(HttpStatusCode.Created, (await api.ClientFor(tenant).PostAsJsonAsync("/v1/coupons", training, JsonSerializerOptions.Web)).StatusCode);
        await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), null, DataState.NotSent, kind: "Training");
        await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), clock.UtcNow.AddMinutes(-5), DataState.NotSent);

        clock.Now = clock.Now.AddDays(1);
        await api.NewJob().RunOnceAsync(CancellationToken.None);

        Assert.Equal(0, atk.Calls);
        Assert.Empty(await api.LogAsync());
    }

    [Fact]
    public async Task Job_SendsOldestFirst()
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;
        var register = await api.AddRegisterAsync(Guid.NewGuid());
        var middle = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-20), null);
        var newest = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), null);
        var oldest = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-30), null);

        await api.NewJob().RunOnceAsync(CancellationToken.None);

        Assert.Equal([oldest.PosCouponDetails, middle.PosCouponDetails, newest.PosCouponDetails], atk.SentDetails);
    }

    [Fact]
    public async Task Job_SendsCouponsOfEveryTenant()
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;
        var a = await api.AddCouponAsync(await api.AddRegisterAsync(Guid.NewGuid()), clock.UtcNow.AddMinutes(-10), null);
        var b = await api.AddCouponAsync(await api.AddRegisterAsync(Guid.NewGuid()), clock.UtcNow.AddMinutes(-10), null);

        await api.NewJob().RunOnceAsync(CancellationToken.None);

        Assert.Equal(DataState.Accepted, (await api.CouponAsync(a.Id)).State);
        Assert.Equal(DataState.Accepted, (await api.CouponAsync(b.Id)).State);
    }

    [Fact]
    public async Task Send_NeverLogsSecrets()
    {
        var (api, clock, atk) = await CreateAsync();
        await using var _ = api;
        atk.Respond = n => n == 1 ? FakeAtk.Accept(n) : FakeAtk.Reject("refused");
        var register = await api.AddRegisterAsync(Guid.NewGuid());
        var first = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-20), null);
        var second = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), null);

        await api.NewJob().RunOnceAsync(CancellationToken.None);

        Assert.Equal(
            ["AtkMessage", "AttemptNumber", "CouponId", "CouponTotal", "DurationMs", "HttpStatus", "Id", "RegisterId", "Result", "TenantId", "Timestamp"],
            typeof(SefTransmissionLog).GetProperties().Select(p => p.Name).Order());
        var log = await api.LogAsync();
        Assert.Equal(2, log.Count);
        string[] secrets = [first.Signature, second.Signature, first.PosCouponDetails, second.PosCouponDetails, first.QrCode, register.EncryptedPrivateKeyPem!, "PRIVATE KEY"];
        Assert.All(log, l => Assert.DoesNotContain(secrets, s => (l.AtkMessage ?? "").Contains(s)));
    }
}
