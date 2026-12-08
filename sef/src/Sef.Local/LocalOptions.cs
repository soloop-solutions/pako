using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Sef.Local;

public sealed partial class LocalOptions
{
    public const int ExitUsage = 64;
    public const int ExitLocked = 75;

    public required string DataDirectory { get; init; }

    public required byte[] TokenHash { get; init; }

    public required Guid CredentialId { get; init; }

    public bool Matches(string presented) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(presented)), TokenHash);

    public static bool TryParseToken(string? token, out Guid credentialId)
    {
        credentialId = Guid.Empty;
        if (token is null || !TokenShape().IsMatch(token)) return false;
        return Guid.TryParseExact(token.AsSpan(4, 32), "N", out credentialId);
    }

    public static bool IsLoopbackUrls(string? urls, bool allowPortZero = false)
    {
        if (string.IsNullOrWhiteSpace(urls)) return false;
        return urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).All(u =>
            LoopbackUrl().Match(u) is { Success: true } match && int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) is var port
            && port <= 65535 && (port > 0 || allowPortZero));
    }

    [GeneratedRegex("^sef_[0-9a-f]{32}_[A-Za-z0-9_-]{43}$")]
    private static partial Regex TokenShape();

    [GeneratedRegex(@"^http://127\.0\.0\.1:([0-9]{1,5})/?$")]
    private static partial Regex LoopbackUrl();
}
