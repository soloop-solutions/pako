namespace Sef.Local;

public sealed record LocalStartupResult(int ExitCode, string? Message, LocalOptions? Options, InstanceLock? Lock)
{
    public static LocalStartupResult Refuse(int code, string message) => new(code, message, null, null);

    public static LocalStartupResult Validate(IConfiguration config, bool requireUrls)
    {
        var dataDirectory = config["SEF_LOCAL_DATA"];
        if (string.IsNullOrWhiteSpace(dataDirectory)) return Refuse(LocalOptions.ExitUsage, "SEF_LOCAL_DATA is required.");

        var token = config["SEF_LOCAL_TOKEN"];
        if (string.IsNullOrWhiteSpace(token)) return Refuse(LocalOptions.ExitUsage, "SEF_LOCAL_TOKEN is required.");
        if (!LocalOptions.TryParseToken(token, out var credentialId)) return Refuse(LocalOptions.ExitUsage, "SEF_LOCAL_TOKEN is malformed.");

        var urls = config["urls"] ?? config["ASPNETCORE_URLS"];
        if (!string.IsNullOrWhiteSpace(urls) || requireUrls)
        {
            if (!LocalOptions.IsLoopbackUrls(urls)) return Refuse(LocalOptions.ExitUsage, "ASPNETCORE_URLS must contain only http://127.0.0.1:<port> addresses.");
        }

        var instanceLock = InstanceLock.TryAcquire(dataDirectory);
        if (instanceLock is null) return Refuse(LocalOptions.ExitLocked, $"Another Sef.Local instance holds {Path.Combine(dataDirectory, "sef.lock")}.");

        var options = new LocalOptions
        {
            DataDirectory = dataDirectory,
            TokenHash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)),
            CredentialId = credentialId,
        };
        return new LocalStartupResult(0, null, options, instanceLock);
    }
}
