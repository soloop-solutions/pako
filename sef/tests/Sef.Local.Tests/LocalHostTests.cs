using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sef.Client;
using Sef.Contracts;
using Sef.Core.Store;
using Sef.Local.Data;

namespace Sef.Local.Tests;

public class LocalHostTests
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    private static IssueCouponRequest Sale(Guid registerId, string key) => new(
        key, registerId, CouponKind.Sale, DateTimeOffset.UtcNow, "operator-1",
        [new IssueLine("Kafe", 2m, 1.50m, 3.00m, "E", "TT", "ITEM-001", "cope")],
        [new IssuePayment(PaymentKind.Cash, 3.00m)], null, 0m);

    private static async Task<ProblemResponse> Problem(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ProblemResponse>(Json))!;
    }

    private static string TempDirectory() => Path.Combine(Path.GetTempPath(), "sef-local-host-tests", Guid.NewGuid().ToString("N"));

    private static LocalStartupResult ValidateWith(params (string Key, string Value)[] settings)
    {
        var data = new Dictionary<string, string?> { ["SEF_LOCAL_DATA"] = TempDirectory(), ["SEF_LOCAL_TOKEN"] = LocalHost.NewToken() };
        foreach (var (key, value) in settings) data[key] = value;
        return LocalStartupResult.Validate(new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .Add(new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = data }).Build());
    }

    private static string[] Args(string directory, string? token, params string[] more)
    {
        var args = new List<string> { "--environment", "Testing", $"--SEF_LOCAL_DATA={directory}" };
        if (token is not null) args.Add($"--SEF_LOCAL_TOKEN={token}");
        args.AddRange(more);
        return args.ToArray();
    }

    [Fact]
    public void ThreadPool_RaisedToFloor_NeverLowered()
    {
        ThreadPool.GetMinThreads(out var workers, out var io);
        try
        {
            Assert.True(LocalThreadPool.EnsureMinimum() >= LocalThreadPool.MinimumWorkers);
            ThreadPool.SetMinThreads(LocalThreadPool.MinimumWorkers + 16, io);
            Assert.Equal(LocalThreadPool.MinimumWorkers + 16, LocalThreadPool.EnsureMinimum());
        }
        finally
        {
            ThreadPool.SetMinThreads(Math.Max(workers, LocalThreadPool.MinimumWorkers), io);
        }
    }

    [Fact]
    public async Task Auth_WrongToken_401()
    {
        await using var host = await LocalHost.StartAsync();

        var wrong = host.ClientWithToken(LocalHost.NewToken());
        var malformed = host.ClientWithToken("nonsense");
        var anonymous = host.ClientWithToken(null);

        foreach (var client in new[] { wrong, malformed, anonymous })
        {
            Assert.Equal(ProblemCodes.Unauthorized, (await Problem(await client.GetAsync("/v1/tenant"), HttpStatusCode.Unauthorized)).Code);
        }
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/v1/tenant")).StatusCode);
        var tenant = await host.Client.GetFromJsonAsync<TenantResponse>("/v1/tenant", Json);
        Assert.Equal(host.TenantId, tenant!.TenantId);
        Assert.Null(tenant.RegisterId);
    }

    [Fact]
    public async Task Anonymous_AnyV1Route_401()
    {
        await using var host = await LocalHost.StartAsync(bind: false);
        using var anonymous = host.ClientWithToken(null);
        var document = JsonNode.Parse(await anonymous.GetStringAsync("/openapi/v1.json"))!;

        var checkedRoutes = 0;
        foreach (var (path, item) in document["paths"]!.AsObject())
        {
            foreach (var (method, _) in item!.AsObject())
            {
                var url = path.Replace("{idempotencyKey}", "k").Replace("{id}", Guid.NewGuid().ToString());
                using var request = new HttpRequestMessage(new HttpMethod(method.ToUpperInvariant()), url);
                if (method is "post" or "put") request.Content = JsonContent.Create(new { });
                using var response = await anonymous.SendAsync(request);
                Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{method.ToUpperInvariant()} {path} answered {(int)response.StatusCode}");
                checkedRoutes++;
            }
        }
        Assert.True(checkedRoutes >= 13);
        Assert.Contains(document["paths"]!.AsObject(), p => p.Key == "/v1/local/tenant");
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/healthz")).StatusCode);

        var endpoints = host.Services.GetServices<EndpointDataSource>().SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
        var open = endpoints.Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null).Select(e => e.RoutePattern.RawText).Order().ToList();
        Assert.Equal(["/healthz", "/openapi/{documentName}.json"], open);
        var mapped = endpoints.Select(e => "/" + e.RoutePattern.RawText!.TrimStart('/')).Where(t => t.StartsWith("/v1", StringComparison.Ordinal))
            .Select(t => System.Text.RegularExpressions.Regex.Replace(t, @"\{(\w+)[:?][^}]*\}", "{$1}")).ToHashSet();
        Assert.Equal(mapped, document["paths"]!.AsObject().Select(p => p.Key).ToHashSet());
    }

    [Fact]
    public async Task Unbound_Issue_409_TenantUnbound()
    {
        await using var host = await LocalHost.StartAsync(bind: false);

        var issue = await host.Client.PostAsJsonAsync("/v1/coupons", Sale(Guid.NewGuid(), "k"), Json);
        Assert.Equal(ProblemCodes.TenantUnbound, (await Problem(issue, HttpStatusCode.Conflict)).Code);
        foreach (var path in new[] { "/v1/registers", "/v1/outbox/status", "/v1/coupons/rejected" })
        {
            Assert.Equal(ProblemCodes.TenantUnbound, (await Problem(await host.Client.GetAsync(path), HttpStatusCode.Conflict)).Code);
        }

        var tenant = await host.Client.GetFromJsonAsync<TenantResponse>("/v1/tenant", Json);
        Assert.Equal(Guid.Empty, tenant!.TenantId);

        var bound = await host.Client.PutAsJsonAsync("/v1/local/tenant", new LocalTenantRequest(Guid.NewGuid()), Json);
        Assert.Equal(HttpStatusCode.OK, bound.StatusCode);
    }

    [Fact]
    public async Task Bind_SameTenantTwice_Ok_OtherTenant_409_TenantTaken()
    {
        await using var host = await LocalHost.StartAsync(bind: false);
        var tenant = Guid.NewGuid();

        var first = await host.Client.PutAsJsonAsync("/v1/local/tenant", new LocalTenantRequest(tenant), Json);
        var again = await host.Client.PutAsJsonAsync("/v1/local/tenant", new LocalTenantRequest(tenant), Json);
        var other = await host.Client.PutAsJsonAsync("/v1/local/tenant", new LocalTenantRequest(Guid.NewGuid()), Json);
        var empty = await host.Client.PutAsJsonAsync("/v1/local/tenant", new LocalTenantRequest(Guid.Empty), Json);

        Assert.Equal(tenant, (await first.Content.ReadFromJsonAsync<TenantResponse>(Json))!.TenantId);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(ProblemCodes.TenantTaken, (await Problem(other, HttpStatusCode.Conflict)).Code);
        Assert.Equal(ProblemCodes.Validation, (await Problem(empty, HttpStatusCode.BadRequest)).Code);
        Assert.Equal(tenant, (await host.Client.GetFromJsonAsync<TenantResponse>("/v1/tenant", Json))!.TenantId);
        Assert.Single(await host.WithStoreAsync(db => db.AuditEvents.AsNoTracking().ToListAsync()));
    }

    [Fact]
    public async Task Bind_Audited_ChainVerifies()
    {
        await using var host = await LocalHost.StartAsync(bind: false);
        var tenant = Guid.NewGuid();

        await host.Client.PutAsJsonAsync("/v1/local/tenant", new LocalTenantRequest(tenant), Json);
        await host.Client.PutAsJsonAsync("/v1/local/tenant", new LocalTenantRequest(Guid.NewGuid()), Json);

        var events = await host.WithStoreAsync(db => db.AuditEvents.AsNoTracking().ToListAsync());
        var broken = await host.WithStoreAsync(db => AuditChain.VerifyAsync(db, tenant, CancellationToken.None));
        var settings = await host.WithStoreAsync(async db => await ((LocalDbContext)db).Settings.AsNoTracking().SingleAsync());
        var audit = Assert.Single(events);
        Assert.Equal((AuditKinds.TenantBound, tenant, 1L), (audit.Kind, audit.TenantId, audit.Sequence));
        Assert.NotNull(audit.CredentialId);
        Assert.Null(broken);
        Assert.Equal(tenant, settings.TenantId);
        Assert.NotNull(settings.BoundAt);
    }

    [Theory]
    [InlineData("http://0.0.0.0:5099")]
    [InlineData("http://localhost:5099")]
    [InlineData("https://127.0.0.1:5099")]
    [InlineData("http://127.0.0.1:5099;http://10.0.0.5:5100")]
    [InlineData("http://[::1]:5099")]
    public async Task NonLoopbackUrl_RefusesToStart(string urls)
    {
        var directory = TempDirectory();

        var exit = await LocalProgram.Main(Args(directory, LocalHost.NewToken(), "--urls", urls));

        Assert.Equal(64, exit);
        Assert.False(File.Exists(Path.Combine(directory, "sef.lock")));
    }

    [Fact]
    public async Task NoUrls_RefusesToStart()
    {
        var exit = await LocalProgram.Main(["--environment", "Testing", $"--SEF_LOCAL_DATA={TempDirectory()}", $"--SEF_LOCAL_TOKEN={LocalHost.NewToken()}"]);

        Assert.Equal(64, exit);
    }

    [Fact]
    public async Task Kestrel_EndpointOverride_Refused()
    {
        var directory = TempDirectory();

        var exit = await LocalProgram.Main(Args(directory, LocalHost.NewToken(), "--urls", "http://127.0.0.1:5099", "--Kestrel:Endpoints:Http:Url=http://0.0.0.0:0"));
        var refused = ValidateWith(("urls", "http://127.0.0.1:5099"), ("Kestrel:Endpoints:Http:Url", "http://0.0.0.0:0"));

        Assert.Equal(64, exit);
        Assert.False(File.Exists(Path.Combine(directory, "sef.lock")));
        Assert.Equal((64, "Kestrel:Endpoints is not allowed; Sef.Local listens only on ASPNETCORE_URLS."), (refused.ExitCode, refused.Message));
    }

    [Theory]
    [InlineData("HTTP_PORTS")]
    [InlineData("HTTPS_PORTS")]
    [InlineData("ASPNETCORE_HTTP_PORTS")]
    [InlineData("ASPNETCORE_HTTPS_PORTS")]
    [InlineData("DOTNET_HTTP_PORTS")]
    [InlineData("DOTNET_HTTPS_PORTS")]
    public async Task HttpPorts_Env_Refused(string key)
    {
        var exit = await LocalProgram.Main(Args(TempDirectory(), LocalHost.NewToken(), "--urls", "http://127.0.0.1:5099", $"--{key}=5000"));
        var refused = ValidateWith(("urls", "http://127.0.0.1:5099"), (key, "5000"));

        Assert.Equal(64, exit);
        Assert.Equal((64, $"{key} is not allowed; Sef.Local listens only on ASPNETCORE_URLS."), (refused.ExitCode, refused.Message));
    }

    [Theory]
    [InlineData("Testing", "http://127.0.0.1:99999")]
    [InlineData("Testing", "http://127.0.0.1:65536")]
    [InlineData("Testing", "http://127.0.0.1:5099;http://127.0.0.1:70000")]
    [InlineData("Production", "http://127.0.0.1:0")]
    public async Task LoopbackUrl_PortOutOfRange_RefusesToStart(string environment, string urls)
    {
        var directory = TempDirectory();

        var exit = await LocalProgram.Main(["--environment", environment, $"--SEF_LOCAL_DATA={directory}", $"--SEF_LOCAL_TOKEN={LocalHost.NewToken()}", "--urls", urls]);

        Assert.Equal(64, exit);
        Assert.False(File.Exists(Path.Combine(directory, "sef.lock")));
        Assert.True(LocalOptions.IsLoopbackUrls("http://127.0.0.1:65535"));
        Assert.True(LocalOptions.IsLoopbackUrls("http://127.0.0.1:0", allowPortZero: true));
        Assert.False(LocalOptions.IsLoopbackUrls("http://127.0.0.1:0"));
    }

    [Fact]
    public async Task HttpPorts_RealProcessEnvironment_Refused()
    {
        var token = LocalHost.NewToken();
        using var process = StartProcess(typeof(LocalProgram).Assembly.Location, TempDirectory(), token, ("ASPNETCORE_HTTP_PORTS", "5000"));
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }

        Assert.Equal(64, process.ExitCode);
        Assert.DoesNotContain(token, await stderr);
    }

    [Fact]
    public async Task RealProcess_ListensOnlyOnLoopback()
    {
        var directory = TempDirectory();
        using var process = StartProcess(typeof(LocalProgram).Assembly.Location, directory, LocalHost.NewToken());
        var addresses = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var listening = new TaskCompletionSource();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null || !e.Data.Contains("Now listening on:")) return;
            addresses.Enqueue(e.Data[(e.Data.IndexOf("on:", StringComparison.Ordinal) + 3)..].Trim());
            listening.TrySetResult();
        };
        process.BeginOutputReadLine();
        try
        {
            Assert.Same(listening.Task, await Task.WhenAny(listening.Task, Task.Delay(TimeSpan.FromSeconds(60))));
            await Task.Delay(500);

            Assert.NotEmpty(addresses);
            Assert.All(addresses, a => Assert.StartsWith("http://127.0.0.1:", a));
            var port = new Uri(addresses.First()).Port;
            using var http = new HttpClient();
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"http://127.0.0.1:{port}/healthz")).StatusCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
            await process.WaitForExitAsync();
        }
    }

    [Fact]
    public async Task RelativeDataDirectory_RefusesToStart()
    {
        var exit = await LocalProgram.Main(["--environment", "Testing", "--SEF_LOCAL_DATA=relative/dir", $"--SEF_LOCAL_TOKEN={LocalHost.NewToken()}", "--urls", "http://127.0.0.1:5099"]);

        Assert.Equal(64, exit);
    }

    [Fact]
    public async Task DataDirectoryIsAFile_RefusesToStart()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(file, "x");
        try
        {
            Assert.Equal(64, await LocalProgram.Main(Args(file, LocalHost.NewToken(), "--urls", "http://127.0.0.1:5099")));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void DataDirectoryWithInvalidCharacter_RefusesToStart()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Add(new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?> { ["SEF_LOCAL_DATA"] = "/tmp/bad\0dir", ["SEF_LOCAL_TOKEN"] = LocalHost.NewToken(), ["urls"] = "http://127.0.0.1:5099" },
        }).Build();

        Assert.Equal(64, LocalStartupResult.Validate(config).ExitCode);
    }

    [Fact]
    public async Task MissingKey_Production_RefusesToStart_ExitsWithoutStackTrace()
    {
        var directory = TempDirectory();
        var writer = new StringWriter();
        var original = Console.Error;
        Console.SetError(writer);
        try
        {
            var exit = await LocalProgram.Main(["--environment", "Production", $"--SEF_LOCAL_DATA={directory}", $"--SEF_LOCAL_TOKEN={LocalHost.NewToken()}", "--urls", "http://127.0.0.1:5099"]);

            Assert.Equal(64, exit);
        }
        finally
        {
            Console.SetError(original);
        }
        Assert.Contains("SEF_KEY", writer.ToString());
        Assert.DoesNotContain(" at ", writer.ToString());
        using var released = InstanceLock.TryAcquire(directory);
        Assert.NotNull(released);
    }

    [Fact]
    public async Task DevKeyOutsideDevelopment_RefusesToStart()
    {
        var exit = await LocalProgram.Main(["--environment", "Production", "--Sef:AllowDevKey=true", $"--SEF_LOCAL_DATA={TempDirectory()}", $"--SEF_LOCAL_TOKEN={LocalHost.NewToken()}", "--urls", "http://127.0.0.1:5099"]);

        Assert.Equal(64, exit);
    }

    [Theory]
    [InlineData("--SEF_ATK_APPLICATION_ID=abc")]
    [InlineData("--SEF_ATK_BASE_URL=not a url")]
    public async Task BadAtkOptions_RefuseToStart(string option)
    {
        var exit = await LocalProgram.Main(Args(TempDirectory(), LocalHost.NewToken(), "--urls", "http://127.0.0.1:5099", "--Sef:AllowDevKey=true", option));

        Assert.Equal(64, exit);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sef_short")]
    [InlineData("sef_00000000000000000000000000000000_tooshort")]
    [InlineData("SEF_0123456789abcdef0123456789abcdef_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task MissingToken_RefusesToStart(string? token)
    {
        var directory = TempDirectory();

        var exit = await LocalProgram.Main(Args(directory, token, "--urls", "http://127.0.0.1:5099"));

        Assert.Equal(64, exit);
        Assert.False(File.Exists(Path.Combine(directory, "sef.lock")));
    }

    [Fact]
    public async Task MissingDataDirectory_RefusesToStart()
    {
        var exit = await LocalProgram.Main(["--environment", "Testing", $"--SEF_LOCAL_TOKEN={LocalHost.NewToken()}"]);

        Assert.Equal(64, exit);
    }

    [Fact]
    public async Task SecondInstance_SameDataDir_RefusesToStart()
    {
        await using var host = await LocalHost.StartAsync();

        var exit = await LocalProgram.Main(Args(host.Directory, LocalHost.NewToken(), "--urls", "http://127.0.0.1:5099"));

        Assert.Equal(75, exit);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/v1/tenant")).StatusCode);
    }

    [Fact]
    public void InstanceLock_ReleasedOnDispose()
    {
        var directory = TempDirectory();

        var first = InstanceLock.TryAcquire(directory);
        Assert.NotNull(first);
        Assert.Null(InstanceLock.TryAcquire(directory));
        first.Dispose();
        first.Dispose();
        using var second = InstanceLock.TryAcquire(directory);
        Assert.NotNull(second);
    }

    [Fact]
    public async Task SecondProcess_SameDataDir_ExitsWith75()
    {
        var directory = TempDirectory();
        var token = LocalHost.NewToken();
        var dll = typeof(LocalProgram).Assembly.Location;
        using var first = StartProcess(dll, directory, token);
        Process? second = null;
        try
        {
            var listening = new TaskCompletionSource();
            first.OutputDataReceived += (_, e) =>
            {
                if (e.Data?.Contains("Now listening on") == true) listening.TrySetResult();
            };
            first.BeginOutputReadLine();
            Assert.Same(listening.Task, await Task.WhenAny(listening.Task, Task.Delay(TimeSpan.FromSeconds(60))));

            second = StartProcess(dll, directory, token);
            var stderr = second.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await second.WaitForExitAsync(timeout.Token);

            Assert.Equal(75, second.ExitCode);
            Assert.DoesNotContain(token, await stderr);
        }
        finally
        {
            if (second is { HasExited: false }) second.Kill(true);
            second?.Dispose();
            if (!first.HasExited) first.Kill(true);
            await first.WaitForExitAsync();
        }
        using var after = InstanceLock.TryAcquire(directory);
        Assert.NotNull(after);
    }

    private static Process StartProcess(string dll, string directory, string token, params (string Key, string Value)[] environment)
    {
        var info = new ProcessStartInfo("dotnet", $"\"{dll}\" --urls http://127.0.0.1:0")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        info.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        info.Environment["SEF_LOCAL_DATA"] = directory;
        info.Environment["SEF_LOCAL_TOKEN"] = token;
        foreach (var (key, value) in environment) info.Environment[key] = value;
        return Process.Start(info)!;
    }

    private static string GoldenPath([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "..", "Sef.Tests", "Golden", "openapi-v1.json");

    [Fact]
    public async Task OpenApi_LocalServesEveryCloudV1Path()
    {
        await using var host = await LocalHost.StartAsync();
        var golden = JsonNode.Parse(File.ReadAllText(GoldenPath()))!["paths"]!.AsObject();
        var local = JsonNode.Parse(await host.Client.GetStringAsync("/openapi/v1.json"))!["paths"]!.AsObject();

        foreach (var (path, item) in golden)
        {
            Assert.True(local.ContainsKey(path), $"Local does not serve {path}");
            foreach (var (method, _) in item!.AsObject()) Assert.True(local[path]!.AsObject().ContainsKey(method), $"Local does not serve {method} {path}");
        }
        Assert.True(local.ContainsKey("/v1/local/tenant"));
        Assert.False(golden.ContainsKey("/v1/local/tenant"));
    }

    [Fact]
    public async Task Token_NeverLogged()
    {
        var capture = new CapturingLoggerProvider();
        await using var host = await LocalHost.StartAsync(bind: false, logging: b =>
        {
            b.SetMinimumLevel(LogLevel.Trace);
            b.AddProvider(capture);
        });
        var wrong = LocalHost.NewToken();

        await host.Client.GetAsync("/v1/tenant");
        await host.ClientWithToken(wrong).GetAsync("/v1/tenant");
        await host.Client.PutAsJsonAsync("/v1/local/tenant", new LocalTenantRequest(Guid.NewGuid()), Json);
        await host.Client.GetAsync("/v1/registers");
        var malformed = LocalStartupResult.Validate(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Add(new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?> { ["SEF_LOCAL_DATA"] = TempDirectory(), ["SEF_LOCAL_TOKEN"] = "sef_secret_malformed", ["urls"] = "http://127.0.0.1:5099" },
        }).Build());

        Assert.NotEmpty(capture.Messages);
        Assert.DoesNotContain(capture.Messages, m => m.Contains(host.Token) || m.Contains(wrong) || m.Contains(host.Token[^43..]));
        Assert.Equal(64, malformed.ExitCode);
        Assert.DoesNotContain("secret", malformed.Message);
    }

    [Fact]
    public async Task RecordContracts_ValidationMetadataBuiltAtStartup_BeforeConcurrentFirstRequests()
    {
        await using var host = await LocalHost.StartAsync(bind: false);
        var provider = host.Services.GetRequiredService<Microsoft.AspNetCore.Mvc.ModelBinding.IModelMetadataProvider>();
        var calculated = typeof(Microsoft.AspNetCore.Mvc.ModelBinding.ModelMetadata)
            .GetField("_recordTypeConstructorDetailsCalculated", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        foreach (var type in new[] { typeof(IssueCouponRequest), typeof(IssueLine), typeof(IssuePayment) })
        {
            Assert.True((bool)calculated.GetValue(provider.GetMetadataForType(type))!, type.Name);
        }
    }

    [Fact]
    public async Task SefClient_BindLocalTenant()
    {
        await using var host = await LocalHost.StartAsync(bind: false);
        var client = new SefClient(host.ClientWithToken(null), host.Token);
        var tenant = Guid.NewGuid();

        var bound = await client.BindLocalTenantAsync(tenant, CancellationToken.None);
        var again = await client.BindLocalTenantAsync(tenant, CancellationToken.None);
        var taken = await Assert.ThrowsAsync<SefProblemException>(() => client.BindLocalTenantAsync(Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(tenant, bound.TenantId);
        Assert.Equal(tenant, again.TenantId);
        Assert.Equal((ProblemCodes.TenantTaken, 409), (taken.Code, taken.Status));
        Assert.Equal(tenant, (await client.GetTenantAsync(CancellationToken.None)).TenantId);
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();

        public IReadOnlyCollection<string> Messages => _messages.ToArray();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(System.Collections.Concurrent.ConcurrentQueue<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                sink.Enqueue(formatter(state, exception) + exception);
        }
    }
}
