using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using Sef.Client;

namespace Sef.Local.Tests;

internal sealed class LocalProcess : IAsyncDisposable
{
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(30);

    private readonly FakeAtkServer _atk;
    private readonly string _key;
    private readonly bool _ownsDirectory;
    private readonly ConcurrentQueue<string> _output = new();
    private readonly ConcurrentQueue<string> _raw = new();
    private readonly TimeSpan _startTimeout;
    private Process? _process;
    private HttpClient? _http;

    private LocalProcess(FakeAtkServer atk, string directory, bool ownsDirectory, string token, string key, TimeSpan startTimeout)
    {
        _startTimeout = startTimeout;
        _atk = atk;
        Directory = directory;
        _ownsDirectory = ownsDirectory;
        Token = token;
        _key = key;
    }

    public string Directory { get; }

    public string Token { get; }

    public int Port { get; private set; }

    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public HttpClient Http => _http ?? throw new InvalidOperationException("The process is not running.");

    public SefClient Sef => new(Http);

    public int Pid { get; private set; }

    public string RawOutput => string.Join(Environment.NewLine, _raw);

    public int? ExitCode => _process is { HasExited: true } p ? p.ExitCode : null;

    public string RecentOutput => string.Join(Environment.NewLine, _output.TakeLast(40));

    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    public static async Task<LocalProcess> StartAsync(FakeAtkServer atk, string? directory = null, string? token = null, string? key = null, bool waitHealthy = true,
        TimeSpan? startTimeout = null, Action<LocalProcess>? onCreated = null)
    {
        var ownsDirectory = directory is null;
        var process = new LocalProcess(
            atk,
            directory ?? Path.Combine(Path.GetTempPath(), "sef-local-process-tests", Guid.NewGuid().ToString("N")),
            ownsDirectory,
            token ?? LocalHost.NewToken(),
            key ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            startTimeout ?? TimeSpan.FromSeconds(30));
        onCreated?.Invoke(process);
        try
        {
            await process.LaunchAsync(waitHealthy);
        }
        catch
        {
            await process.DisposeAsync();
            throw;
        }
        return process;
    }

    public Task StartAgainAsync() => LaunchAsync(true);

    public async Task<int> WaitForExitAsync()
    {
        var process = _process ?? throw new InvalidOperationException("The process was never started.");
        using var timeout = new CancellationTokenSource(ExitTimeout);
        await process.WaitForExitAsync(timeout.Token);
        return process.ExitCode;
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
        _http?.Dispose();
        _http = null;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await KillAsync();
        }
        finally
        {
            if (_ownsDirectory)
            {
                try
                {
                    System.IO.Directory.Delete(Directory, true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private async Task LaunchAsync(bool waitHealthy)
    {
        if (_process is not null) throw new InvalidOperationException("The process is already running.");
        Port = FreePort();
        var dll = typeof(LocalProgram).Assembly.Location;
        var info = new ProcessStartInfo("dotnet", $"\"{dll}\"")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var inherited in new[] { "ASPNETCORE_URLS", "ASPNETCORE_HTTP_PORTS", "ASPNETCORE_HTTPS_PORTS", "HTTP_PORTS", "HTTPS_PORTS", "DOTNET_HTTP_PORTS", "DOTNET_HTTPS_PORTS", "DOTNET_ENVIRONMENT" })
        {
            info.Environment.Remove(inherited);
        }
        info.Environment["ASPNETCORE_ENVIRONMENT"] = "Staging";
        info.Environment["ASPNETCORE_URLS"] = BaseUrl;
        info.Environment["SEF_LOCAL_DATA"] = Directory;
        info.Environment["SEF_LOCAL_TOKEN"] = Token;
        info.Environment["SEF_KEY"] = _key;
        info.Environment["SEF_ATK_APPLICATION_ID"] = "77";
        info.Environment["SEF_ATK_BASE_URL"] = _atk.BaseUrl;
        info.Environment["Sef__Jobs__Send__Enabled"] = "true";
        info.Environment["Sef__Jobs__Deadline__Enabled"] = "false";

        var process = Process.Start(info)!;
        process.OutputDataReceived += (_, e) => Capture(e.Data);
        process.ErrorDataReceived += (_, e) => Capture(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;
        Pid = process.Id;

        if (!waitHealthy) return;
        _http = NewClient();
        var deadline = DateTime.UtcNow + _startTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited) throw new InvalidOperationException($"Sef.Local exited with {process.ExitCode} before it was healthy.{Environment.NewLine}{RecentOutput}");
            try
            {
                using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                if ((await _http.GetAsync("/healthz", probe.Token)).IsSuccessStatusCode) return;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
            }
            await Task.Delay(100);
        }
        throw new TimeoutException($"Sef.Local did not answer /healthz within {_startTimeout.TotalSeconds:0.###} s.{Environment.NewLine}{RecentOutput}");
    }

    public HttpClient NewClient()
    {
        var client = new HttpClient { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    private void Capture(string? line)
    {
        if (line is null) return;
        _raw.Enqueue(line);
        while (_raw.Count > 200) _raw.TryDequeue(out _);
        _output.Enqueue(line.Replace(Token, "[token]"));
        while (_output.Count > 200) _output.TryDequeue(out _);
    }
}
