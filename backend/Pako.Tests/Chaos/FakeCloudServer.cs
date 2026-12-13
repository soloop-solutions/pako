using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pako.Api.Contracts;

namespace Pako.Tests.Chaos;

internal sealed class FakeCloudServer : IAsyncDisposable
{
    public enum FaultMode
    {
        Normal,
        ApplyThenCloseSocket,
        HoldUntilReleased,
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly WebApplicationFactory<Program> _factory;
    private volatile int _mode;
    private TaskCompletionSource _applied = NewSource();
    private TaskCompletionSource _held = NewSource();
    private TaskCompletionSource _release = NewSource();

    private FakeCloudServer(string connectionString, int port)
    {
        BaseUrl = new Uri($"http://127.0.0.1:{port}/");
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", connectionString);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("BackgroundJobs:Enabled", "false");
            b.ConfigureServices(s => s.AddSingleton<IStartupFilter>(new Faults(this)));
        });
        _factory.UseKestrel(k => k.Listen(IPAddress.Loopback, port));
    }

    public Uri BaseUrl { get; }

    public FaultMode Mode
    {
        get => (FaultMode)_mode;
        set => _mode = (int)value;
    }

    public ConcurrentQueue<SyncEventsRequest> Batches { get; } = new();

    public ConcurrentQueue<SyncEventsResponse> Answers { get; } = new();

    public Task Applied => _applied.Task;

    public Task Held => _held.Task;

    public static FakeCloudServer Start(string connectionString)
    {
        var server = new FakeCloudServer(connectionString, FreePort());
        server._factory.StartServer();
        return server;
    }

    public void Release() => _release.TrySetResult();

    public void Reset()
    {
        Mode = FaultMode.Normal;
        _applied = NewSource();
        _held = NewSource();
        _release = NewSource();
    }

    public async ValueTask DisposeAsync()
    {
        Release();
        await _factory.DisposeAsync();
    }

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

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task HandleAsync(HttpContext context, RequestDelegate next)
    {
        if (!context.Request.Path.StartsWithSegments("/api/sync/events"))
        {
            await next(context);
            return;
        }
        context.Request.EnableBuffering();
        var batch = await JsonSerializer.DeserializeAsync<SyncEventsRequest>(context.Request.Body, Web);
        context.Request.Body.Position = 0;
        if (batch is not null) Batches.Enqueue(batch);

        var mode = Mode;
        if (mode == FaultMode.HoldUntilReleased)
        {
            _held.TrySetResult();
            await _release.Task;
        }

        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        await next(context);
        buffer.Position = 0;
        if (context.Response.StatusCode == StatusCodes.Status200OK)
        {
            var answer = await JsonSerializer.DeserializeAsync<SyncEventsResponse>(buffer, Web);
            if (answer is not null) Answers.Enqueue(answer);
            buffer.Position = 0;
        }

        if (mode == FaultMode.ApplyThenCloseSocket)
        {
            _applied.TrySetResult();
            context.Abort();
            return;
        }
        context.Response.Body = original;
        await buffer.CopyToAsync(original);
    }

    private sealed class Faults(FakeCloudServer server) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, inner) => server.HandleAsync(context, inner));
            next(app);
        };
    }
}
