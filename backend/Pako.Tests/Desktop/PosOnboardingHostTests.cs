using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pako.Api.Contracts;
using Pako.Api.Desktop;
using Pako.Infrastructure;

namespace Pako.Tests.Desktop;

public sealed class PosOnboardingHostTests : IAsyncLifetime
{
    private const string Secret = "s3cret";
    private const string Email = "owner@x.test";
    private const string Password = "Passw0rd!123";

    private PakoDbContext _db = null!;
    private string _webRoot = null!;

    public async Task InitializeAsync()
    {
        _db = await PostgresTestDatabase.CreateAsync();
        _webRoot = Path.Combine(Path.GetTempPath(), "pako-onboard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_webRoot);
        await File.WriteAllTextAsync(Path.Combine(_webRoot, "index.html"), "<html/>");
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        try { Directory.Delete(_webRoot, true); } catch (IOException) { }
    }

    [Fact]
    public async Task InProcess_AtkVerify_BindsWithoutASefClient()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("PAKO_FISCAL_KEY", Convert.ToBase64String(new byte[32]));
            b.UseSetting("ATK_APPLICATION_ID", "1");
            b.UseSetting("ATK_BASE_URL", "https://fiskalizimi.atk-ks.org");
            b.UseSetting("ConnectionStrings:Default", _db.Database.GetConnectionString()!);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("Desktop:Enabled", "true");
            b.UseSetting("Desktop:LaunchSecret", Secret);
            b.UseWebRoot(_webRoot);
        });
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Cookie", $"{LaunchSecretMiddleware.CookieName}={Secret}");
        (await client.PostAsJsonAsync("/api/desktop/setup", new DesktopSetupRequest(Email, Password, "Owner"))).EnsureSuccessStatusCode();
        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(Email, Password));
        login.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.Content.ReadFromJsonAsync<AuthResponse>())!.Token);
        var created = await client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Te Ura"));
        created.EnsureSuccessStatusCode();
        var company = (await created.Content.ReadFromJsonAsync<CompanyResponse>())!;

        Assert.Null(factory.Services.GetService<Sef.Client.SefClient>());
        var response = await client.PostAsync($"/api/companies/{company.Id}/pos/registers/{Guid.NewGuid()}/atk-verify", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
