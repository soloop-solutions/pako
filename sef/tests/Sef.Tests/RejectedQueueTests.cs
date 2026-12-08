using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sef.Client;
using Sef.Contracts;
using Sef.Core.Store;
using DataState = Sef.Core.Store.CouponState;

namespace Sef.Tests;

public class RejectedQueueTests
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    private sealed record Seeded(Guid Tenant, SefRegister First, SefRegister Second, SefCoupon OlderRejected, SefCoupon NewerRejected);

    private static async Task<Seeded> SeedAsync(SefApi api)
    {
        var tenant = Guid.NewGuid();
        var first = await api.AddRegisterAsync(tenant, pos: 1);
        var second = await api.AddRegisterAsync(tenant, pos: 2);
        var now = DateTime.UtcNow;
        var newer = await api.AddCouponAsync(second, now.AddHours(-1), null, DataState.Rejected);
        var older = await api.AddCouponAsync(first, now.AddHours(-2), null, DataState.Rejected);
        await api.AddCouponAsync(first, now.AddMinutes(-30), null, DataState.Pending);
        await api.AddCouponAsync(first, now.AddMinutes(-20), null, DataState.Accepted);
        await api.AddCouponAsync(second, now.AddMinutes(-10), null, DataState.NotSent);
        var other = await api.AddRegisterAsync(Guid.NewGuid());
        await api.AddCouponAsync(other, now.AddHours(-3), null, DataState.Rejected);
        return new Seeded(tenant, first, second, older, newer);
    }

    private static async Task<RejectedCouponListResponse> Rejected(HttpClient client)
    {
        var response = await client.GetAsync("/v1/coupons/rejected");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RejectedCouponListResponse>(Json))!;
    }

    [Fact]
    public async Task Rejected_ListsOnlyRejected_TenantAndRegisterScoped()
    {
        await using var api = await SefApi.CreateAsync();
        var seeded = await SeedAsync(api);

        var tenantWide = await Rejected(api.ClientFor(seeded.Tenant));
        var firstOnly = await Rejected(api.ClientFor(seeded.Tenant, seeded.First.Id));
        var viaClient = await new SefClient(api.ClientFor(seeded.Tenant)).ListRejectedAsync(CancellationToken.None);
        var stranger = await Rejected(api.ClientFor(Guid.NewGuid()));

        Assert.Equal([seeded.OlderRejected.Id, seeded.NewerRejected.Id], tenantWide.Items.Select(c => c.Id));
        Assert.Equal(2, tenantWide.Total);
        Assert.All(tenantWide.Items, c => Assert.Equal(Sef.Contracts.CouponState.Rejected, c.State));
        Assert.Equal([seeded.OlderRejected.Id], firstOnly.Items.Select(c => c.Id));
        Assert.Equal(1, firstOnly.Total);
        Assert.Equal(tenantWide.Items.Select(c => c.Id), viaClient.Items.Select(c => c.Id));
        Assert.Empty(stranger.Items);
        Assert.Equal(0, stranger.Total);
    }

    [Fact]
    public async Task Rejected_RegisterScoped_OtherRegisterHidden()
    {
        await using var api = await SefApi.CreateAsync();
        var seeded = await SeedAsync(api);

        var second = await Rejected(api.ClientFor(seeded.Tenant, seeded.Second.Id));

        Assert.Equal([seeded.NewerRejected.Id], second.Items.Select(c => c.Id));
        Assert.Equal(1, second.Total);
        var single = await api.ClientFor(seeded.Tenant, seeded.Second.Id).GetAsync($"/v1/coupons/{seeded.OlderRejected.Id}");
        Assert.Equal(HttpStatusCode.NotFound, single.StatusCode);
    }

    [Fact]
    public async Task Rejected_ViewAudited()
    {
        await using var api = await SefApi.CreateAsync();
        var seeded = await SeedAsync(api);
        var (wide, wideToken) = api.Mint(seeded.Tenant);
        var (scoped, scopedToken) = api.Mint(seeded.Tenant, seeded.First.Id);

        await Rejected(api.ClientWithToken(wideToken));
        await Rejected(api.ClientWithToken(scopedToken));

        await using var db = api.Database.CreateContext();
        var events = await db.AuditEvents.AsNoTracking().Where(e => e.Kind == AuditKinds.RejectedQueueViewed).OrderBy(e => e.Sequence).ToListAsync();
        Assert.Equal(2, events.Count);
        Assert.Equal((seeded.Tenant, (Guid?)wide.Id, (Guid?)null), (events[0].TenantId, events[0].CredentialId, events[0].RegisterId));
        Assert.Equal((seeded.Tenant, (Guid?)scoped.Id, (Guid?)seeded.First.Id), (events[1].TenantId, events[1].CredentialId, events[1].RegisterId));
        Assert.Equal("Rejected queue viewed: 2 coupons.", events[0].Detail);
        Assert.Equal("Rejected queue viewed: 1 coupons.", events[1].Detail);
        Assert.DoesNotContain(seeded.OlderRejected.CouponId.ToString(System.Globalization.CultureInfo.InvariantCulture), events[0].Detail);
    }
}
