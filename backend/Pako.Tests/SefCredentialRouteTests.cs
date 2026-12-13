using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Infrastructure;

namespace Pako.Tests;

public sealed class SefCredentialRouteTests : IAsyncLifetime
{
    private string _connectionString = null!;
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        await using (var db = await PostgresTestDatabase.CreateAsync()) _connectionString = db.Database.GetConnectionString()!;
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", _connectionString);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("Platform:AllowSelfRegistration", "true");
            b.UseSetting("BackgroundJobs:Enabled", "false");
        });
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private async Task<(HttpClient Client, Guid UserId, Guid CompanyId)> OwnerWithCompanyAsync()
    {
        var client = _factory.CreateClient();
        var registered = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest($"owner-{Guid.NewGuid():N}@example.com", "Passw0rd!x"));
        registered.EnsureSuccessStatusCode();
        var auth = (await registered.Content.ReadFromJsonAsync<AuthResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        var created = await client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Shadow Co"));
        created.EnsureSuccessStatusCode();
        return (client, auth.UserId, (await created.Content.ReadFromJsonAsync<CompanyResponse>())!.Id);
    }

    private async Task<(HttpStatusCode Get, HttpStatusCode Put, HttpStatusCode Delete)> CallAllAsync(HttpClient client, Guid companyId)
    {
        var route = $"/api/companies/{companyId}/pos/sef-credential";
        return ((await client.GetAsync(route)).StatusCode,
            (await client.PutAsJsonAsync(route, new SaveSefCredentialRequest("not-a-token"))).StatusCode,
            (await client.DeleteAsync(route)).StatusCode);
    }

    [Fact]
    public async Task SefCredentialRoute_NonAdmin_403()
    {
        var (client, _, companyId) = await OwnerWithCompanyAsync();

        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), await CallAllAsync(client, companyId));
    }

    [Fact]
    public async Task ShadowSummary_NonAdmin_403()
    {
        var (client, userId, companyId) = await OwnerWithCompanyAsync();
        var route = $"/api/companies/{companyId}/pos/sef/shadow-summary?days=7";

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route)).StatusCode);

        var options = new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_connectionString).Options;
        await using (var db = new PakoDbContext(options))
        {
            await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsPlatformAdmin, true));
        }
        var days = await client.GetFromJsonAsync<List<SefShadowDayResponse>>(route);
        Assert.Equal(7, days!.Count);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/companies/{companyId}/pos/sef/shadow-summary?days=91")).StatusCode);
    }

    [Fact]
    public async Task SefCredentialRoute_PlatformAdmin_PassesTheFilter()
    {
        var (client, userId, companyId) = await OwnerWithCompanyAsync();
        var options = new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_connectionString).Options;
        await using (var db = new PakoDbContext(options))
        {
            await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsPlatformAdmin, true));
        }

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.BadRequest, HttpStatusCode.NoContent), await CallAllAsync(client, companyId));
    }
}
