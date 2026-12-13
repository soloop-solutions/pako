namespace Sef.Local;

public static class LocalThreadPool
{
    public const int MinimumWorkers = 64;

    public static int EnsureMinimum(int workers = MinimumWorkers)
    {
        ThreadPool.GetMinThreads(out var current, out var io);
        if (current < workers) ThreadPool.SetMinThreads(workers, io);
        ThreadPool.GetMinThreads(out current, out _);
        return current;
    }
}

public sealed record LocalStartupResult(int ExitCode, string? Message, LocalOptions? Options, InstanceLock? Lock)
{
    private static readonly string[] PortKeys =
        ["HTTP_PORTS", "HTTPS_PORTS", "ASPNETCORE_HTTP_PORTS", "ASPNETCORE_HTTPS_PORTS", "DOTNET_HTTP_PORTS", "DOTNET_HTTPS_PORTS"];

    public static LocalStartupResult Refuse(int code, string message) => new(code, message, null, null);

    public static LocalStartupResult Validate(IConfiguration config, bool allowPortZero = false)
    {
        var dataDirectory = config["SEF_LOCAL_DATA"];
        if (string.IsNullOrWhiteSpace(dataDirectory)) return Refuse(LocalOptions.ExitUsage, "SEF_LOCAL_DATA is required.");
        if (!Path.IsPathFullyQualified(dataDirectory)) return Refuse(LocalOptions.ExitUsage, "SEF_LOCAL_DATA must be a fully qualified path.");

        var token = config["SEF_LOCAL_TOKEN"];
        if (string.IsNullOrWhiteSpace(token)) return Refuse(LocalOptions.ExitUsage, "SEF_LOCAL_TOKEN is required.");
        if (!LocalOptions.TryParseToken(token, out var credentialId)) return Refuse(LocalOptions.ExitUsage, "SEF_LOCAL_TOKEN is malformed.");

        var urls = config["urls"] ?? config["ASPNETCORE_URLS"];
        if (!LocalOptions.IsLoopbackUrls(urls, allowPortZero)) return Refuse(LocalOptions.ExitUsage, "ASPNETCORE_URLS must contain only http://127.0.0.1:<port> addresses.");

        if (config.GetSection("Kestrel:Endpoints").GetChildren().Any())
        {
            return Refuse(LocalOptions.ExitUsage, "Kestrel:Endpoints is not allowed; Sef.Local listens only on ASPNETCORE_URLS.");
        }
        foreach (var key in PortKeys)
        {
            if (!string.IsNullOrWhiteSpace(config[key])) return Refuse(LocalOptions.ExitUsage, $"{key} is not allowed; Sef.Local listens only on ASPNETCORE_URLS.");
        }

        InstanceLock? instanceLock;
        try
        {
            instanceLock = InstanceLock.TryAcquire(dataDirectory);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or NotSupportedException or IOException)
        {
            return Refuse(LocalOptions.ExitUsage, $"SEF_LOCAL_DATA cannot be used: {ex.GetType().Name}.");
        }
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
