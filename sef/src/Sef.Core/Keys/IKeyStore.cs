namespace Sef.Core.Keys;

public interface IKeyStore
{
    bool HasKey { get; }
    string Protect(string privateKeyPem, Guid registerId);
    string Unprotect(string stored, Guid registerId);
    bool IsProtected(string stored);
    string? KeyIdOf(string stored);
    bool HasKeyId(string keyId);
}
