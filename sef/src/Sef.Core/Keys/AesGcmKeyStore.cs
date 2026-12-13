using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Sef.Core.Keys;

public sealed class AesGcmKeyStore : IKeyStore
{
    public const string Format = "fk1";
    public const string DevKeyId = "dev";
    private const string DefaultKeyId = "v1";
    private static readonly Regex KeyIdPattern = new("^[A-Za-z0-9]{1,16}$", RegexOptions.Compiled);
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly IReadOnlyDictionary<string, byte[]> _keys;
    private readonly string? _activeId;
    private readonly string _envPrefix;

    public AesGcmKeyStore(IReadOnlyDictionary<string, byte[]> keys, string? activeId, string envPrefix)
    {
        if (keys.Count > 0 && (activeId is null || !keys.ContainsKey(activeId)))
        {
            throw new InvalidOperationException($"{envPrefix}_ACTIVE does not name a configured fiscal key.");
        }
        _keys = keys;
        _activeId = activeId;
        _envPrefix = envPrefix;
    }

    public bool HasKey => _activeId is not null;

    public static AesGcmKeyStore From(IConfiguration config, bool allowDevFallback, string envPrefix)
    {
        var keys = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in config.AsEnumerable())
        {
            if (string.IsNullOrWhiteSpace(pair.Value)) continue;
            string? id;
            if (pair.Key.Equals(envPrefix, StringComparison.OrdinalIgnoreCase)) id = DefaultKeyId;
            else if (pair.Key.StartsWith(envPrefix + "_", StringComparison.OrdinalIgnoreCase)) id = pair.Key[(envPrefix.Length + 1)..].ToLowerInvariant();
            else continue;
            if (id == "active" || !KeyIdPattern.IsMatch(id)) continue;
            if (keys.ContainsKey(id)) throw new InvalidOperationException($"Fiscal key '{id}' is configured twice.");
            keys[id] = Parse(pair.Key, pair.Value);
        }

        if (keys.Count == 0)
        {
            if (!allowDevFallback) return new AesGcmKeyStore(keys, null, envPrefix);
            keys[DevKeyId] = SHA256.HashData(Encoding.UTF8.GetBytes("pako-dev-fiscal-key-NOT-FOR-PRODUCTION"));
            return new AesGcmKeyStore(keys, DevKeyId, envPrefix);
        }

        var active = config[envPrefix + "_ACTIVE"]?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(active))
        {
            active = keys.ContainsKey(DefaultKeyId) ? DefaultKeyId : keys.Count == 1 ? keys.Keys.Single() : null;
            if (active is null) throw new InvalidOperationException($"{envPrefix}_ACTIVE is required when several fiscal keys are configured.");
        }
        return new AesGcmKeyStore(keys, active, envPrefix);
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

    public string? KeyIdOf(string stored)
    {
        var parts = stored.Split('.');
        return parts.Length == 5 && parts[0] == Format && KeyIdPattern.IsMatch(parts[1]) ? parts[1] : null;
    }

    public bool HasKeyId(string keyId) => _keys.ContainsKey(keyId);

    public const string FiscalKeyPurpose = "pako-fiscal-key";

    public string Protect(string privateKeyPem, Guid registerId) => Protect(privateKeyPem, FiscalKeyPurpose, registerId);

    public string Unprotect(string stored, Guid registerId) => Unprotect(stored, FiscalKeyPurpose, registerId);

    public string Protect(string plaintext, string purpose, Guid id)
    {
        if (_activeId is null) throw new KeyNotConfiguredException(_envPrefix);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(_keys[_activeId], TagSize))
        {
            aes.Encrypt(nonce, plain, cipher, tag, Aad(purpose, id));
        }
        CryptographicOperations.ZeroMemory(plain);
        return string.Join('.', Format, _activeId, Convert.ToBase64String(nonce), Convert.ToBase64String(cipher), Convert.ToBase64String(tag));
    }

    public string Unprotect(string stored, string purpose, Guid id)
    {
        var parts = stored.Split('.');
        if (parts.Length != 5 || parts[0] != Format) throw new KeyUnreadableException();
        if (_keys.Count == 0) throw new KeyNotConfiguredException(_envPrefix);
        if (!_keys.TryGetValue(parts[1], out var key)) throw new KeyUnreadableException();
        try
        {
            var nonce = Convert.FromBase64String(parts[2]);
            var cipher = Convert.FromBase64String(parts[3]);
            var tag = Convert.FromBase64String(parts[4]);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipher, tag, plain, Aad(purpose, id));
            var pem = Encoding.UTF8.GetString(plain);
            CryptographicOperations.ZeroMemory(plain);
            return pem;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            throw new KeyUnreadableException(ex);
        }
    }

    private static byte[] Aad(string purpose, Guid id) => Encoding.UTF8.GetBytes(purpose + ":" + id.ToString("D"));
}
