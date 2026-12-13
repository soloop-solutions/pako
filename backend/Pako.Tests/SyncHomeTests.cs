using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pako.Api.Contracts;
using Pako.Api.Services.Sync;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Tests;

public sealed class SyncHomeTests : IAsyncLifetime
{
    private string _connectionString = null!;

    public async Task InitializeAsync()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        _connectionString = db.Database.GetConnectionString()!;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private WebApplicationFactory<Program> Host(int authPermits = 30, CaptureLogs? capture = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", _connectionString);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("Platform:AllowSelfRegistration", "true");
            b.UseSetting("BackgroundJobs:Enabled", "false");
            b.UseSetting("Platform:AuthRequestsPerMinute", authPermits.ToString());
            if (capture is not null)
            {
                b.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Trace).AddProvider(capture).AddFilter<CaptureLogs>(null, LogLevel.Trace));
            }
        });

    private PakoDbContext Db() => new(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_connectionString).Options);

    private static async Task<(HttpClient Client, Guid CompanyId)> OwnerWithCompanyAsync(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        var registered = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest($"owner-{Guid.NewGuid():N}@example.com", "Passw0rd!x"));
        registered.EnsureSuccessStatusCode();
        var auth = (await registered.Content.ReadFromJsonAsync<AuthResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        var created = await client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Sync Co"));
        created.EnsureSuccessStatusCode();
        return (client, (await created.Content.ReadFromJsonAsync<CompanyResponse>())!.Id);
    }

    private static async Task<HomeResponse> CreateHomeAsync(HttpClient owner, Guid companyId, string name = "Prizren store")
    {
        var response = await owner.PostAsJsonAsync($"/api/companies/{companyId}/sync/homes", new CreateHomeRequest(name));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<HomeResponse>())!;
    }

    private static async Task<PairingCodeResponse> CodeAsync(HttpClient owner, Guid companyId, Guid homeId)
    {
        var response = await owner.PostAsync($"/api/companies/{companyId}/sync/homes/{homeId}/pairing-code", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PairingCodeResponse>())!;
    }

    private static Task<HttpResponseMessage> PairAsync(WebApplicationFactory<Program> host, string code) =>
        host.CreateClient().PostAsJsonAsync("/api/sync/pair", new PairHomeRequest(code, "PRIZREN-PC"));

    private static async Task<PairHomeResponse> PairedAsync(WebApplicationFactory<Program> host, HttpClient owner, Guid companyId, Guid homeId)
    {
        var code = await CodeAsync(owner, companyId, homeId);
        var response = await PairAsync(host, code.Code);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PairHomeResponse>())!;
    }

    private static HttpClient HomeClient(WebApplicationFactory<Program> host, string token)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static Task<HttpResponseMessage> HeartbeatAsync(HttpClient client) =>
        client.PostAsJsonAsync("/api/sync/heartbeat", new HeartbeatRequest(DateTimeOffset.UtcNow, 0, null, null, "1.0.0", 0, null));

    private static async Task<string?> CodeOf(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    [Fact]
    public async Task Pair_ValidCode_ReturnsTokenOnce_SecondUse_400()
    {
        using var host = Host();
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var home = await CreateHomeAsync(owner, companyId);
        var code = await CodeAsync(owner, companyId, home.Id);
        Assert.Equal(9, code.Code.Length);
        Assert.InRange(code.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(9), DateTimeOffset.UtcNow.AddMinutes(11));

        var first = await PairAsync(host, code.Code.ToLowerInvariant());
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var paired = (await first.Content.ReadFromJsonAsync<PairHomeResponse>())!;
        Assert.Equal(home.Id, paired.HomeId);
        Assert.Equal(companyId, paired.CloudCompanyId);
        Assert.True(HomeTokens.IsWellFormed(paired.Token));

        var second = await PairAsync(host, code.Code);
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Equal("SyncPairingCodeInvalid", await CodeOf(second));
        Assert.DoesNotContain(paired.Token, await second.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Pair_ConcurrentSameCode_ExactlyOneWins()
    {
        using var host = Host();
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var home = await CreateHomeAsync(owner, companyId);
        var code = await CodeAsync(owner, companyId, home.Id);

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => PairAsync(host, code.Code)));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        await using var db = Db();
        Assert.Equal(1, await db.SyncHomeCredentials.CountAsync(c => c.HomeId == home.Id && c.RevokedAt == null));
    }

    [Fact]
    public async Task Pair_ExpiredCode_400_SyncPairingCodeInvalid()
    {
        using var host = Host();
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var home = await CreateHomeAsync(owner, companyId);
        var code = await CodeAsync(owner, companyId, home.Id);
        await using (var db = Db())
        {
            await db.SyncPairingCodes.Where(c => c.HomeId == home.Id)
                .ExecuteUpdateAsync(c => c.SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
        }

        var response = await PairAsync(host, code.Code);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("SyncPairingCodeInvalid", await CodeOf(response));
        Assert.Contains("This pairing code is wrong or has expired.", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Pair_NewCode_RevokesEarlierUnusedCode()
    {
        using var host = Host();
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var home = await CreateHomeAsync(owner, companyId);
        var earlier = await CodeAsync(owner, companyId, home.Id);
        await CodeAsync(owner, companyId, home.Id);

        var response = await PairAsync(host, earlier.Code);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Pair_RevokesPreviousCredential()
    {
        using var host = Host();
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var home = await CreateHomeAsync(owner, companyId);
        var first = await PairedAsync(host, owner, companyId, home.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await HeartbeatAsync(HomeClient(host, first.Token))).StatusCode);

        var second = await PairedAsync(host, owner, companyId, home.Id);

        Assert.NotEqual(first.Token, second.Token);
        var old = await HeartbeatAsync(HomeClient(host, first.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        Assert.Equal("SyncHomeRevoked", await CodeOf(old));
        Assert.Equal(HttpStatusCode.NoContent, (await HeartbeatAsync(HomeClient(host, second.Token))).StatusCode);
    }

    [Fact]
    public async Task Pair_RateLimited()
    {
        using var host = Host(authPermits: 3);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await PairAsync(host, "ZZZZ-ZZZZ")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await PairAsync(host, "ZZZZ-ZZZZ")).StatusCode);
    }

    [Fact]
    public async Task HomeToken_Valid_ReachesSyncRoutes()
    {
        using var host = Host();
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var home = await CreateHomeAsync(owner, companyId);
        var paired = await PairedAsync(host, owner, companyId, home.Id);
        var client = HomeClient(host, paired.Token);

        Assert.Equal(HttpStatusCode.NoContent, (await HeartbeatAsync(client)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/sync/master")).StatusCode);
        var events = await client.PostAsJsonAsync("/api/sync/events", new SyncEventsRequest(home.Id, Guid.NewGuid(), new List<SyncEventDto>()));
        Assert.Equal(HttpStatusCode.OK, events.StatusCode);
    }

    [Fact]
    public async Task HomeToken_Revoked_401_SyncHomeRevoked()
    {
        using var host = Host();
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var home = await CreateHomeAsync(owner, companyId);
        var paired = await PairedAsync(host, owner, companyId, home.Id);

        var revoke = await owner.PostAsync($"/api/companies/{companyId}/sync/homes/{home.Id}/revoke", null);
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);

        var response = await HeartbeatAsync(HomeClient(host, paired.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("SyncHomeRevoked", await CodeOf(response));
        Assert.Contains("This PC is no longer paired with the cloud.", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task HomeToken_Unknown_401()
    {
        using var host = Host();
        var (token, _) = HomeTokens.Generate();

        Assert.Equal(HttpStatusCode.Unauthorized, (await HeartbeatAsync(HomeClient(host, token))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await HeartbeatAsync(host.CreateClient())).StatusCode);
    }

    [Fact]
    public async Task HomeToken_UserApi_401()
    {
        using var host = Host();
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var home = await CreateHomeAsync(owner, companyId);
        var paired = await PairedAsync(host, owner, companyId, home.Id);
        var client = HomeClient(host, paired.Token);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/companies")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/api/companies/{companyId}/sync/homes")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync($"/api/companies/{companyId}/sync/homes/{home.Id}/pairing-code", null)).StatusCode);
    }

    [Fact]
    public async Task UserJwt_SyncRoutes_401()
    {
        using var host = Host();
        var (owner, _) = await OwnerWithCompanyAsync(host);

        Assert.Equal(HttpStatusCode.Unauthorized, (await HeartbeatAsync(owner)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await owner.GetAsync("/api/sync/master")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await owner.PostAsJsonAsync("/api/sync/events", new SyncEventsRequest(Guid.NewGuid(), Guid.NewGuid(), new List<SyncEventDto>()))).StatusCode);
    }

    [Fact]
    public async Task HomeToken_OtherHomesEpoch_403()
    {
        using var host = Host();
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var mine = await CreateHomeAsync(owner, companyId, "Prizren");
        var other = await CreateHomeAsync(owner, companyId, "Peja");
        var paired = await PairedAsync(host, owner, companyId, mine.Id);
        var otherEpoch = Guid.NewGuid();
        await using (var db = Db())
        {
            db.SyncHomeEpochs.Add(new SyncHomeEpoch
            {
                EpochId = otherEpoch, CompanyId = companyId, HomeId = other.Id, Reason = "install", OpenedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var client = HomeClient(host, paired.Token);

        var foreignHome = await client.PostAsJsonAsync("/api/sync/events", new SyncEventsRequest(other.Id, Guid.NewGuid(), new List<SyncEventDto>()));
        var foreignEpoch = await client.PostAsJsonAsync("/api/sync/events", new SyncEventsRequest(mine.Id, otherEpoch, new List<SyncEventDto>()));
        var openForeign = await client.PostAsJsonAsync("/api/sync/epochs", new OpenEpochRequest(otherEpoch, null, "install"));
        var previousForeign = await client.PostAsJsonAsync("/api/sync/epochs", new OpenEpochRequest(Guid.NewGuid(), otherEpoch, "restore"));

        Assert.Equal(HttpStatusCode.Forbidden, foreignHome.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, foreignEpoch.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, openForeign.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, previousForeign.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/sync/epochs", new OpenEpochRequest(Guid.NewGuid(), null, "install"))).StatusCode);
    }

    [Fact]
    public async Task Admin_OtherCompanysHome_404()
    {
        using var host = Host();
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var (stranger, strangerCompanyId) = await OwnerWithCompanyAsync(host);
        var home = await CreateHomeAsync(owner, companyId);

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/companies/{strangerCompanyId}/sync/homes/{home.Id}/pairing-code", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/companies/{strangerCompanyId}/sync/homes/{home.Id}/revoke", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.PostAsync($"/api/companies/{companyId}/sync/homes/{home.Id}/pairing-code", null)).StatusCode);
    }

    [Fact]
    public async Task Pairing_TokenNeverLogged()
    {
        var capture = new CaptureLogs();
        using var host = Host(capture: capture);
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var home = await CreateHomeAsync(owner, companyId);
        var code = await CodeAsync(owner, companyId, home.Id);
        Assert.Equal(HttpStatusCode.BadRequest, (await PairAsync(host, "ZZZZ-ZZZZ")).StatusCode);
        var response = await PairAsync(host, code.Code);
        var paired = (await response.Content.ReadFromJsonAsync<PairHomeResponse>())!;
        var client = HomeClient(host, paired.Token);
        await HeartbeatAsync(client);
        await client.GetAsync("/api/companies");
        Assert.Equal(HttpStatusCode.BadRequest, (await PairAsync(host, code.Code)).StatusCode);
        await owner.PostAsync($"/api/companies/{companyId}/sync/homes/{home.Id}/revoke", null);
        await HeartbeatAsync(client);

        var entries = capture.Snapshot();
        Assert.Contains(entries, e => e.Category == "Microsoft.EntityFrameworkCore.Database.Command");
        Assert.Contains(entries, e => e.Category.StartsWith("Microsoft.AspNetCore.Authentication", StringComparison.Ordinal));
        Assert.Contains(entries, e => e.Category == "Microsoft.AspNetCore.Mvc.Infrastructure.ControllerActionInvoker");
        var secret = paired.Token[37..];
        var bareCode = code.Code.Replace("-", "");
        foreach (var (category, message) in entries)
        {
            Assert.False(message.Contains(secret, StringComparison.Ordinal), $"token secret logged by {category}");
            Assert.False(message.Contains(code.Code, StringComparison.OrdinalIgnoreCase), $"pairing code logged by {category}");
            Assert.False(message.Contains(bareCode, StringComparison.OrdinalIgnoreCase), $"pairing code logged by {category}");
        }
    }

    [Fact]
    public async Task Token_StoredOnlyAsHash()
    {
        using var host = Host();
        var (owner, companyId) = await OwnerWithCompanyAsync(host);
        var home = await CreateHomeAsync(owner, companyId);
        var code = await CodeAsync(owner, companyId, home.Id);
        var response = await PairAsync(host, code.Code);
        var paired = (await response.Content.ReadFromJsonAsync<PairHomeResponse>())!;

        await using var db = Db();
        var credential = await db.SyncHomeCredentials.SingleAsync(c => c.HomeId == home.Id);
        Assert.Equal(HomeTokens.Hash(paired.Token), credential.TokenHash);
        Assert.Equal(64, credential.TokenHash.Length);
        Assert.Equal("PRIZREN-PC", credential.MachineName);
        var pairing = await db.SyncPairingCodes.SingleAsync(c => c.HomeId == home.Id);
        Assert.NotNull(pairing.UsedAt);

        var secret = paired.Token[37..];
        var bareCode = code.Code.Replace("-", "");
        foreach (var table in new[] { "sync_home_credentials", "sync_pairing_codes", "sync_homes", "audit_entries" })
        {
            var rows = await db.Database.SqlQueryRaw<string>($"select row_to_json(t)::text as \"Value\" from {table} t").ToListAsync();
            Assert.DoesNotContain(rows, r => r.Contains(secret, StringComparison.Ordinal));
            Assert.DoesNotContain(rows, r => r.Contains(bareCode, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(rows, r => r.Contains(code.Code, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void HomeTokens_Shape()
    {
        var (token, hash) = HomeTokens.Generate();

        Assert.Matches("^pkh_[0-9a-f]{32}_[A-Za-z0-9_-]{43}$", token);
        Assert.True(HomeTokens.IsWellFormed(token));
        Assert.Equal(hash, HomeTokens.Hash(token));
        Assert.Matches("^[0-9a-f]{64}$", hash);
        Assert.False(HomeTokens.IsWellFormed("pkh_" + new string('0', 32)));
        Assert.False(HomeTokens.IsWellFormed(token + "x"));
        Assert.NotEqual(token, HomeTokens.Generate().Token);
    }

    private sealed class CaptureLogs : ILoggerProvider
    {
        private readonly List<(string Category, string Message)> _entries = [];

        public List<(string Category, string Message)> Snapshot()
        {
            lock (_entries) return _entries.ToList();
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CaptureLogs owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var text = formatter(state, exception) + (exception is null ? "" : " | " + exception);
                if (state is IEnumerable<KeyValuePair<string, object?>> values)
                {
                    text += " | " + string.Join(";", values.Select(v => $"{v.Key}={v.Value}"));
                }
                lock (owner._entries) owner._entries.Add((category, text));
            }
        }
    }
}
