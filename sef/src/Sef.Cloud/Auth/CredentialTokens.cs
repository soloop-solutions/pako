using System.Security.Cryptography;
using System.Text;
using Sef.Core.Store;

namespace Sef.Cloud.Auth;

public static class CredentialTokens
{
    private const string Prefix = "sef_";
    private const int IdLength = 32;
    private const int SecretBytes = 32;
    private const int SecretLength = 43;
    private const int TokenLength = 4 + IdLength + 1 + SecretLength;
    private static readonly byte[] Unmatchable = new byte[SHA256.HashSizeInBytes];

    public static (SefApiCredential Credential, string Token) Create(Guid tenantId, Guid? registerId, DateTime createdAt)
    {
        var id = Guid.NewGuid();
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(SecretBytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var token = $"{Prefix}{id:N}_{secret}";
        var credential = new SefApiCredential
        {
            Id = id, TenantId = tenantId, RegisterId = registerId, KeyHash = Hash(token), CreatedAt = createdAt,
        };
        return (credential, token);
    }

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static bool TryParseId(string token, out Guid id)
    {
        id = Guid.Empty;
        if (token.Length != TokenLength || !token.StartsWith(Prefix, StringComparison.Ordinal) || token[Prefix.Length + IdLength] != '_') return false;
        var idText = token.AsSpan(Prefix.Length, IdLength);
        foreach (var c in idText)
        {
            if (!char.IsAsciiHexDigitLower(c) && !char.IsAsciiDigit(c)) return false;
        }
        foreach (var c in token.AsSpan(Prefix.Length + IdLength + 1))
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_') return false;
        }
        return Guid.TryParseExact(idText, "N", out id);
    }

    public static bool Verify(string token, string? storedHash)
    {
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        var stored = Unmatchable;
        var known = false;
        if (storedHash is { Length: SHA256.HashSizeInBytes * 2 })
        {
            try
            {
                stored = Convert.FromHexString(storedHash);
                known = true;
            }
            catch (FormatException)
            {
            }
        }
        return CryptographicOperations.FixedTimeEquals(presented, stored) && known;
    }
}
