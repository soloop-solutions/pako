using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Pako.Api.Services.Sef;

namespace Pako.Tests;

public class SefModeOptionsTests
{
    private static readonly string ApiKey = "retired-" + Guid.NewGuid().ToString("N");

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void Mode_Default_IsInProcess()
    {
        var options = SefModeOptions.From(Config(), development: false);

        Assert.Equal(SefMode.InProcess, options.Mode);
        Assert.Null(options.BaseUrl);
    }

    [Theory]
    [InlineData("Cloud")]
    [InlineData("remote-ish")]
    [InlineData("3")]
    public void Mode_Unknown_RefusesToStart(string mode)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => SefModeOptions.From(Config(("Sef:Mode", mode)), development: true));

        Assert.Contains("Sef:Mode", ex.Message);
    }

    [Theory]
    [InlineData("Remote", null)]
    [InlineData("Shadow", null)]
    [InlineData("Remote", "http://sef.example/")]
    [InlineData("Remote", "http://localhost:5100/")]
    public void Remote_Production_WithoutHttpsBaseUrl_RefusesToStart(string mode, string? url)
    {
        var values = new List<(string, string)> { ("Sef:Mode", mode), ("Sef:AllowRemote", "true") };
        if (url is not null) values.Add(("Sef:BaseUrl", url));

        var ex = Assert.Throws<InvalidOperationException>(() => SefModeOptions.From(Config(values.ToArray()), development: false));

        Assert.Contains("Sef:BaseUrl", ex.Message);
    }

    [Fact]
    public void Remote_WithHttps_Starts_WithoutAnyKey()
    {
        var options = SefModeOptions.From(Config(("Sef:Mode", "remote"), ("Sef:AllowRemote", "true"), ("Sef:BaseUrl", "https://sef.example")), development: false);

        Assert.Equal(SefMode.Remote, options.Mode);
        Assert.Equal(new Uri("https://sef.example/"), options.BaseUrl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("InProcess")]
    [InlineData("Shadow")]
    [InlineData("Remote")]
    public void SefApiKeySet_RefusesToStart(string? mode)
    {
        var values = new List<(string, string)> { ("Sef:AllowRemote", "true"), ("Sef:BaseUrl", "https://sef.example/"), ("Sef:ApiKey", ApiKey) };
        if (mode is not null) values.Add(("Sef:Mode", mode));

        var ex = Assert.Throws<InvalidOperationException>(() => SefModeOptions.From(Config(values.ToArray()), development: true));

        Assert.Contains("sef-credential", ex.Message);
        Assert.Contains("Sef:ApiKey", ex.Message);
        Assert.DoesNotContain(ApiKey, ex.Message);
    }

    [Fact]
    public void SefApiKeySet_RefusesToStart_TheHost()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", "Host=localhost;Database=pako_unused");
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("Sef:ApiKey", ApiKey);
        });

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("sef-credential", ex.ToString());
        Assert.DoesNotContain(ApiKey, ex.ToString());
    }

    [Fact]
    public void Shadow_LocalhostHttp_AllowedInDevelopmentOnly()
    {
        var options = SefModeOptions.From(Config(("Sef:Mode", "Shadow"), ("Sef:BaseUrl", "http://localhost:5100/")), development: true);

        Assert.Equal(SefMode.Shadow, options.Mode);
        Assert.Throws<InvalidOperationException>(() => SefModeOptions.From(Config(("Sef:Mode", "Shadow"), ("Sef:BaseUrl", "http://sef.example/")), development: true));
    }

    [Fact]
    public void Remote_Production_WithoutAllowRemote_RefusesToStart()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            SefModeOptions.From(Config(("Sef:Mode", "Remote"), ("Sef:BaseUrl", "https://sef.example/")), development: false));

        Assert.Contains("Sef:AllowRemote", ex.Message);
        Assert.Contains("docs/SEF_CUTOVER.md", ex.Message);
        Assert.Contains("(iv)", ex.Message);
        Assert.Contains("(ix)", ex.Message);
        Assert.Contains("section 10", ex.Message);
        Assert.DoesNotContain("sends coupons to ATK itself", ex.Message);
    }

    [Fact]
    public void Remote_WithoutAllowRemote_StartsInDevelopmentOnly()
    {
        var config = Config(("Sef:Mode", "Remote"), ("Sef:BaseUrl", "https://sef.example/"));

        Assert.Equal(SefMode.Remote, SefModeOptions.From(config, development: true).Mode);
        Assert.Throws<InvalidOperationException>(() => SefModeOptions.From(config, development: false));
    }

    [Fact]
    public void SefModeOptions_Testing_NoLongerExempt()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", "Host=localhost;Database=pako_unused");
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("Sef:Mode", "Remote");
            b.UseSetting("Sef:BaseUrl", "https://sef.example/");
        });

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Sef:AllowRemote", ex.ToString());
    }

    [Fact]
    public void Shadow_Production_NeedsNoAllowRemote()
    {
        var options = SefModeOptions.From(Config(("Sef:Mode", "Shadow"), ("Sef:BaseUrl", "https://sef.example/")), development: false);

        Assert.Equal(SefMode.Shadow, options.Mode);
    }
}
