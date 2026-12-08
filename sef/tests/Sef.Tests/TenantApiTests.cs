using System.Net;
using System.Net.Http.Json;
using Sef.Client;
using Sef.Contracts;

namespace Sef.Tests;

public class TenantApiTests
{
    [Fact]
    public async Task Tenant_ReturnsCallersTenantAndRegisterScope()
    {
        await using var api = await SefApi.CreateAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var registerB = await api.AddRegisterAsync(tenantB);

        var wide = await new SefClient(api.ClientFor(tenantA)).GetTenantAsync(CancellationToken.None);
        var scoped = await new SefClient(api.ClientFor(tenantB, registerB.Id)).GetTenantAsync(CancellationToken.None);
        var viaToken = await new SefClient(api.AnonymousClient(), api.Mint(tenantB).Token).GetTenantAsync(CancellationToken.None);

        Assert.Equal(new TenantResponse(tenantA, null), wide);
        Assert.Equal(new TenantResponse(tenantB, registerB.Id), scoped);
        Assert.Equal(new TenantResponse(tenantB, null), viaToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.AnonymousClient().GetAsync("v1/tenant")).StatusCode);
        var problem = await Assert.ThrowsAsync<SefProblemException>(() => new SefClient(api.AnonymousClient(), "sef_not-a-token").GetTenantAsync(CancellationToken.None));
        Assert.Equal((ProblemCodes.Unauthorized, 401), (problem.Code, problem.Status));
        var body = await (await api.ClientFor(tenantA).GetAsync("v1/tenant")).Content.ReadFromJsonAsync<Dictionary<string, object?>>();
        Assert.Equal(["registerId", "tenantId"], body!.Keys.Order().ToArray());
    }

    [Fact]
    public async Task LocalTenant_NotServedByCloud_404()
    {
        await using var api = await SefApi.CreateAsync();
        var client = api.ClientFor(Guid.NewGuid());

        var response = await client.PutAsJsonAsync("v1/local/tenant", new LocalTenantRequest(Guid.NewGuid()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
