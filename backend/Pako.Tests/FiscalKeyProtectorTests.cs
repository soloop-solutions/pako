using Microsoft.Extensions.Configuration;
using Pako.Api.Services.Fiscal;

namespace Pako.Tests;

public class FiscalKeyProtectorTests
{
    private static string NewKey() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private const string Pem = "-----BEGIN EC PRIVATE KEY-----\nMHcCAQEE\n-----END EC PRIVATE KEY-----";

    [Fact]
    public void Protect_RoundTrips_AndTheBlobHoldsNoPlaintext_Neni25_5()
    {
        var protector = FiscalKeyProtector.From(Config(("PAKO_FISCAL_KEY", NewKey())), allowDevFallback: false);
        var register = Guid.NewGuid();
        var blob = protector.Protect(Pem, register);
        Assert.StartsWith("fk1.v1.", blob);
        Assert.DoesNotContain("PRIVATE KEY", blob);
        Assert.True(protector.IsProtected(blob));
        Assert.False(protector.IsProtected(Pem));
        Assert.Equal(Pem, protector.Unprotect(blob, register));
        Assert.NotEqual(blob, protector.Protect(Pem, register));
    }

    [Fact]
    public void FrozenFiscalKeyBlob_StillUnprotects_AndOtherPurposesCannotReadIt()
    {
        var key = Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
        const string blob = "fk1.v1.KDhAoGsH3CmDTbuJ.eE8Vz2XwaEILrJrpJPcvxsEMcfpn44c82L5WEktRC+wDk/qHgb96rhsOg8JCQV0tvRbDEa7DB6mJr/M6pkkCH5/JJVg=.ITzHtaGSIPECPGX1g1OZrQ==";
        var register = Guid.Parse("3f2b8c1e-5d4a-4e7b-9a6c-1b2d3e4f5a6b");
        var protector = FiscalKeyProtector.From(Config(("PAKO_FISCAL_KEY", key)), allowDevFallback: false);
        Assert.Equal(Pem, protector.Unprotect(blob, register));
        Assert.Throws<FiscalKeyUnreadableException>(() => protector.Unprotect(blob, Pako.Api.Services.Sef.SefCredentialStore.Purpose, register));
        var credential = protector.Protect("token", Pako.Api.Services.Sef.SefCredentialStore.Purpose, register);
        Assert.Throws<FiscalKeyUnreadableException>(() => protector.Unprotect(credential, register));
        Assert.Equal("token", protector.Unprotect(credential, Pako.Api.Services.Sef.SefCredentialStore.Purpose, register));
    }

    [Fact]
    public void Unprotect_RefusesABlobMovedToAnotherRegister_Neni25_5()
    {
        var protector = FiscalKeyProtector.From(Config(("PAKO_FISCAL_KEY", NewKey())), allowDevFallback: false);
        var blob = protector.Protect(Pem, Guid.NewGuid());
        Assert.Throws<FiscalKeyUnreadableException>(() => protector.Unprotect(blob, Guid.NewGuid()));
    }

    [Fact]
    public void Unprotect_RefusesATamperedBlob_Neni25_5()
    {
        var protector = FiscalKeyProtector.From(Config(("PAKO_FISCAL_KEY", NewKey())), allowDevFallback: false);
        var register = Guid.NewGuid();
        var parts = protector.Protect(Pem, register).Split('.');
        var cipher = Convert.FromBase64String(parts[3]);
        cipher[0] ^= 1;
        parts[3] = Convert.ToBase64String(cipher);
        Assert.Throws<FiscalKeyUnreadableException>(() => protector.Unprotect(string.Join('.', parts), register));
        Assert.Throws<FiscalKeyUnreadableException>(() => protector.Unprotect(Pem, register));
    }

    [Fact]
    public void Rotation_OldBlobsStayReadable_AndNewOnesUseTheActiveKey()
    {
        var k1 = NewKey();
        var register = Guid.NewGuid();
        var old = FiscalKeyProtector.From(Config(("PAKO_FISCAL_KEY_V1", k1)), allowDevFallback: false).Protect(Pem, register);
        Assert.StartsWith("fk1.v1.", old);

        var rotated = FiscalKeyProtector.From(Config(("PAKO_FISCAL_KEY_V1", k1), ("PAKO_FISCAL_KEY_V2", NewKey()), ("PAKO_FISCAL_KEY_ACTIVE", "v2")), allowDevFallback: false);
        Assert.Equal(Pem, rotated.Unprotect(old, register));
        Assert.StartsWith("fk1.v2.", rotated.Protect(Pem, register));
    }

    [Fact]
    public void WrongMasterKey_CannotDecrypt()
    {
        var register = Guid.NewGuid();
        var blob = FiscalKeyProtector.From(Config(("PAKO_FISCAL_KEY", NewKey())), allowDevFallback: false).Protect(Pem, register);
        var other = FiscalKeyProtector.From(Config(("PAKO_FISCAL_KEY", NewKey())), allowDevFallback: false);
        Assert.Throws<FiscalKeyUnreadableException>(() => other.Unprotect(blob, register));
    }

    [Fact]
    public void NoKey_InProduction_HasNoKey_AndRefusesToProtect()
    {
        var protector = FiscalKeyProtector.From(Config(), allowDevFallback: false);
        Assert.False(protector.HasKey);
        Assert.Throws<FiscalKeyNotConfiguredException>(() => protector.Protect(Pem, Guid.NewGuid()));
    }

    [Fact]
    public void NoKey_OutsideProduction_UsesTheNamedDevFallback()
    {
        var protector = FiscalKeyProtector.From(Config(), allowDevFallback: true);
        Assert.True(protector.HasKey);
        Assert.StartsWith("fk1.dev.", protector.Protect(Pem, Guid.NewGuid()));
    }

    [Theory]
    [InlineData("not-base64!!")]
    [InlineData("AAAA")]
    public void AMalformedKey_IsRejectedAtStartup(string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => FiscalKeyProtector.From(Config(("PAKO_FISCAL_KEY", value)), allowDevFallback: true));
        Assert.DoesNotContain(value, ex.Message);
    }

    [Theory]
    [InlineData("PAKO_FISCAL_KEY_")]
    [InlineData("PAKO_FISCAL_KEY_THIS_NAME_IS_FAR_TOO_LONG")]
    [InlineData("PAKO_FISCAL_KEY_a-b")]
    [InlineData("PAKO_FISCAL_KEYS")]
    public void StrayConfigNames_AreIgnored_AndCannotCrashStartup(string name)
    {
        var protector = FiscalKeyProtector.From(Config((name, "not-a-key"), ("PAKO_FISCAL_KEY", NewKey())), allowDevFallback: false);
        Assert.StartsWith("fk1.v1.", protector.Protect(Pem, Guid.NewGuid()));
    }

    [Fact]
    public void SeveralKeysWithoutAnActiveOne_AreRejected()
    {
        Assert.Throws<InvalidOperationException>(() => FiscalKeyProtector.From(Config(("PAKO_FISCAL_KEY_A", NewKey()), ("PAKO_FISCAL_KEY_B", NewKey())), allowDevFallback: false));
    }
}

public class AtkOptionsTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void Production_RequiresApplicationIdAndBaseUrl_Neni26_2()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => AtkOptions.From(Config(), strict: true));
        Assert.Contains("ATK_APPLICATION_ID", ex.Message);
        Assert.Contains("ATK_BASE_URL", ex.Message);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    public void Production_RefusesANonNumericApplicationId(string id)
    {
        Assert.Throws<InvalidOperationException>(() => AtkOptions.From(Config(("ATK_APPLICATION_ID", id), ("ATK_BASE_URL", "https://fiskalizimi.atk-ks.org")), strict: true));
    }

    [Theory]
    [InlineData("https://fiskalizimi-test.atk-ks.org")]
    [InlineData("http://fiskalizimi.atk-ks.org")]
    public void Production_RefusesTheTestHostAndPlainHttp_Neni26_2(string url)
    {
        Assert.Throws<InvalidOperationException>(() => AtkOptions.From(Config(("ATK_APPLICATION_ID", "123"), ("ATK_BASE_URL", url)), strict: true));
    }

    [Fact]
    public void Production_AcceptsAValidConfiguration()
    {
        var options = AtkOptions.From(Config(("ATK_APPLICATION_ID", "895741008848"), ("ATK_BASE_URL", "https://fiskalizimi.atk-ks.org")), strict: true);
        Assert.Equal((895741008848UL, "https://fiskalizimi.atk-ks.org/"), (options.ApplicationId, options.BaseUrl.ToString()));
    }

    [Fact]
    public void OutsideProduction_DefaultsToTheTestEnvironment()
    {
        var options = AtkOptions.From(Config(), strict: false);
        Assert.Equal((1UL, AtkOptions.DefaultTestUrl), (options.ApplicationId, options.BaseUrl.ToString()));
    }
}
