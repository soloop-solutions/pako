namespace Sef.Local;

public sealed class InstanceLock : IDisposable
{
    private FileStream? _stream;

    private InstanceLock(FileStream stream)
    {
        _stream = stream;
    }

    public static InstanceLock? TryAcquire(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        try
        {
            return new InstanceLock(new FileStream(Path.Combine(dataDirectory, "sef.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException ex) when (IsSharingViolation(ex))
        {
            return null;
        }
    }

    private static bool IsSharingViolation(IOException ex)
    {
        if (ex is DirectoryNotFoundException or PathTooLongException or FileNotFoundException) return false;
        if (OperatingSystem.IsWindows()) return (ex.HResult & 0xFFFF) is 32 or 33;
        return ex.HResult == (OperatingSystem.IsLinux() ? 11 : 35);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _stream, null)?.Dispose();
    }
}

public sealed class InstanceLockRelease(InstanceLock instanceLock, IHostApplicationLifetime lifetime) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        lifetime.ApplicationStopped.Register(instanceLock.Dispose);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
