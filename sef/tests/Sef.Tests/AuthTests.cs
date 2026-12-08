using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Sef.Cloud.Auth;
using Sef.Cloud.Data;
using Sef.Cloud.Services;
using Sef.Contracts;

namespace Sef.Tests;

public class AuthTests
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private static readonly Regex TokenPattern = new("sef_[0-9a-f]{32}_[A-Za-z0-9_-]{43}");

    private static IssueCouponRequest Sale(Guid registerId, string key) => new(
        key, registerId, CouponKind.Sale, DateTimeOffset.UtcNow, "operator-1",
        [new IssueLine("Kafe", 2m, 1.50m, 3.00m, "E", "TT", "ITEM-001", "cope")],
        [new IssuePayment(PaymentKind.Cash, 3.00m)], null, 0m);

    private static async Task<(HttpStatusCode Status, string Body)> Get(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<ProblemResponse> Problem(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ProblemResponse>(Json))!;
    }

    private static HttpClient WithHeader(SefApi api, string value)
    {
        var client = api.AnonymousClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", value);
        return client;
    }

    private static string UnknownToken() =>
        $"sef_{Guid.NewGuid():N}_{Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";

    private static string Secret(string token) => token[37..];

    [Fact]
    public async Task NoHeader_Returns401()
    {
        await using var api = await SefApi.CreateAsync();

        var response = await api.AnonymousClient().GetAsync("/v1/registers");

        Assert.Equal(ProblemCodes.Unauthorized, (await Problem(response, HttpStatusCode.Unauthorized)).Code);
    }

    [Fact]
    public async Task MalformedToken_Returns401_SameBodyAsUnknown()
    {
        await using var api = await SefApi.CreateAsync();

        var unknown = await Get(WithHeader(api, "Bearer " + UnknownToken()), "/v1/registers");
        var garbage = await Get(WithHeader(api, "Bearer not-a-token"), "/v1/registers");
        var badId = await Get(WithHeader(api, "Bearer sef_zz_" + new string('a', 43)), "/v1/registers");
        var basic = await Get(WithHeader(api, "Basic dXNlcjpwYXNz"), "/v1/registers");
        var none = await Get(api.AnonymousClient(), "/v1/registers");

        Assert.Equal(HttpStatusCode.Unauthorized, unknown.Status);
        Assert.All(new[] { garbage, badId, basic, none }, r => Assert.Equal(unknown, r));
        Assert.Equal(ProblemCodes.Unauthorized, JsonSerializer.Deserialize<ProblemResponse>(unknown.Body, Json)!.Code);
    }

    [Fact]
    public async Task RevokedCredential_Returns401()
    {
        await using var api = await SefApi.CreateAsync();
        var (credential, token) = api.Mint(Guid.NewGuid());
        Assert.Equal(HttpStatusCode.OK, (await api.ClientWithToken(token).GetAsync("/v1/registers")).StatusCode);
        await using (var db = api.Database.CreateContext())
        {
            var row = await db.ApiCredentials.SingleAsync(c => c.Id == credential.Id);
            row.RevokedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        var revoked = await Get(api.ClientWithToken(token), "/v1/registers");
        var unknown = await Get(WithHeader(api, "Bearer " + UnknownToken()), "/v1/registers");

        Assert.Equal(HttpStatusCode.Unauthorized, revoked.Status);
        Assert.Equal(unknown.Body, revoked.Body);
    }

    [Fact]
    public async Task WrongSecret_Returns401()
    {
        await using var api = await SefApi.CreateAsync();
        var (_, token) = api.Mint(Guid.NewGuid());
        var wrong = token[..37] + (token[37] == 'A' ? 'B' : 'A') + token[38..];

        var response = await api.ClientWithToken(wrong).GetAsync("/v1/registers");
        var truncated = await api.ClientWithToken(token[..^1]).GetAsync("/v1/registers");

        Assert.Equal(ProblemCodes.Unauthorized, (await Problem(response, HttpStatusCode.Unauthorized)).Code);
        Assert.Equal(HttpStatusCode.Unauthorized, truncated.StatusCode);
    }

    [Fact]
    public async Task TenantAToken_OnTenantBCoupon_Returns404()
    {
        await using var api = await SefApi.CreateAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenantB);
        var coupon = await api.AddCouponAsync(register, DateTime.UtcNow, null, Sef.Cloud.Data.CouponState.Rejected);
        var a = api.ClientFor(tenantA);

        Assert.Equal(ProblemCodes.NotFound, (await Problem(await a.GetAsync($"/v1/coupons/{coupon.Id}"), HttpStatusCode.NotFound)).Code);
        Assert.Equal(ProblemCodes.NotFound, (await Problem(await a.PostAsync($"/v1/coupons/{coupon.Id}/retry", null), HttpStatusCode.NotFound)).Code);
        Assert.Equal(ProblemCodes.NotFound, (await Problem(await a.PostAsJsonAsync($"/v1/coupons", Sale(register.Id, "a-1"), Json), HttpStatusCode.NotFound)).Code);
        Assert.Equal("[]", (await Get(a, "/v1/registers")).Body);
        Assert.Equal(HttpStatusCode.OK, (await api.ClientFor(tenantB).GetAsync($"/v1/coupons/{coupon.Id}")).StatusCode);
    }

    [Fact]
    public async Task RegisterScopedToken_OtherRegister_Returns403()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var mine = await api.AddRegisterAsync(tenant, pos: 1);
        var other = await api.AddRegisterAsync(tenant, pos: 2);
        var otherCoupon = await api.AddCouponAsync(other, DateTime.UtcNow, null, Sef.Cloud.Data.CouponState.Rejected);
        var scoped = api.ClientFor(tenant, mine.Id);

        var crossIssue = await scoped.PostAsJsonAsync("/v1/coupons", Sale(other.Id, "cross-1"), Json);
        var ownIssue = await scoped.PostAsJsonAsync("/v1/coupons", Sale(mine.Id, "own-1"), Json);
        var listed = await scoped.GetFromJsonAsync<RegisterResponse[]>("/v1/registers", Json);
        var crossGet = await scoped.GetAsync($"/v1/coupons/{otherCoupon.Id}");
        var crossRetry = await scoped.PostAsync($"/v1/coupons/{otherCoupon.Id}/retry", null);

        Assert.Equal(ProblemCodes.Forbidden, (await Problem(crossIssue, HttpStatusCode.Forbidden)).Code);
        Assert.Equal(HttpStatusCode.Created, ownIssue.StatusCode);
        var own = (await ownIssue.Content.ReadFromJsonAsync<CouponResponse>(Json))!;
        Assert.Equal(HttpStatusCode.OK, (await scoped.GetAsync($"/v1/coupons/{own.Id}")).StatusCode);
        Assert.Equal(mine.Id, Assert.Single(listed!).Id);
        Assert.Equal(HttpStatusCode.NotFound, crossGet.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, crossRetry.StatusCode);
        await using var db = api.Database.CreateContext();
        Assert.False(await db.Coupons.AnyAsync(c => c.IdempotencyKey == "cross-1"));
        var tenantWide = api.ClientFor(tenant);
        Assert.Equal(2, (await tenantWide.GetFromJsonAsync<RegisterResponse[]>("/v1/registers", Json))!.Length);
        Assert.Equal(HttpStatusCode.OK, (await tenantWide.GetAsync($"/v1/coupons/{otherCoupon.Id}")).StatusCode);
    }

    [Theory]
    [InlineData("POST", "/v1/registers")]
    [InlineData("POST", "/v1/registers/{id}/verify")]
    [InlineData("POST", "/v1/registers/{id}/onboard")]
    [InlineData("PUT", "/v1/registers/{id}/certificate")]
    public async Task RegisterScopedToken_CannotOnboard_Returns403(string method, string path)
    {
        var atk = new FakeAtkCa();
        await using var api = await SefApi.CreateAsync(atk: atk, services: s => s.AddSingleton(new SefAtkOptions { ApplicationId = 77 }));
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var body = path.EndsWith("/registers") ? "{\"branch\":2,\"pos\":2,\"businessId\":811234567,\"fiscalizationNo\":\"811234567\",\"storeLocation\":\"Prishtine\"}"
            : path.EndsWith("/certificate") ? "{\"certificatePem\":\"x\"}"
            : path.EndsWith("/onboard") ? "{\"verificationCode\":\"123456\",\"businessName\":\"Market Co\",\"replaceUnreadableKey\":true}" : "{}";
        var request = new HttpRequestMessage(new HttpMethod(method), path.Replace("{id}", register.Id.ToString()))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

        var response = await api.ClientFor(tenant, register.Id).SendAsync(request);

        Assert.Equal(ProblemCodes.Forbidden, (await Problem(response, HttpStatusCode.Forbidden)).Code);
        Assert.Equal(0, atk.Calls);
        await using var db = api.Database.CreateContext();
        Assert.Equal(1, await db.Registers.CountAsync());
        Assert.Equal(register.EncryptedPrivateKeyPem, (await db.Registers.SingleAsync()).EncryptedPrivateKeyPem);
    }

    [Theory]
    [InlineData("/v1/coupons", "{not json")]
    [InlineData("/v1/coupons", "{}")]
    [InlineData("/v1/registers", "[1,2")]
    [InlineData("/v1/registers/11111111-1111-1111-1111-111111111111/onboard", "{\"verificationCode\":")]
    [InlineData("/v1/registers/11111111-1111-1111-1111-111111111111/onboard", "")]
    public async Task Anonymous_OnBadBody_Returns401_Not400(string path, string body)
    {
        await using var api = await SefApi.CreateAsync();

        var response = await api.AnonymousClient().PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(ProblemCodes.Unauthorized, (await Problem(response, HttpStatusCode.Unauthorized)).Code);
    }

    [Fact]
    public async Task Healthz_NoAuth_Returns200()
    {
        await using var api = await SefApi.CreateAsync();

        var response = await api.AnonymousClient().GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OpenApi_NoAuth_Returns200()
    {
        await using var api = await SefApi.CreateAsync();

        var response = await api.AnonymousClient().GetAsync("/openapi/v1.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("paths").TryGetProperty("/v1/coupons", out _));
    }

    [Fact]
    public void StoredHash_IsNotTheToken()
    {
        var tenant = Guid.NewGuid();
        var register = Guid.NewGuid();

        var (credential, token) = CredentialTokens.Create(tenant, register, DateTime.UtcNow);
        var (other, otherToken) = CredentialTokens.Create(tenant, null, DateTime.UtcNow);

        Assert.Matches("^" + TokenPattern + "$", token);
        Assert.Equal($"sef_{credential.Id:N}_", token[..37]);
        Assert.Equal((tenant, (Guid?)register, (DateTime?)null), (credential.TenantId, credential.RegisterId, credential.RevokedAt));
        Assert.Null(other.RegisterId);
        Assert.NotEqual(token, credential.KeyHash);
        Assert.DoesNotContain(Secret(token), credential.KeyHash);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token))), credential.KeyHash);
        Assert.NotEqual(Secret(token), Secret(otherToken));
        Assert.True(CredentialTokens.Verify(token, credential.KeyHash));
        Assert.False(CredentialTokens.Verify(otherToken, credential.KeyHash));
        Assert.False(CredentialTokens.Verify(token, null));
        Assert.False(CredentialTokens.Verify(token, "not-hex"));
        Assert.True(CredentialTokens.TryParseId(token, out var id));
        Assert.Equal(credential.Id, id);
        Assert.False(CredentialTokens.TryParseId("sef_" + new string('g', 32) + "_" + Secret(token), out _));
        Assert.False(CredentialTokens.TryParseId(token[..^1], out _));
    }

    [Fact]
    public async Task Token_NeverAppearsInLogs()
    {
        var logs = new CapturingLoggerProvider();
        await using var api = await SefApi.CreateAsync(services: s =>
        {
            s.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace));
            s.AddSingleton<ILoggerProvider>(logs);
        });
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var (_, token) = api.Mint(tenant);
        var wrong = token[..37] + (token[37] == 'A' ? 'B' : 'A') + token[38..];

        Assert.Equal(HttpStatusCode.Unauthorized, (await api.ClientWithToken(wrong).GetAsync("/v1/registers")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await api.ClientWithToken(token).PostAsJsonAsync("/v1/coupons", Sale(register.Id, "log-1"), Json)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.ClientWithToken(token).GetAsync("/v1/registers")).StatusCode);

        Assert.Contains("SefApiKey", logs.All);
        Assert.Contains("Trace:", logs.All);
        Assert.DoesNotContain(Secret(token), logs.All);
        Assert.DoesNotContain(Secret(wrong), logs.All);
        Assert.DoesNotContain("Bearer", logs.All);
    }

    [Fact]
    public async Task MintCredential_PrintsTokenOnce_StoresOnlyHash()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var output = new StringWriter();
        var error = new StringWriter();

        var code = await CredentialCli.RunAsync(["mint-credential", "--tenant", tenant.ToString(), "--register", register.Id.ToString()],
            api.Database.ConnectionString, "Development", output, error);

        Assert.Equal(0, code);
        var token = Assert.Single(TokenPattern.Matches(output + "\n" + error)).Value;
        await using (var db = api.Database.CreateContext())
        {
            var row = await db.ApiCredentials.AsNoTracking().SingleAsync();
            Assert.Equal((tenant, (Guid?)register.Id), (row.TenantId, row.RegisterId));
            Assert.Equal(CredentialTokens.Hash(token), row.KeyHash);
            Assert.DoesNotContain(Secret(token), row.KeyHash);
            var minted = Assert.Single(await db.AuditEvents.AsNoTracking().ToListAsync());
            Assert.Equal((AuditKinds.CredentialMinted, tenant, (Guid?)row.Id, (Guid?)register.Id), (minted.Kind, minted.TenantId, minted.CredentialId, minted.RegisterId));
            Assert.DoesNotContain(Secret(token), minted.Detail ?? string.Empty);
            Assert.Equal((1L, AuditChain.GenesisHash, AuditChain.ComputeHash(minted)), (minted.Sequence, minted.PrevHash, minted.Hash));
        }
        var listed = await api.ClientWithToken(token).GetFromJsonAsync<RegisterResponse[]>("/v1/registers", Json);
        Assert.Equal(register.Id, Assert.Single(listed!).Id);

        var credentialId = CredentialTokens.TryParseId(token, out var parsed) ? parsed : Guid.Empty;
        var revoke = await CredentialCli.RunAsync(["revoke-credential", "--id", credentialId.ToString()],
            api.Database.ConnectionString, "Development", new StringWriter(), new StringWriter());

        Assert.Equal(0, revoke);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.ClientWithToken(token).GetAsync("/v1/registers")).StatusCode);
        await using var check = api.Database.CreateContext();
        Assert.NotNull((await check.ApiCredentials.AsNoTracking().SingleAsync()).RevokedAt);
        Assert.Contains(await check.AuditEvents.AsNoTracking().ToListAsync(), e => e.Kind == AuditKinds.CredentialRevoked && e.CredentialId == credentialId);
    }

    [Fact]
    public async Task Mint_RefusedOutsideDevelopmentWithoutFlag()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid().ToString();
        var output = new StringWriter();

        var refused = await CredentialCli.RunAsync(["mint-credential", "--tenant", tenant], api.Database.ConnectionString, "Production", output, new StringWriter());
        var staging = await CredentialCli.RunAsync(["mint-credential", "--tenant", tenant], api.Database.ConnectionString, "Staging", output, new StringWriter());

        Assert.NotEqual(0, refused);
        Assert.NotEqual(0, staging);
        Assert.DoesNotMatch(TokenPattern, output.ToString());
        await using (var db = api.Database.CreateContext()) Assert.False(await db.ApiCredentials.AnyAsync());

        var allowed = await CredentialCli.RunAsync(["mint-credential", "--tenant", tenant, "--allow-production"],
            api.Database.ConnectionString, "Production", output, new StringWriter());

        Assert.Equal(0, allowed);
        await using var after = api.Database.CreateContext();
        Assert.Equal(1, await after.ApiCredentials.CountAsync());
    }

    [Fact]
    public async Task Mint_BadArguments_ReturnNonZero()
    {
        await using var api = await SefApi.CreateAsync();

        Assert.NotEqual(0, await CredentialCli.RunAsync(["mint-credential"], api.Database.ConnectionString, "Development", new StringWriter(), new StringWriter()));
        Assert.NotEqual(0, await CredentialCli.RunAsync(["mint-credential", "--tenant", "x"], api.Database.ConnectionString, "Development", new StringWriter(), new StringWriter()));
        Assert.NotEqual(0, await CredentialCli.RunAsync(["mint-credential", "--tenant", Guid.NewGuid().ToString()], null, "Development", new StringWriter(), new StringWriter()));
        Assert.NotEqual(0, await CredentialCli.RunAsync(["revoke-credential", "--id", Guid.NewGuid().ToString()], api.Database.ConnectionString, "Development", new StringWriter(), new StringWriter()));
        Assert.NotEqual(0, await CredentialCli.RunAsync(["mint-credential", "--tenant", Guid.NewGuid().ToString(), "--register", Guid.NewGuid().ToString()],
            api.Database.ConnectionString, "Development", new StringWriter(), new StringWriter()));
        await using var db = api.Database.CreateContext();
        Assert.False(await db.ApiCredentials.AnyAsync());
    }

    private static WebApplicationFactory<Program> Hosted(string environment, IDictionary<string, string?> settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment(environment);
            b.UseSetting("Sef:Jobs:Send:Enabled", "false");
            foreach (var (key, value) in settings) b.UseSetting(key, value);
        });

    private static Dictionary<string, string?> ProductionSettings() => new()
    {
        ["ConnectionStrings:Sef"] = "Host=localhost;Database=sef_unused",
        ["SEF_ATK_APPLICATION_ID"] = "77",
        ["SEF_ATK_BASE_URL"] = "https://atk.example.test/",
        ["SEF_KEY"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
    };

    private static string StartupError(WebApplicationFactory<Program> factory)
    {
        using (factory)
        {
            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
            var messages = new List<string>();
            for (Exception? e = ex; e is not null; e = e.InnerException) messages.Add(e.Message);
            return string.Join(" | ", messages);
        }
    }

    [Fact]
    public async Task Production_WithKeyAndSettings_Starts()
    {
        await using var factory = Hosted("Production", ProductionSettings());

        var response = await factory.CreateClient().GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void Production_WithoutKey_RefusesToStart()
    {
        var settings = ProductionSettings();
        settings.Remove("SEF_KEY");

        Assert.Contains("SEF_KEY", StartupError(Hosted("Production", settings)));
        Assert.Contains("SEF_KEY", StartupError(Hosted("Staging", settings)));
    }

    [Fact]
    public void Production_WithoutConnectionString_RefusesToStart()
    {
        var settings = ProductionSettings();
        settings.Remove("ConnectionStrings:Sef");

        Assert.Contains("ConnectionStrings:Sef", StartupError(Hosted("Production", settings)));
    }

    [Fact]
    public void Production_RefusesAllowDevKey()
    {
        var settings = ProductionSettings();
        settings["Sef:AllowDevKey"] = "true";

        Assert.Contains("Sef:AllowDevKey", StartupError(Hosted("Production", settings)));
    }

    [Fact]
    public void Production_Testing_WithoutKey_RefusesToStart()
    {
        Assert.Contains("SEF_KEY", StartupError(Hosted("Testing", new Dictionary<string, string?> { ["ConnectionStrings:Sef"] = "Host=localhost;Database=sef_unused" })));
    }

    [Fact]
    public async Task Testing_WithAllowDevKey_Starts()
    {
        await using var factory = Hosted("Testing", new Dictionary<string, string?>
        {
            ["ConnectionStrings:Sef"] = "Host=localhost;Database=sef_unused", ["Sef:AllowDevKey"] = "true",
        });

        Assert.True(factory.Services.GetRequiredService<Sef.Core.Keys.IKeyStore>().HasKey);
    }

    [Theory]
    [InlineData("Staging")]
    [InlineData("Production")]
    [InlineData("Demo")]
    public void AllowDevKey_InStaging_Refused(string environment)
    {
        var settings = ProductionSettings();
        settings["Sef:AllowDevKey"] = "true";

        Assert.Contains("Sef:AllowDevKey", StartupError(Hosted(environment, settings)));
    }

    [Fact]
    public void KeyStore_WithoutDevFallback_HasNoKey()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();

        Assert.False(Sef.Core.Keys.AesGcmKeyStore.From(config, allowDevFallback: false, envPrefix: "SEF_KEY").HasKey);
    }

    [Fact]
    public async Task AuditEvent_WrittenOnKeyReplacementAndOnboard_WriteOnce()
    {
        var atk = new FakeAtkCa();
        await using var api = await SefApi.CreateAsync(atk: atk, services: s => s.AddSingleton(new SefAtkOptions { ApplicationId = 77 }));
        var tenant = Guid.NewGuid();
        var unreadable = new Sef.Core.Keys.AesGcmKeyStore(
            new Dictionary<string, byte[]> { ["dev"] = RandomNumberGenerator.GetBytes(32) }, "dev", "SEF_KEY");
        var register = await api.AddRegisterAsync(tenant, protectWith: unreadable);
        var (credential, token) = api.Mint(tenant);
        var client = api.ClientWithToken(token);

        var refused = await client.PostAsJsonAsync($"/v1/registers/{register.Id}/onboard", new OnboardRegisterRequest("123456", "Market Co"), Json);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        await using (var db = api.Database.CreateContext()) Assert.False(await db.AuditEvents.AnyAsync());

        var replaced = await client.PostAsJsonAsync($"/v1/registers/{register.Id}/onboard", new OnboardRegisterRequest("123456", "Market Co", true), Json);

        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        await using (var db = api.Database.CreateContext())
        {
            var events = await db.AuditEvents.AsNoTracking().OrderBy(e => e.Kind).ToListAsync();
            Assert.Equal([AuditKinds.OnboardKeyReplaced, AuditKinds.RegisterOnboarded], events.Select(e => e.Kind));
            Assert.Equal([1L, 2L], events.Select(e => e.Sequence).Order());
            Assert.All(events, e => Assert.Equal((tenant, (Guid?)credential.Id, (Guid?)register.Id), (e.TenantId, e.CredentialId, e.RegisterId)));
            var all = string.Join("\n", events.Select(e => e.Detail));
            Assert.DoesNotContain("fk1.", all);
            Assert.DoesNotContain("PRIVATE KEY", all);
            Assert.DoesNotContain("123456", all);
        }

        await using var connection = new NpgsqlConnection(api.Database.ConnectionString);
        await connection.OpenAsync();
        foreach (var sql in new[]
                 {
                     "UPDATE sef.audit_events SET \"Detail\" = 'x'",
                     "UPDATE sef.audit_events SET \"CredentialId\" = NULL",
                     "UPDATE sef.audit_events SET \"Hash\" = 'x'",
                     "DELETE FROM sef.audit_events",
                     "TRUNCATE sef.audit_events",
                 })
        {
            await using var command = new NpgsqlCommand(sql, connection);
            var ex = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
            Assert.Contains("audit_events", ex.MessageText);
        }
        await using var after = api.Database.CreateContext();
        Assert.Equal(2, await after.AuditEvents.CountAsync());
    }
    private static async Task SetExpiry(SefApi api, Guid id, DateTime? expiresAt)
    {
        await using var db = api.Database.CreateContext();
        var row = await db.ApiCredentials.SingleAsync(c => c.Id == id);
        row.ExpiresAt = expiresAt;
        await db.SaveChangesAsync();
    }

    private static async Task<DateTime?> LastUsed(SefApi api, Guid id)
    {
        await using var db = api.Database.CreateContext();
        return (await db.ApiCredentials.AsNoTracking().SingleAsync(c => c.Id == id)).LastUsedAt;
    }

    [Fact]
    public async Task ExpiredCredential_401()
    {
        var clock = MutableClock.StartingNow();
        await using var api = await SefApi.CreateAsync(clock);
        var (credential, token) = api.Mint(Guid.NewGuid());
        await SetExpiry(api, credential.Id, clock.UtcNow.AddMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await api.ClientWithToken(token).GetAsync("/v1/registers")).StatusCode);

        clock.Now = clock.Now.AddMinutes(1);
        var expired = await Get(api.ClientWithToken(token), "/v1/registers");
        var unknown = await Get(WithHeader(api, "Bearer " + UnknownToken()), "/v1/registers");

        Assert.Equal(HttpStatusCode.Unauthorized, expired.Status);
        Assert.Equal(unknown, expired);
    }

    [Fact]
    public async Task Mint_ExpiresDays_SetsExpiry()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid().ToString();
        var output = new StringWriter();
        var before = DateTime.UtcNow;

        var code = await CredentialCli.RunAsync(["mint-credential", "--tenant", tenant, "--expires-days", "30"],
            api.Database.ConnectionString, "Development", output, new StringWriter());

        Assert.Equal(0, code);
        await using (var db = api.Database.CreateContext())
        {
            var row = await db.ApiCredentials.AsNoTracking().SingleAsync();
            Assert.InRange(row.ExpiresAt!.Value, before.AddDays(30).AddSeconds(-1), DateTime.UtcNow.AddDays(30).AddSeconds(1));
            Assert.Null(row.LastUsedAt);
        }
        foreach (var bad in new[] { "0", "-1", "x", "100000" })
        {
            Assert.NotEqual(0, await CredentialCli.RunAsync(["mint-credential", "--tenant", tenant, "--expires-days", bad],
                api.Database.ConnectionString, "Development", new StringWriter(), new StringWriter()));
        }
        await using var after = api.Database.CreateContext();
        Assert.Equal(1, await after.ApiCredentials.CountAsync());
    }

    [Fact]
    public async Task LastUsedAt_Updated_Throttled()
    {
        var clock = MutableClock.StartingNow();
        await using var api = await SefApi.CreateAsync(clock);
        var (credential, token) = api.Mint(Guid.NewGuid());
        var client = api.ClientWithToken(token);
        var start = clock.UtcNow;
        Assert.Null(await LastUsed(api, credential.Id));

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/v1/registers")).StatusCode);
        Assert.Equal(start, await LastUsed(api, credential.Id));

        clock.Now = clock.Now.AddSeconds(59);
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.GetAsync("/v1/registers")));
        Assert.Equal(start, await LastUsed(api, credential.Id));

        clock.Now = clock.Now.AddSeconds(2);
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.GetAsync("/v1/registers")));
        Assert.Equal(start.AddSeconds(61), await LastUsed(api, credential.Id));

        Assert.Equal(HttpStatusCode.Unauthorized, (await api.ClientWithToken(token[..^1] + (token[^1] == 'A' ? 'B' : 'A')).GetAsync("/v1/registers")).StatusCode);
        Assert.Equal(start.AddSeconds(61), await LastUsed(api, credential.Id));
    }

    [Fact]
    public async Task FailedAuth_RateLimited_429()
    {
        var clock = MutableClock.StartingNow();
        await using var api = await SefApi.CreateAsync(clock);

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await WithHeader(api, "Bearer " + UnknownToken()).GetAsync("/v1/registers")).StatusCode);
        }
        var limited = await WithHeader(api, "Bearer " + UnknownToken()).GetAsync("/v1/registers");
        var noHeader = await api.AnonymousClient().GetAsync("/v1/coupons/rejected");

        Assert.Equal(ProblemCodes.RateLimited, (await Problem(limited, HttpStatusCode.TooManyRequests)).Code);
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Equal(HttpStatusCode.TooManyRequests, noHeader.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.AnonymousClient().GetAsync("/healthz")).StatusCode);

        clock.Now = clock.Now.AddMinutes(1);
        Assert.Equal(HttpStatusCode.Unauthorized, (await WithHeader(api, "Bearer " + UnknownToken()).GetAsync("/v1/registers")).StatusCode);
    }

    [Fact]
    public async Task ValidAuth_NotRateLimited()
    {
        await using var api = await SefApi.CreateAsync();
        var client = api.ClientFor(Guid.NewGuid());

        for (var i = 0; i < 11; i++) await WithHeader(api, "Bearer " + UnknownToken()).GetAsync("/v1/registers");

        Assert.Equal(HttpStatusCode.TooManyRequests, (await WithHeader(api, "Bearer " + UnknownToken()).GetAsync("/v1/registers")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/v1/registers")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/v1/coupons/rejected")).StatusCode);
    }

    [Fact]
    public async Task RateLimit_DoesNotCountSuccess()
    {
        await using var api = await SefApi.CreateAsync();
        var client = api.ClientFor(Guid.NewGuid());

        for (var i = 0; i < 30; i++) Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/v1/registers")).StatusCode);
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await WithHeader(api, "Bearer " + UnknownToken()).GetAsync("/v1/registers")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await WithHeader(api, "Bearer " + UnknownToken()).GetAsync("/v1/registers")).StatusCode);
    }

    [Fact]
    public async Task RateLimit_RevokedTokenCountsAsFailure()
    {
        await using var api = await SefApi.CreateAsync();
        var (credential, token) = api.Mint(Guid.NewGuid());
        await using (var db = api.Database.CreateContext())
        {
            (await db.ApiCredentials.SingleAsync(c => c.Id == credential.Id)).RevokedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        for (var i = 0; i < 10; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await api.ClientWithToken(token).GetAsync("/v1/registers")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await WithHeader(api, "Bearer " + UnknownToken()).GetAsync("/v1/registers")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await api.ClientWithToken(token).GetAsync("/v1/registers")).StatusCode);
    }
    private static async Task InstallLastUsedTriggerAsync(SefApi api, string body)
    {
        await using var connection = new NpgsqlConnection(api.Database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""
            CREATE FUNCTION sef.test_last_used() RETURNS trigger AS $$
            BEGIN
                IF NEW."LastUsedAt" IS DISTINCT FROM OLD."LastUsedAt" THEN {body} END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER trg_test_last_used BEFORE UPDATE ON sef.api_credentials FOR EACH ROW EXECUTE FUNCTION sef.test_last_used();
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task LastUsedWrite_Failure_StillAuthenticates()
    {
        await using var api = await SefApi.CreateAsync();
        var (credential, token) = api.Mint(Guid.NewGuid());
        await InstallLastUsedTriggerAsync(api, "RAISE EXCEPTION 'last use write refused';");

        var response = await api.ClientWithToken(token).GetAsync("/v1/registers");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(await LastUsed(api, credential.Id));
    }

    [Fact]
    public async Task LastUsedWrite_Slow_DoesNotBlockAuthentication()
    {
        await using var api = await SefApi.CreateAsync();
        var (credential, token) = api.Mint(Guid.NewGuid());
        await InstallLastUsedTriggerAsync(api, "PERFORM pg_sleep(15);");
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var response = await api.ClientWithToken(token).GetAsync("/v1/registers");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
        Assert.Null(await LastUsed(api, credential.Id));
    }
}
