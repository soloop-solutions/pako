using Sef.Core.Keys;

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

    public string Protect(string privateKeyPem, Guid registerId)
    {
        try
        {
            return _store.Protect(privateKeyPem, registerId);
        }
        catch (KeyNotConfiguredException)
        {
            throw new FiscalKeyNotConfiguredException();
        }
    }

    public string Unprotect(string stored, Guid registerId)
    {
        try
        {
            return _store.Unprotect(stored, registerId);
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
