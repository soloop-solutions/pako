using Microsoft.Extensions.Configuration;
using Sef.Core.Keys;

namespace Sef.Tests;

public class KeyStoreTests
{
    private const string Prefix = "SEF_KEY";
    private const string Pem = "-----BEGIN EC PRIVATE KEY-----\nMHcCAQEE\n-----END EC PRIVATE KEY-----";

    private static string NewKey() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private static AesGcmKeyStore Store(bool allowDevFallback, params (string Key, string Value)[] values) =>
        AesGcmKeyStore.From(Config(values), allowDevFallback, Prefix);

    [Fact]
    public void Protect_RoundTrips_AndTheBlobHoldsNoPlaintext()
    {
        var store = Store(false, ("SEF_KEY", NewKey()));
        var register = Guid.NewGuid();
        var blob = store.Protect(Pem, register);
        Assert.StartsWith("fk1.v1.", blob);
        Assert.DoesNotContain("PRIVATE KEY", blob);
        Assert.True(store.IsProtected(blob));
        Assert.False(store.IsProtected(Pem));
        Assert.Equal(Pem, store.Unprotect(blob, register));
        Assert.NotEqual(blob, store.Protect(Pem, register));
    }

    [Fact]
    public void KeyIdOf_ReadsTheBlobsKeyId_AndHasKeyId_ReportsLoadedKeys()
    {
        var store = Store(false, ("SEF_KEY", NewKey()), ("SEF_KEY_V2", NewKey()), ("SEF_KEY_ACTIVE", "v2"));
        var blob = store.Protect(Pem, Guid.NewGuid());
        Assert.Equal("v2", store.KeyIdOf(blob));
        Assert.True(store.HasKeyId("v1"));
        Assert.True(store.HasKeyId("v2"));
        Assert.False(store.HasKeyId("v9"));
        Assert.Null(store.KeyIdOf(Pem));
        Assert.Null(store.KeyIdOf("fk1.bad-id!.a.b.c"));
        Assert.Null(store.KeyIdOf("fk1.v1.a.b"));
        Assert.False(Store(false).HasKeyId("v1"));
    }

    [Fact]
    public void Unprotect_RefusesABlobMovedToAnotherRegister()
    {
        var store = Store(false, ("SEF_KEY", NewKey()));
        var blob = store.Protect(Pem, Guid.NewGuid());
        Assert.Throws<KeyUnreadableException>(() => store.Unprotect(blob, Guid.NewGuid()));
    }

    [Fact]
    public void Unprotect_RefusesATamperedBlob()
    {
        var store = Store(false, ("SEF_KEY", NewKey()));
        var register = Guid.NewGuid();
        var parts = store.Protect(Pem, register).Split('.');
        var cipher = Convert.FromBase64String(parts[3]);
        cipher[0] ^= 1;
        parts[3] = Convert.ToBase64String(cipher);
        Assert.Throws<KeyUnreadableException>(() => store.Unprotect(string.Join('.', parts), register));
        Assert.Throws<KeyUnreadableException>(() => store.Unprotect(Pem, register));
    }

    [Fact]
    public void WrongMasterKey_CannotDecrypt()
    {
        var register = Guid.NewGuid();
        var blob = Store(false, ("SEF_KEY", NewKey())).Protect(Pem, register);
        Assert.Throws<KeyUnreadableException>(() => Store(false, ("SEF_KEY", NewKey())).Unprotect(blob, register));
    }

    [Fact]
    public void Rotation_OldBlobsStayReadable_AndNewOnesUseTheActiveKey()
    {
        var k1 = NewKey();
        var register = Guid.NewGuid();
        var old = Store(false, ("SEF_KEY_V1", k1)).Protect(Pem, register);
        Assert.StartsWith("fk1.v1.", old);

        var rotated = Store(false, ("SEF_KEY_V1", k1), ("SEF_KEY_V2", NewKey()), ("SEF_KEY_ACTIVE", "v2"));
        Assert.Equal(Pem, rotated.Unprotect(old, register));
        Assert.StartsWith("fk1.v2.", rotated.Protect(Pem, register));
    }

    [Fact]
    public void SeveralKeys_WithoutActive_DefaultToV1()
    {
        var store = Store(false, ("SEF_KEY_V1", NewKey()), ("SEF_KEY_V2", NewKey()));
        Assert.StartsWith("fk1.v1.", store.Protect(Pem, Guid.NewGuid()));
    }

    [Fact]
    public void SeveralKeys_NoneV1_WithoutActive_AreRejected()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Store(false, ("SEF_KEY_A", NewKey()), ("SEF_KEY_B", NewKey())));
        Assert.Contains("SEF_KEY_ACTIVE", ex.Message);
    }

    [Fact]
    public void Active_NamingAnUnconfiguredKey_IsRejected()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Store(false, ("SEF_KEY_V1", NewKey()), ("SEF_KEY_ACTIVE", "v9")));
        Assert.Contains("SEF_KEY_ACTIVE", ex.Message);
    }

    [Fact]
    public void TheSameKeyConfiguredTwice_IsRejected()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Store(false, ("SEF_KEY", NewKey()), ("SEF_KEY_V1", NewKey())));
        Assert.Contains("configured twice", ex.Message);
    }

    [Fact]
    public void NoKey_WithoutFallback_HasNoKey_AndRefusesToProtect()
    {
        var store = Store(false);
        Assert.False(store.HasKey);
        var ex = Assert.Throws<KeyNotConfiguredException>(() => store.Protect(Pem, Guid.NewGuid()));
        Assert.Equal("SEF_KEY is not configured.", ex.Message);
    }

    [Fact]
    public void NoKey_WithFallback_UsesTheNamedDevKey()
    {
        var store = Store(true);
        Assert.True(store.HasKey);
        Assert.StartsWith("fk1.dev.", store.Protect(Pem, Guid.NewGuid()));
    }

    [Fact]
    public void AConfiguredKey_DisablesTheDevFallback()
    {
        var store = Store(true, ("SEF_KEY", NewKey()));
        Assert.StartsWith("fk1.v1.", store.Protect(Pem, Guid.NewGuid()));
    }

    [Fact]
    public void OtherPrefixes_AreIgnored()
    {
        var store = Store(false, ("PAKO_FISCAL_KEY", NewKey()));
        Assert.False(store.HasKey);
    }

    [Theory]
    [InlineData("not-base64!!")]
    [InlineData("AAAA")]
    public void AMalformedKey_IsRejectedAtStartup(string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Store(true, ("SEF_KEY", value)));
        Assert.DoesNotContain(value, ex.Message);
    }

    [Theory]
    [InlineData("SEF_KEY_")]
    [InlineData("SEF_KEY_THIS_NAME_IS_FAR_TOO_LONG")]
    [InlineData("SEF_KEY_a-b")]
    [InlineData("SEF_KEYS")]
    public void StrayConfigNames_AreIgnored(string name)
    {
        var store = Store(false, (name, "not-a-key"), ("SEF_KEY", NewKey()));
        Assert.StartsWith("fk1.v1.", store.Protect(Pem, Guid.NewGuid()));
    }

    [Fact]
    public void ABlobFromTheOriginalPakoProtector_StillUnprotects()
    {
        var key = Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
        const string blob = "fk1.v1.KDhAoGsH3CmDTbuJ.eE8Vz2XwaEILrJrpJPcvxsEMcfpn44c82L5WEktRC+wDk/qHgb96rhsOg8JCQV0tvRbDEa7DB6mJr/M6pkkCH5/JJVg=.ITzHtaGSIPECPGX1g1OZrQ==";
        var register = Guid.Parse("3f2b8c1e-5d4a-4e7b-9a6c-1b2d3e4f5a6b");
        Assert.Equal(Pem, Store(false, ("SEF_KEY", key)).Unprotect(blob, register));
        Assert.Equal(Pem, AesGcmKeyStore.From(Config(("PAKO_FISCAL_KEY", key)), false, "PAKO_FISCAL_KEY").Unprotect(blob, register));
    }

    [Fact]
    public void PurposeOverload_RoundTrips_AndWrongIdOrPurposeFails()
    {
        var store = Store(false, ("SEF_KEY", NewKey()));
        var company = Guid.NewGuid();
        var token = "credential-" + Guid.NewGuid().ToString("N") + "-secret";
        var blob = store.Protect(token, "pako-sef-credential", company);
        Assert.StartsWith("fk1.v1.", blob);
        Assert.DoesNotContain("secret", blob);
        Assert.Equal(token, store.Unprotect(blob, "pako-sef-credential", company));
        Assert.Throws<KeyUnreadableException>(() => store.Unprotect(blob, "pako-sef-credential", Guid.NewGuid()));
        Assert.Throws<KeyUnreadableException>(() => store.Unprotect(blob, "pako-fiscal-key", company));
        Assert.Throws<KeyUnreadableException>(() => store.Unprotect(blob, company));
        Assert.Throws<KeyUnreadableException>(() => store.Unprotect(store.Protect(Pem, company), "pako-sef-credential", company));
    }

    [Fact]
    public void LegacyOverload_StillUnprotectsFrozenBlob()
    {
        var key = Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
        const string blob = "fk1.v1.KDhAoGsH3CmDTbuJ.eE8Vz2XwaEILrJrpJPcvxsEMcfpn44c82L5WEktRC+wDk/qHgb96rhsOg8JCQV0tvRbDEa7DB6mJr/M6pkkCH5/JJVg=.ITzHtaGSIPECPGX1g1OZrQ==";
        var register = Guid.Parse("3f2b8c1e-5d4a-4e7b-9a6c-1b2d3e4f5a6b");
        var store = Store(false, ("SEF_KEY", key));
        Assert.Equal(Pem, store.Unprotect(blob, register));
        Assert.Equal(Pem, store.Unprotect(blob, "pako-fiscal-key", register));
        Assert.Equal(Pem, store.Unprotect(store.Protect(Pem, register), "pako-fiscal-key", register));
        Assert.Equal(Pem, store.Unprotect(store.Protect(Pem, "pako-fiscal-key", register), register));
    }
}
