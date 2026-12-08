using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Pako.Api.Services.Sef;

namespace Pako.Tests;

public class SefModeOptionsTests
{
    private const string ApiKey = "sef_live_secret-token-value-0123456789";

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
    [InlineData("Remote", null, ApiKey)]
    [InlineData("Remote", "https://sef.example/", null)]
    [InlineData("Shadow", null, ApiKey)]
    [InlineData("Shadow", "https://sef.example/", null)]
    [InlineData("Remote", "http://sef.example/", ApiKey)]
    [InlineData("Remote", "http://localhost:5100/", ApiKey)]
    public void Remote_Production_WithoutBaseUrlOrKey_RefusesToStart(string mode, string? url, string? key)
    {
        var values = new List<(string, string)> { ("Sef:Mode", mode), ("Sef:AllowRemote", "true") };
        if (url is not null) values.Add(("Sef:BaseUrl", url));
        if (key is not null) values.Add(("Sef:ApiKey", key));

        var ex = Assert.Throws<InvalidOperationException>(() => SefModeOptions.From(Config(values.ToArray()), development: false));

        Assert.DoesNotContain(ApiKey, ex.Message);
    }

    [Fact]
    public void Remote_WithHttpsAndKey_Starts_AndNeverPrintsTheKey()
    {
        var options = SefModeOptions.From(Config(("Sef:Mode", "remote"), ("Sef:AllowRemote", "true"), ("Sef:BaseUrl", "https://sef.example"), ("Sef:ApiKey", ApiKey)), development: false);

        Assert.Equal(SefMode.Remote, options.Mode);
        Assert.Equal(new Uri("https://sef.example/"), options.BaseUrl);
        Assert.Equal(ApiKey, options.ApiKey);
        Assert.DoesNotContain(ApiKey, options.ToString());
    }

    [Fact]
    public void Shadow_LocalhostHttp_AllowedInDevelopmentOnly()
    {
        var options = SefModeOptions.From(Config(("Sef:Mode", "Shadow"), ("Sef:BaseUrl", "http://localhost:5100/"), ("Sef:ApiKey", ApiKey)), development: true);

        Assert.Equal(SefMode.Shadow, options.Mode);
        Assert.Throws<InvalidOperationException>(() => SefModeOptions.From(Config(("Sef:Mode", "Shadow"), ("Sef:BaseUrl", "http://sef.example/"), ("Sef:ApiKey", ApiKey)), development: true));
    }

    [Fact]
    public void Remote_Production_WithoutAllowRemote_RefusesToStart()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            SefModeOptions.From(Config(("Sef:Mode", "Remote"), ("Sef:BaseUrl", "https://sef.example/"), ("Sef:ApiKey", ApiKey)), development: false));

        Assert.Contains("Sef:AllowRemote", ex.Message);
        Assert.Contains("ATK", ex.Message);
        Assert.DoesNotContain(ApiKey, ex.Message);
    }

    [Fact]
    public void Remote_WithoutAllowRemote_StartsInDevelopmentOnly()
    {
        var config = Config(("Sef:Mode", "Remote"), ("Sef:BaseUrl", "https://sef.example/"), ("Sef:ApiKey", ApiKey));

        Assert.Equal(SefMode.Remote, SefModeOptions.From(config, development: true).Mode);
        Assert.Throws<InvalidOperationException>(() => SefModeOptions.From(config, development: false));
    }

    [Fact]
    public void SefModeOptions_Testing_NoLongerExempt()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("ConnectionStrings:Default", "Host=localhost;Database=pako_unused");
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("Sef:Mode", "Remote");
            b.UseSetting("Sef:BaseUrl", "https://sef.example/");
            b.UseSetting("Sef:ApiKey", ApiKey);
        });

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Sef:AllowRemote", ex.ToString());
    }

    [Fact]
    public void Shadow_Production_NeedsNoAllowRemote()
    {
        var options = SefModeOptions.From(Config(("Sef:Mode", "Shadow"), ("Sef:BaseUrl", "https://sef.example/"), ("Sef:ApiKey", ApiKey)), development: false);

        Assert.Equal(SefMode.Shadow, options.Mode);
    }
}
