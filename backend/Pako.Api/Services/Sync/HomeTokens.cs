using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Pako.Api.Services.Sync;

public static partial class HomeTokens
{
    private const string Prefix = "pkh_";

    [GeneratedRegex("^pkh_[0-9a-f]{32}_[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();

    public static (string Token, string Hash) Generate()
    {
        var token = $"{Prefix}{Guid.NewGuid():N}_{Base64Url(RandomNumberGenerator.GetBytes(32))}";
        return (token, Hash(token));
    }

    public static bool IsWellFormed(string? token) => token is not null && Shape().IsMatch(token);

    public static Guid CredentialId(string token) => Guid.ParseExact(token.AsSpan(Prefix.Length, 32), "N");

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public static bool Matches(string token, string storedHash) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(token)), Encoding.ASCII.GetBytes(storedHash));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
