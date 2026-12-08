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

    private static readonly string LocalToken = "sef_" + Guid.NewGuid().ToString("N") + "_" + new string('a', 43);

    private static (string, string)[] Local(string? url = "http://127.0.0.1:5399/", string? token = null)
    {
        var values = new List<(string, string)> { ("Sef:Mode", "Local") };
        if (url is not null) values.Add(("Sef:BaseUrl", url));
        values.Add(("Sef:LocalToken", token ?? LocalToken));
        return values.ToArray();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Local_WithoutDesktop_RefusesToStart(bool development)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => SefModeOptions.From(Config(Local()), development, desktop: false));

        Assert.Contains("Desktop:Enabled", ex.Message);
        Assert.DoesNotContain(LocalToken, ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://localhost:5399/")]
    [InlineData("https://127.0.0.1:5399/")]
    [InlineData("http://[::1]:5399/")]
    [InlineData("http://192.168.1.10:5399/")]
    [InlineData("http://sef.example/")]
    [InlineData("http://user:pw@127.0.0.1:5399/")]
    [InlineData("not a url")]
    public void Local_NonLoopbackOrHostName_Refused(string? url)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => SefModeOptions.From(Config(Local(url)), development: false, desktop: true));

        Assert.Contains("Sef:BaseUrl", ex.Message);
        Assert.DoesNotContain(LocalToken, ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("sef_abc")]
    [InlineData("sef_0123456789abcdef0123456789abcdef_short")]
    [InlineData("tok_0123456789abcdef0123456789abcdef_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void Local_TokenMissingOrMalformed_Refused(string token)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => SefModeOptions.From(Config(Local(token: token)), development: false, desktop: true));

        Assert.Contains("Sef:LocalToken", ex.Message);
        if (token.Length > 0) Assert.DoesNotContain(token, ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void Local_InProduction_NeedsNoAllowRemote(string? allowRemote)
    {
        var values = Local("http://127.0.0.1:5399").ToList();
        if (allowRemote is not null) values.Add(("Sef:AllowRemote", allowRemote));

        var options = SefModeOptions.From(Config(values.ToArray()), development: false, desktop: true);

        Assert.Equal((SefMode.Local, new Uri("http://127.0.0.1:5399/"), LocalToken, true), (options.Mode, options.BaseUrl, options.LocalToken, options.SignsInSef));
    }

    [Fact]
    public void Remote_InProduction_StillNeedsAllowRemote()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            SefModeOptions.From(Config(("Sef:Mode", "Remote"), ("Sef:BaseUrl", "https://sef.example/")), development: false, desktop: true));

        Assert.Contains("Sef:AllowRemote", ex.Message);
        Assert.True(SefModeOptions.From(Config(("Sef:Mode", "Remote"), ("Sef:AllowRemote", "true"), ("Sef:BaseUrl", "https://sef.example/")),
            development: false, desktop: true).SignsInSef);
        Assert.False(SefModeOptions.From(Config(("Sef:Mode", "Shadow"), ("Sef:BaseUrl", "https://sef.example/")), development: false, desktop: true).SignsInSef);
    }
}
