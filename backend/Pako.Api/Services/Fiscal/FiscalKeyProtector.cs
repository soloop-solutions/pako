using System.Security.Cryptography;
using System.Text;

namespace Pako.Api.Services.Fiscal;

public interface IFiscalKeyProtector
{
    string Protect(string privateKeyPem, Guid registerId);
    string Unprotect(string stored, Guid registerId);
    bool IsProtected(string stored);
}

public sealed class FiscalKeyNotConfiguredException() : InvalidOperationException("PAKO_FISCAL_KEY is not configured.");

public sealed class FiscalKeyUnreadableException(Exception? inner = null) : InvalidOperationException("The stored fiscal key cannot be decrypted.", inner);

public sealed class FiscalKeyProtector : IFiscalKeyProtector
{
    public const string Format = "fk1";
    public const string DevKeyId = "dev";
    private const string ConfigPrefix = "PAKO_FISCAL_KEY";
    private const string ActiveKey = "PAKO_FISCAL_KEY_ACTIVE";
    private const string DefaultKeyId = "v1";
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly IReadOnlyDictionary<string, byte[]> _keys;
    private readonly string? _activeId;

    public FiscalKeyProtector(IReadOnlyDictionary<string, byte[]> keys, string? activeId)
    {
        if (keys.Count > 0 && (activeId is null || !keys.ContainsKey(activeId)))
        {
            throw new InvalidOperationException("PAKO_FISCAL_KEY_ACTIVE does not name a configured fiscal key.");
        }
        _keys = keys;
        _activeId = activeId;
    }

    public bool HasKey => _activeId is not null;

    public static FiscalKeyProtector From(IConfiguration config, bool allowDevFallback)
    {
        var keys = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in config.AsEnumerable())
        {
            if (string.IsNullOrWhiteSpace(pair.Value)) continue;
            if (!pair.Key.StartsWith(ConfigPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (pair.Key.Equals(ActiveKey, StringComparison.OrdinalIgnoreCase)) continue;
            var id = pair.Key.Equals(ConfigPrefix, StringComparison.OrdinalIgnoreCase)
                ? DefaultKeyId
                : pair.Key.StartsWith(ConfigPrefix + "_", StringComparison.OrdinalIgnoreCase) ? pair.Key[(ConfigPrefix.Length + 1)..].ToLowerInvariant() : null;
            if (id is null || id.Length == 0 || !id.All(char.IsAsciiLetterOrDigit)) continue;
            if (keys.ContainsKey(id)) throw new InvalidOperationException($"Fiscal key '{id}' is configured twice.");
            keys[id] = Parse(pair.Key, pair.Value);
        }

        if (keys.Count == 0)
        {
            if (!allowDevFallback) return new FiscalKeyProtector(keys, null);
            keys[DevKeyId] = SHA256.HashData(Encoding.UTF8.GetBytes("pako-dev-fiscal-key-NOT-FOR-PRODUCTION"));
            return new FiscalKeyProtector(keys, DevKeyId);
        }

        var active = config[ActiveKey]?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(active))
        {
            active = keys.ContainsKey(DefaultKeyId) ? DefaultKeyId : keys.Count == 1 ? keys.Keys.Single() : null;
            if (active is null) throw new InvalidOperationException("PAKO_FISCAL_KEY_ACTIVE is required when several fiscal keys are configured.");
        }
        return new FiscalKeyProtector(keys, active);
    }

    private static byte[] Parse(string name, string value)
    {
        try
        {
            var bytes = Convert.FromBase64String(value.Trim());
            if (bytes.Length == 32) return bytes;
        }
        catch (FormatException)
        {
        }
        throw new InvalidOperationException($"{name} must be a base64-encoded 32-byte key.");
    }

    public bool IsProtected(string stored) => stored.StartsWith(Format + ".", StringComparison.Ordinal);

    public string Protect(string privateKeyPem, Guid registerId)
    {
        if (_activeId is null) throw new FiscalKeyNotConfiguredException();
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var plain = Encoding.UTF8.GetBytes(privateKeyPem);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(_keys[_activeId], TagSize))
        {
            aes.Encrypt(nonce, plain, cipher, tag, Aad(registerId));
        }
        CryptographicOperations.ZeroMemory(plain);
        return string.Join('.', Format, _activeId, Convert.ToBase64String(nonce), Convert.ToBase64String(cipher), Convert.ToBase64String(tag));
    }

    public string Unprotect(string stored, Guid registerId)
    {
        var parts = stored.Split('.');
        if (parts.Length != 5 || parts[0] != Format) throw new FiscalKeyUnreadableException();
        if (_keys.Count == 0) throw new FiscalKeyNotConfiguredException();
        if (!_keys.TryGetValue(parts[1], out var key)) throw new FiscalKeyUnreadableException();
        try
        {
            var nonce = Convert.FromBase64String(parts[2]);
            var cipher = Convert.FromBase64String(parts[3]);
            var tag = Convert.FromBase64String(parts[4]);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipher, tag, plain, Aad(registerId));
            var pem = Encoding.UTF8.GetString(plain);
            CryptographicOperations.ZeroMemory(plain);
            return pem;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            throw new FiscalKeyUnreadableException(ex);
        }
    }

    private static byte[] Aad(Guid registerId) => Encoding.UTF8.GetBytes("pako-fiscal-key:" + registerId.ToString("D"));
}
