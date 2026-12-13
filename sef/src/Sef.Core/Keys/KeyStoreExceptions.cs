namespace Sef.Core.Keys;

public sealed class KeyNotConfiguredException(string envPrefix) : InvalidOperationException($"{envPrefix} is not configured.");

public sealed class KeyUnreadableException(Exception? inner = null) : InvalidOperationException("The stored fiscal key cannot be decrypted.", inner);
