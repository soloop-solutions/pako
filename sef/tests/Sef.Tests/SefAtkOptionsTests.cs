using Microsoft.Extensions.Configuration;
using Sef.Cloud.Services;

namespace Sef.Tests;

public class SefAtkOptionsTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void NotStrict_DefaultsToTheTestEnvironment()
    {
        var options = SefAtkOptions.From(Config(), strict: false);

        Assert.Equal(new Uri(SefAtkOptions.DefaultTestUrl), options.BaseUrl);
        Assert.Equal(1UL, options.ApplicationId);
    }

    [Fact]
    public void Strict_RefusesToStartWithoutApplicationIdAndBaseUrl()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => SefAtkOptions.From(Config(), strict: true));

        Assert.Contains("SEF_ATK_APPLICATION_ID is required", ex.Message);
        Assert.Contains("SEF_ATK_BASE_URL is required", ex.Message);
    }

    [Theory]
    [InlineData("http://fiskalizimi.atk-ks.org/", "must use https")]
    [InlineData("https://fiskalizimi-test.atk-ks.org/", "test environment")]
    public void Strict_RefusesAnInsecureOrTestBaseUrl(string url, string problem)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            SefAtkOptions.From(Config(("SEF_ATK_APPLICATION_ID", "77"), ("SEF_ATK_BASE_URL", url)), strict: true));

        Assert.Contains(problem, ex.Message);
    }

    [Fact]
    public void Strict_AcceptsTheProductionEndpoint()
    {
        var options = SefAtkOptions.From(Config(("SEF_ATK_APPLICATION_ID", "77"), ("SEF_ATK_BASE_URL", "https://fiskalizimi.atk-ks.org")), strict: true);

        Assert.Equal((77UL, new Uri("https://fiskalizimi.atk-ks.org/")), (options.ApplicationId, options.BaseUrl));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("abc")]
    public void ApplicationId_MustBePositive(string value) =>
        Assert.Throws<InvalidOperationException>(() => SefAtkOptions.From(Config(("SEF_ATK_APPLICATION_ID", value)), strict: false));

    [Fact]
    public void CaRoot_MustBeReadable() =>
        Assert.Throws<InvalidOperationException>(() => SefAtkOptions.From(Config(("SEF_ATK_CA_ROOT_PEM", "/nonexistent/root.pem")), strict: false));
}
