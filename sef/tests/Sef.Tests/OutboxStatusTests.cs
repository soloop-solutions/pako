using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sef.Client;
using Sef.Contracts;
using Sef.Core;
using Sef.Core.Signing;
using Sef.Core.Store;
using Sef.Fiscal.Xk.Issuing;
using ContractState = Sef.Contracts.CouponState;
using SefProblemException = Sef.Core.SefProblemException;

namespace Sef.Tests;

public class OutboxStatusTests
{
    private sealed class TestGuard : ISigningGuard
    {
        public bool Refuse { get; set; } = true;

        public List<DateTimeOffset> SignedAt { get; } = [];

        public Task EnsureCanSignAsync(SefStoreContext db, SefRegister register, DateTimeOffset now, CancellationToken ct) =>
            Refuse ? throw new SefProblemException(ProblemCodes.Forbidden, 403, "Signing is blocked.") : Task.CompletedTask;

        public Task EnsureCanOnboardAsync(SefStoreContext db, SefRegister register, CancellationToken ct) => Task.CompletedTask;

        public void Signed(Guid tenantId, DateTimeOffset issuedAt) => SignedAt.Add(issuedAt);
    }

    private static IssueCouponRequest Sale(Guid registerId, string key, CouponKind kind = CouponKind.Sale) => new(
        key, registerId, kind, DateTimeOffset.UtcNow, "operator-1",
        [new IssueLine("Kafe", 2m, 1.50m, 3.00m, "E", "TT", "ITEM-001", "cope")],
        [new IssuePayment(PaymentKind.Cash, 3.00m)], null, 0m);

    [Fact]
    public async Task OutboxStatus_RegisterScopedCredential_SeesOnlyItsRegister()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var first = await api.AddRegisterAsync(tenant, pos: 1);
        var second = await api.AddRegisterAsync(tenant, pos: 2);
        var other = await api.AddRegisterAsync(Guid.NewGuid(), pos: 1);
        await api.AddCouponAsync(first, DateTime.UtcNow.AddHours(-30), DateTime.UtcNow);
        await api.AddCouponAsync(second, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow);
        await api.AddCouponAsync(second, DateTime.UtcNow.AddHours(-2), DateTime.UtcNow);
        await api.AddCouponAsync(other, DateTime.UtcNow.AddHours(-3), DateTime.UtcNow);

        var all = await new SefClient(api.ClientFor(tenant)).GetOutboxStatusAsync(CancellationToken.None);
        var scoped = await new SefClient(api.ClientFor(tenant, second.Id)).GetOutboxStatusAsync(CancellationToken.None);

        Assert.Equal((3, 1), (all.Pending, all.Past24h));
        Assert.Equal((2, 0), (scoped.Pending, scoped.Past24h));
    }

    [Fact]
    public async Task OutboxStatus_RequiresCredential()
    {
        await using var api = await SefApi.CreateAsync();

        var response = await api.AnonymousClient().GetAsync("/v1/outbox/status");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task SigningGuard_RefusalStopsIssue_NoCouponRow()
    {
        var guard = new TestGuard();
        await using var api = await SefApi.CreateAsync(services: s => s.AddSingleton<ISigningGuard>(guard));
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = api.ClientFor(tenant);

        var refused = await client.PostAsJsonAsync("/v1/coupons", Sale(register.Id, "blocked"), JsonSerializerOptions.Web);
        await using (var db = api.Database.CreateContext())
        {
            Assert.Equal(0, await db.Coupons.CountAsync());
        }
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Empty(guard.SignedAt);

        guard.Refuse = false;
        var accepted = await new SefClient(client).IssueCouponAsync(Sale(register.Id, "allowed"), CancellationToken.None);

        Assert.Equal(CouponIds.CouponIdFor(1, 1, 1), accepted.Coupon.CouponId);
        Assert.Equal(1, accepted.Coupon.DailyNumber);
        Assert.Single(guard.SignedAt);
    }

    [Fact]
    public async Task SigningGuard_TrainingCoupon_IsNotGuarded()
    {
        var guard = new TestGuard();
        await using var api = await SefApi.CreateAsync(services: s => s.AddSingleton<ISigningGuard>(guard));
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);

        var result = await new SefClient(api.ClientFor(tenant)).IssueCouponAsync(Sale(register.Id, "training", CouponKind.Training), CancellationToken.None);

        Assert.Equal(ContractState.NotSent, result.Coupon.State);
        Assert.Empty(guard.SignedAt);
    }

    [Fact]
    public async Task Clock_CloudUnaffected()
    {
        var clock = MutableClock.StartingNow();
        await using var api = await SefApi.CreateAsync(clock);
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = new SefClient(api.ClientFor(tenant));
        var first = await client.IssueCouponAsync(Sale(register.Id, "now") with { Time = clock.Now }, CancellationToken.None);

        clock.Now = clock.Now.AddMinutes(-30);
        var behind = await client.IssueCouponAsync(Sale(register.Id, "behind") with { Time = clock.Now }, CancellationToken.None);

        Assert.IsType<NoSigningGuard>(api.Services.GetRequiredService<ISigningGuard>());
        Assert.Equal(first.Coupon.IssuedAt.AddMinutes(-30), behind.Coupon.IssuedAt);
    }
}
