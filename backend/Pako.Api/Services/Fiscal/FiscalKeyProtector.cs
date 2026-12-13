using Sef.Core.Keys;

namespace Pako.Api.Services.Fiscal;

public interface IFiscalKeyProtector
{
    string Protect(string privateKeyPem, Guid registerId);
    string Unprotect(string stored, Guid registerId);
    bool IsProtected(string stored);
    string Protect(string plaintext, string purpose, Guid id);
    string Unprotect(string stored, string purpose, Guid id);
}

public sealed class FiscalKeyNotConfiguredException() : InvalidOperationException("PAKO_FISCAL_KEY is not configured.");

public sealed class FiscalKeyUnreadableException(Exception? inner = null) : InvalidOperationException("The stored fiscal key cannot be decrypted.", inner);

public sealed class FiscalKeyProtector : IFiscalKeyProtector
{
    public const string Format = AesGcmKeyStore.Format;
    public const string DevKeyId = AesGcmKeyStore.DevKeyId;
    private const string ConfigPrefix = "PAKO_FISCAL_KEY";

    private readonly AesGcmKeyStore _store;

    private FiscalKeyProtector(AesGcmKeyStore store) => _store = store;

    public FiscalKeyProtector(IReadOnlyDictionary<string, byte[]> keys, string? activeId)
        : this(new AesGcmKeyStore(keys, activeId, ConfigPrefix))
    {
    }

    public bool HasKey => _store.HasKey;

    public static FiscalKeyProtector From(IConfiguration config, bool allowDevFallback) =>
        new(AesGcmKeyStore.From(config, allowDevFallback, ConfigPrefix));

    public bool IsProtected(string stored) => _store.IsProtected(stored);

    public string Protect(string privateKeyPem, Guid registerId) => Protect(privateKeyPem, AesGcmKeyStore.FiscalKeyPurpose, registerId);

    public string Unprotect(string stored, Guid registerId) => Unprotect(stored, AesGcmKeyStore.FiscalKeyPurpose, registerId);

    public string Protect(string plaintext, string purpose, Guid id)
    {
        try
        {
            return _store.Protect(plaintext, purpose, id);
        }
        catch (KeyNotConfiguredException)
        {
            throw new FiscalKeyNotConfiguredException();
        }
    }

    public string Unprotect(string stored, string purpose, Guid id)
    {
        try
        {
            return _store.Unprotect(stored, purpose, id);
        }
        catch (KeyNotConfiguredException)
        {
            throw new FiscalKeyNotConfiguredException();
        }
        catch (KeyUnreadableException ex)
        {
            throw new FiscalKeyUnreadableException(ex.InnerException);
        }
    }
}
