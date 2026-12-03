using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pako.Api.Services.Fiscal;

namespace Pako.Tests.Desktop;

public sealed class FiscalKeyStartupTests : IAsyncLifetime
{
    private string _connectionString = null!;
    private string _webRoot = null!;

    public async Task InitializeAsync()
    {
        await using (var db = await PostgresTestDatabase.CreateAsync()) _connectionString = db.Database.GetConnectionString()!;
        _webRoot = Path.Combine(Path.GetTempPath(), "pako-fk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_webRoot);
        await File.WriteAllTextAsync(Path.Combine(_webRoot, "index.html"), "<html/>");
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(_webRoot, true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private WebApplicationFactory<Program> Build(string environment, bool desktop) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment(environment);
            b.UseSetting("ConnectionStrings:Default", _connectionString);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("Desktop:Enabled", desktop ? "true" : "false");
            b.UseSetting("Desktop:LaunchSecret", "s3cret");
            b.UseSetting("PAKO_FISCAL_KEY", "");
            b.UseWebRoot(_webRoot);
        });

    private static IFiscalKeyProtector Protector(WebApplicationFactory<Program> f)
    {
        f.CreateClient();
        return f.Services.GetRequiredService<IFiscalKeyProtector>();
    }

    [Fact]
    public void DesktopInProduction_WithoutAFiscalKey_Boots_ButRefusesToProtectKeys_Neni25_5()
    {
        using var factory = Build("Production", desktop: true);
        var protector = Protector(factory);
        Assert.False(((FiscalKeyProtector)protector).HasKey);
        Assert.Throws<FiscalKeyNotConfiguredException>(() => protector.Protect("-----BEGIN EC PRIVATE KEY-----", Guid.NewGuid()));
    }

    [Fact]
    public void HostedProduction_WithoutAFiscalKey_FailsToStart_Neni25_5()
    {
        using var factory = Build("Production", desktop: false);
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("ATK", ex.ToString());
    }

    [Fact]
    public void Staging_DoesNotGetTheDevFallbackKey()
    {
        using var factory = Build("Staging", desktop: false);
        Assert.False(((FiscalKeyProtector)Protector(factory)).HasKey);
    }

    [Fact]
    public void Testing_GetsTheNamedDevFallbackKey()
    {
        using var factory = Build("Testing", desktop: false);
        var blob = Protector(factory).Protect("pem", Guid.NewGuid());
        Assert.StartsWith("fk1.dev.", blob);
    }
}
