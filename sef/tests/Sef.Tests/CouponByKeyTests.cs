using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Sef.Client;
using Sef.Contracts;
using SefProblemException = Sef.Client.SefProblemException;

namespace Sef.Tests;

public class CouponByKeyTests
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    private static IssueCouponRequest Sale(Guid registerId, string key) => new(
        key, registerId, CouponKind.Sale, DateTimeOffset.UtcNow, "operator-1",
        [new IssueLine("Kafe", 2m, 1.50m, 3.00m, "E", "TT", "ITEM-001", "cope")],
        [new IssuePayment(PaymentKind.Cash, 3.00m)], null, 0m);

    private static string Path(string key) => $"/v1/coupons/by-key/{Uri.EscapeDataString(key)}";

    [Fact]
    public async Task ByKey_Found_ReturnsTheStoredCoupon()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = new SefClient(api.ClientFor(tenant));
        var key = $"{Guid.NewGuid():N}:Sale";
        var issued = await client.IssueCouponAsync(Sale(register.Id, key), CancellationToken.None);

        var raw = await api.ClientFor(tenant).GetFromJsonAsync<CouponResponse>(Path(key), Json);
        var typed = await client.GetCouponByKeyAsync(key, CancellationToken.None);

        Assert.Equal(issued.Coupon, raw);
        Assert.Equal(issued.Coupon, typed);
    }

    [Fact]
    public async Task ByKey_NotFound_Returns404()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        await api.AddRegisterAsync(tenant);

        var response = await api.ClientFor(tenant).GetAsync(Path("missing:Sale"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(ProblemCodes.NotFound, (await response.Content.ReadFromJsonAsync<ProblemResponse>(Json))!.Code);
        var ex = await Assert.ThrowsAsync<SefProblemException>(() => new SefClient(api.ClientFor(tenant)).GetCouponByKeyAsync("missing:Sale", CancellationToken.None));
        Assert.Equal(ProblemCodes.NotFound, ex.Code);
    }

    [Fact]
    public async Task ByKey_ForeignTenant_Returns404()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        await new SefClient(api.ClientFor(tenant)).IssueCouponAsync(Sale(register.Id, "shared-key"), CancellationToken.None);

        var response = await api.ClientFor(Guid.NewGuid()).GetAsync(Path("shared-key"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(ProblemCodes.NotFound, (await response.Content.ReadFromJsonAsync<ProblemResponse>(Json))!.Code);
    }

    [Fact]
    public async Task ByKey_RegisterScopedToken_OtherRegister_Returns404()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var mine = await api.AddRegisterAsync(tenant, pos: 1);
        var other = await api.AddRegisterAsync(tenant, pos: 2);
        await new SefClient(api.ClientFor(tenant)).IssueCouponAsync(Sale(other.Id, "other-key"), CancellationToken.None);
        await new SefClient(api.ClientFor(tenant)).IssueCouponAsync(Sale(mine.Id, "mine-key"), CancellationToken.None);
        var scoped = api.ClientFor(tenant, mine.Id);

        var cross = await scoped.GetAsync(Path("other-key"));
        var own = await scoped.GetAsync(Path("mine-key"));

        Assert.Equal(HttpStatusCode.NotFound, cross.StatusCode);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.ClientFor(tenant).GetAsync(Path("other-key"))).StatusCode);
    }
}
