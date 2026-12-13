using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Sef.Client;
using Sef.Contracts;
using Sef.Core.Store;
using ContractState = Sef.Contracts.CouponState;
using DataState = Sef.Core.Store.CouponState;
using SefProblemException = Sef.Client.SefProblemException;

namespace Sef.Tests;

public class CouponListTests
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private static readonly DateTime Base = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private static async Task<SefCoupon> AddCouponAsync(SefApi api, Guid tenantId, Guid registerId, long couponId, DateTime issuedAt,
        string kind = "Sale", DataState state = DataState.Pending)
    {
        var row = new SefCoupon
        {
            Id = Guid.NewGuid(), TenantId = tenantId, RegisterId = registerId, IdempotencyKey = $"key-{couponId}", RequestHash = "h", Kind = kind,
            CouponId = couponId, DailyNumber = 1, VerificationNo = "V", IssuedAt = issuedAt, PosCouponDetails = "d", Signature = "s", QrCode = "q",
            State = state,
        };
        await using var db = api.Database.CreateContext();
        db.Coupons.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private static string Path(DateTimeOffset from, DateTimeOffset to, int? page = null, int? pageSize = null) =>
        $"/v1/coupons?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}"
        + (page is { } p ? $"&page={p}" : "") + (pageSize is { } s ? $"&pageSize={s}" : "");

    [Fact]
    public async Task List_TenantAndRegisterScoped()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        var mine = await api.AddRegisterAsync(tenant, pos: 1);
        var second = await api.AddRegisterAsync(tenant, pos: 2);
        var foreign = await api.AddRegisterAsync(other, pos: 1);
        var a = await AddCouponAsync(api, tenant, mine.Id, 101, Base.AddHours(2), state: DataState.Accepted);
        var b = await AddCouponAsync(api, tenant, second.Id, 201, Base.AddHours(1));
        var c = await AddCouponAsync(api, tenant, mine.Id, 102, Base.AddHours(1), kind: "Return");
        await AddCouponAsync(api, other, foreign.Id, 101, Base.AddHours(1));
        await AddCouponAsync(api, tenant, mine.Id, 103, Base.AddDays(-1));
        var from = new DateTimeOffset(Base);
        var to = from.AddDays(1);

        var all = await new SefClient(api.ClientFor(tenant)).ListCouponsAsync(from, to, 1, 100, CancellationToken.None);
        Assert.Equal(3, all.Total);
        Assert.Equal([c.Id, b.Id, a.Id], all.Items.Select(i => i.Id).ToList());
        Assert.Equal(new CouponListItem(c.Id, "key-102", 102, "Return", new DateTimeOffset(Base.AddHours(1)), ContractState.Pending), all.Items[0]);
        Assert.Equal(ContractState.Accepted, all.Items[2].State);

        var scoped = await new SefClient(api.ClientFor(tenant, mine.Id)).ListCouponsAsync(from, to, 1, 100, CancellationToken.None);
        Assert.Equal([c.Id, a.Id], scoped.Items.Select(i => i.Id).ToList());
        Assert.Equal(2, scoped.Total);

        var page2 = await new SefClient(api.ClientFor(tenant)).ListCouponsAsync(from, to, 2, 2, CancellationToken.None);
        Assert.Equal((3, 2, 2), (page2.Total, page2.Page, page2.PageSize));
        Assert.Equal([a.Id], page2.Items.Select(i => i.Id).ToList());

        var raw = await api.ClientFor(tenant).GetFromJsonAsync<CouponListResponse>(Path(from, to), Json);
        Assert.Equal((3, 1, 100), (raw!.Total, raw.Page, raw.PageSize));
    }

    [Fact]
    public async Task List_WindowTooWide_400()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        await api.AddRegisterAsync(tenant);
        var from = new DateTimeOffset(Base);
        var client = api.ClientFor(tenant);

        var ok = await client.GetAsync(Path(from, from.AddDays(31)));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        foreach (var path in new[]
        {
            Path(from, from.AddDays(31).AddSeconds(1)), Path(from, from.AddMinutes(-1)), Path(from, from.AddDays(1), pageSize: 501),
            Path(from, from.AddDays(1), page: 0), Path(from, from.AddDays(1), pageSize: 0), "/v1/coupons",
        })
        {
            var response = await client.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, path);
            Assert.Equal(ProblemCodes.Validation, (await response.Content.ReadFromJsonAsync<ProblemResponse>(Json))!.Code);
        }
        var ex = await Assert.ThrowsAsync<SefProblemException>(() =>
            new SefClient(client).ListCouponsAsync(from, from.AddDays(32), 1, 100, CancellationToken.None));
        Assert.Equal((ProblemCodes.Validation, 400), (ex.Code, ex.Status));
    }
}
