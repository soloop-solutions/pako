using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Sef.Local.Tests;

internal sealed class AtkHold
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Entered => _entered.Task;

    internal Task Released => _release.Task;

    internal void Enter() => _entered.TrySetResult();

    public void Release() => _release.TrySetResult();
}

internal sealed class FakeAtkServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly X509Certificate2 _ca;
    private readonly ConcurrentDictionary<string, int> _sendsByDetails = new();
    private int _sends;
    private int _transaction = 5000;
    private AtkHold? _armed;

    private FakeAtkServer(WebApplication app, X509Certificate2 ca, int port)
    {
        _app = app;
        _ca = ca;
        Port = port;
    }

    public int Port { get; }

    public string BaseUrl => $"http://127.0.0.1:{Port}/";

    public int Sends => _sends;

    public int SendsFor(string details) => _sendsByDetails.GetValueOrDefault(details);

    public AtkHold HoldNext()
    {
        var hold = new AtkHold();
        Volatile.Write(ref _armed, hold);
        return hold;
    }

    public static async Task<FakeAtkServer> StartAsync()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=ATK Process Test CA", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var self = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddYears(10));
        var ca = X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);

        var port = LocalProcess.FreePort();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = builder.Build();
        var server = new FakeAtkServer(app, ca, port);

        app.MapPost("/ca/verify/{nui}", (HttpContext context) => context.Response.WriteAsJsonAsync(new { business_name = "Market Co", verification_code = "123456" }));
        app.MapPost("/ca/signcsr", (HttpContext context) => server.SignCsr(context));
        app.MapPost("/pos/coupon", (HttpContext context) => server.PosCoupon(context));

        await app.StartAsync();
        return server;
    }

    private async Task SignCsr(HttpContext context)
    {
        using var body = await JsonDocument.ParseAsync(context.Request.Body);
        var csr = CertificateRequest.LoadSigningRequestPem(body.RootElement.GetProperty("csr").GetString()!, HashAlgorithmName.SHA256);
        using var leaf = csr.Create(_ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2), RandomNumberGenerator.GetBytes(8));
        await context.Response.WriteAsJsonAsync(new { signed_certificate = leaf.ExportCertificatePem() });
    }

    private async Task PosCoupon(HttpContext context)
    {
        using var body = await JsonDocument.ParseAsync(context.Request.Body);
        var details = body.RootElement.GetProperty("details").GetString()!;
        _sendsByDetails.AddOrUpdate(details, 1, (_, n) => n + 1);
        Interlocked.Increment(ref _sends);

        var hold = Interlocked.Exchange(ref _armed, null);
        if (hold is not null)
        {
            hold.Enter();
            try
            {
                await hold.Released.WaitAsync(context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                context.Abort();
                return;
            }
        }
        await context.Response.WriteAsJsonAsync(new { message = "ok", transaction_id = Interlocked.Increment(ref _transaction) });
    }

    public async ValueTask DisposeAsync()
    {
        Volatile.Read(ref _armed)?.Release();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await _app.StopAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
        }
        await _app.DisposeAsync();
        _ca.Dispose();
    }
}
