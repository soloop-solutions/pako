using System.Collections.Concurrent;
using System.Diagnostics;

namespace Pako.Tests.Chaos;

internal sealed class PakoApiProcess : IAsyncDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(30);

    private readonly string _connectionString;
    private readonly Uri _cloud;
    private readonly IReadOnlyDictionary<string, string?> _sync;
    private readonly string _dataDirectory;
    private readonly ConcurrentQueue<string> _output = new();
    private Process? _process;

    private PakoApiProcess(string connectionString, Uri cloud, IReadOnlyDictionary<string, string?> sync, string dataDirectory)
    {
        _connectionString = connectionString;
        _cloud = cloud;
        _sync = sync;
        _dataDirectory = dataDirectory;
    }

    public int Port { get; private set; }

    public int Starts { get; private set; }

    public string RecentOutput => string.Join(Environment.NewLine, _output.TakeLast(60));

    public static async Task<PakoApiProcess> StartAsync(string connectionString, Uri cloud, IReadOnlyDictionary<string, string?> sync, string dataDirectory)
    {
        var process = new PakoApiProcess(connectionString, cloud, sync, dataDirectory);
        try
        {
            await process.LaunchAsync();
        }
        catch
        {
            await process.DisposeAsync();
            throw;
        }
        return process;
    }

    public async Task RestartAsync()
    {
        await KillAsync();
        await LaunchAsync();
    }

    public async Task KillAsync()
    {
        var process = _process;
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
        using var timeout = new CancellationTokenSource(ExitTimeout);
        await process.WaitForExitAsync(timeout.Token);
        process.Dispose();
        _process = null;
    }

    public async ValueTask DisposeAsync() => await KillAsync();

    private async Task LaunchAsync()
    {
        if (_process is not null) throw new InvalidOperationException("The home process is already running.");
        Port = FakeCloudServer.FreePort();
        var dll = typeof(Program).Assembly.Location;
        var info = new ProcessStartInfo("dotnet", $"\"{dll}\"")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(dll)!,
        };
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("ASPNETCORE_", StringComparison.Ordinal)
                     || k.StartsWith("DOTNET_", StringComparison.Ordinal) || k.StartsWith("Sync__", StringComparison.Ordinal)
                     || k.StartsWith("ConnectionStrings__", StringComparison.Ordinal)).ToList())
        {
            info.Environment.Remove(key);
        }
        info.Environment["ASPNETCORE_ENVIRONMENT"] = "Testing";
        info.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{Port}";
        info.Environment["ConnectionStrings__Default"] = _connectionString;
        info.Environment["Jwt__Key"] = new string('k', 48);
        info.Environment["Pako__AllowDevFiscalKey"] = "true";
        info.Environment["BackgroundJobs__Enabled"] = "true";
        info.Environment["Desktop__Enabled"] = "true";
        info.Environment["Desktop__LaunchSecret"] = "chaos-launch-secret";
        info.Environment["Desktop__DataDirectory"] = _dataDirectory;
        info.Environment["Sync__CloudUrl"] = _cloud.ToString();
        foreach (var (key, value) in _sync.Where(p => p.Key != "Sync:CloudUrl"))
        {
            info.Environment[key.Replace(":", "__", StringComparison.Ordinal)] = value;
        }

        var process = Process.Start(info)!;
        process.OutputDataReceived += (_, e) => Capture(e.Data);
        process.ErrorDataReceived += (_, e) => Capture(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;
        Starts++;

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{Port}/"), Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTime.UtcNow + StartTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited) throw new InvalidOperationException($"Pako.Api exited with {process.ExitCode} before it was healthy.{Environment.NewLine}{RecentOutput}");
            try
            {
                if ((await http.GetAsync("healthz")).IsSuccessStatusCode) return;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
            }
            await Task.Delay(100);
        }
        throw new TimeoutException($"Pako.Api did not answer /healthz within {StartTimeout.TotalSeconds:0} s.{Environment.NewLine}{RecentOutput}");
    }

    private void Capture(string? line)
    {
        if (line is null) return;
        var token = _sync.TryGetValue("Sync:HomeToken", out var t) ? t : null;
        _output.Enqueue(string.IsNullOrEmpty(token) ? line : line.Replace(token, "[token]", StringComparison.Ordinal));
        while (_output.Count > 400) _output.TryDequeue(out _);
    }
}
