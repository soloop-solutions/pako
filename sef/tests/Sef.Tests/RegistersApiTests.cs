using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sef.Cloud.Data;
using Sef.Cloud.Services;
using Sef.Contracts;
using Sef.Fiscal.Xk;

namespace Sef.Tests;

internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public string All => string.Join("\n", Lines);

    public ILogger CreateLogger(string categoryName) => new Capturing(this);

    public void Dispose()
    {
    }

    private sealed class Capturing(CapturingLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Lines.Enqueue($"{logLevel}: {formatter(state, exception)} {exception}");
    }
}

internal sealed class FakeAtkCa : HttpMessageHandler
{
    private int _verifyCalls;
    private int _signCalls;

    public FakeAtkCa()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=ATK Test CA", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddYears(10));
        Ca = X509CertificateLoader.LoadPkcs12(ca.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    public X509Certificate2 Ca { get; }

    public int VerifyCalls => _verifyCalls;

    public int SignCalls => _signCalls;

    public int Calls => _verifyCalls + _signCalls;

    public ConcurrentQueue<(string Path, string Body)> Requests { get; } = new();

    public Func<HttpResponseMessage>? Respond { get; set; }

    public TimeSpan SignDelay { get; set; }

    public bool SignOtherKey { get; set; }

    public string Leaf(ECDsa key, string subject)
    {
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        using var leaf = request.Create(Ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2), RandomNumberGenerator.GetBytes(8));
        return leaf.ExportCertificatePem();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        Requests.Enqueue((path, body));
        if (path.StartsWith("/ca/verify/", StringComparison.Ordinal)) Interlocked.Increment(ref _verifyCalls);
        else Interlocked.Increment(ref _signCalls);
        if (Respond is not null) return Respond();
        if (SignDelay > TimeSpan.Zero && path == "/ca/signcsr") await Task.Delay(SignDelay, cancellationToken);

        if (path.StartsWith("/ca/verify/", StringComparison.Ordinal))
        {
            return Json(HttpStatusCode.OK, "{\"business_name\":\"Market Co\",\"verification_code\":\"123456\"}");
        }

        var csr = JsonDocument.Parse(body).RootElement.GetProperty("csr").GetString()!;
        var signing = CertificateRequest.LoadSigningRequestPem(csr, HashAlgorithmName.SHA256);
        string pem;
        if (SignOtherKey)
        {
            using var other = FiscalPki.GenerateKey();
            pem = Leaf(other, signing.SubjectName.Name);
        }
        else
        {
            using var leaf = signing.Create(Ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2), RandomNumberGenerator.GetBytes(8));
            pem = leaf.ExportCertificatePem();
        }
        return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { signed_certificate = pem }));
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

public class RegistersApiTests
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private const string Subject = "C=RKS, O=811234567, OU=1, L=1, CN=Market Co";
    private static readonly CreateRegisterRequest Till = new(1, 1, 811234567, "FN-0001", "Prishtinë");
    private static readonly OnboardRegisterRequest Onboarding = new("123456", "Market Co");

    private sealed record Harness(SefApi Api, FakeAtkCa Atk, CapturingLoggerProvider Logs) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Api.DisposeAsync();
    }

    private static async Task<Harness> CreateAsync(SefAtkOptions? options = null, Sef.Core.Keys.IKeyStore? keyStore = null)
    {
        var atk = new FakeAtkCa();
        var logs = new CapturingLoggerProvider();
        var effective = options ?? new SefAtkOptions { ApplicationId = 77 };
        var api = await SefApi.CreateAsync(atk: atk, services: s =>
        {
            s.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace));
            s.AddSingleton<ILoggerProvider>(logs);
            s.AddSingleton(effective);
            if (keyStore is not null) s.AddSingleton(keyStore);
        });
        return new Harness(api, atk, logs);
    }

    private static async Task<RegisterResponse> CreateRegisterAsync(HttpClient client, CreateRegisterRequest? request = null)
    {
        var response = await client.PostAsJsonAsync("/v1/registers", request ?? Till, Json);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RegisterResponse>(Json))!;
    }

    private static async Task<ProblemResponse> Problem(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ProblemResponse>(Json))!;
    }

    private static Task<HttpResponseMessage> Onboard(HttpClient client, Guid id) => client.PostAsJsonAsync($"/v1/registers/{id}/onboard", Onboarding, Json);

    private static Task<HttpResponseMessage> Upload(HttpClient client, Guid id, string pem) =>
        client.PutAsJsonAsync($"/v1/registers/{id}/certificate", new UploadCertificateRequest(pem), Json);

    private static async Task<SefRegister> Row(SefApi api, Guid id)
    {
        await using var db = api.Database.CreateContext();
        return await db.Registers.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    private static async Task HoldKeyAsync(SefApi api, Guid id, ECDsa key)
    {
        await using var db = api.Database.CreateContext();
        var row = await db.Registers.SingleAsync(r => r.Id == id);
        row.EncryptedPrivateKeyPem = api.Keys.Protect(key.ExportECPrivateKeyPem(), id);
        await db.SaveChangesAsync();
    }

    private static void AssertNoKeyMaterial(string text)
    {
        Assert.DoesNotContain("PRIVATE KEY", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fk1.", text);
        Assert.DoesNotContain("-----BEGIN", text);
    }

    private static async Task<List<SefRegisterCertificate>> History(SefApi api)
    {
        await using var db = api.Database.CreateContext();
        return await db.RegisterCertificates.AsNoTracking().OrderBy(c => c.ReplacedAt).ToListAsync();
    }

    private static string ThumbprintOf(string pem)
    {
        using var certificate = X509Certificate2.CreateFromPem(pem);
        return certificate.Thumbprint;
    }

    private static string SelfSigned(ECDsa key, string subject = Subject)
    {
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
        return cert.ExportCertificatePem();
    }

    [Fact]
    public async Task Create_StoresRegisterForTheTenant()
    {
        await using var h = await CreateAsync();
        var tenant = Guid.NewGuid();

        var created = await CreateRegisterAsync(h.Api.ClientFor(tenant));

        Assert.Equal((1, 1, false, true, (string?)null), (created.Branch, created.Pos, created.KeyAvailable, created.IsActive, created.CertificateSubject));
        var row = await Row(h.Api, created.Id);
        Assert.Equal((tenant, 811234567UL, "FN-0001", "Prishtinë", 77UL), (row.TenantId, row.BusinessId, row.NuiOrFiscalNo, row.StoreLocation, row.ApplicationId));
        Assert.Null(row.EncryptedPrivateKeyPem);
        Assert.Null(row.CertificatePem);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(1000, 1)]
    [InlineData(1, 1000)]
    public async Task Create_BranchOrPosOutOfRange_Returns400(int branch, int pos)
    {
        await using var h = await CreateAsync();

        var response = await h.Api.ClientFor(Guid.NewGuid()).PostAsJsonAsync("/v1/registers", Till with { Branch = branch, Pos = pos }, Json);

        Assert.Equal(ProblemCodes.Validation, (await Problem(response, HttpStatusCode.BadRequest)).Code);
    }

    [Fact]
    public async Task Create_DuplicateBranchPos_Returns409()
    {
        await using var h = await CreateAsync();
        var client = h.Api.ClientFor(Guid.NewGuid());
        await CreateRegisterAsync(client);

        var response = await client.PostAsJsonAsync("/v1/registers", Till with { FiscalizationNo = "FN-0002" }, Json);

        Assert.Equal(ProblemCodes.RegisterExists, (await Problem(response, HttpStatusCode.Conflict)).Code);
        await using var db = h.Api.Database.CreateContext();
        Assert.Equal(1, await db.Registers.CountAsync());
    }

    [Fact]
    public async Task Create_SameBranchPosOtherTenant_Allowed()
    {
        await using var h = await CreateAsync();

        var a = await CreateRegisterAsync(h.Api.ClientFor(Guid.NewGuid()));
        var b = await CreateRegisterAsync(h.Api.ClientFor(Guid.NewGuid()));

        Assert.NotEqual(a.Id, b.Id);
    }

    [Fact]
    public async Task Verify_CallsAtkAndReturnsBusinessName()
    {
        await using var h = await CreateAsync();
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);

        var response = await client.PostAsync($"/v1/registers/{register.Id}/verify", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<VerifyRegisterResponse>(Json))!;
        Assert.Equal(("Market Co", "123456"), (body.BusinessName, body.VerificationCode));
        var (path, sent) = Assert.Single(h.Atk.Requests);
        Assert.Equal("/ca/verify/811234567", path);
        var json = JsonDocument.Parse(sent).RootElement;
        Assert.Equal(("FN-0001", 1UL, 1UL, 77UL), (json.GetProperty("fiscalization_no").GetString(), json.GetProperty("pos_id").GetUInt64(),
            json.GetProperty("branch_id").GetUInt64(), json.GetProperty("application_id").GetUInt64()));
    }

    [Fact]
    public async Task Verify_ForeignTenantRegister_Returns404()
    {
        await using var h = await CreateAsync();
        var register = await CreateRegisterAsync(h.Api.ClientFor(Guid.NewGuid()));

        var response = await h.Api.ClientFor(Guid.NewGuid()).PostAsync($"/v1/registers/{register.Id}/verify", null);

        Assert.Equal(ProblemCodes.NotFound, (await Problem(response, HttpStatusCode.NotFound)).Code);
        Assert.Equal(0, h.Atk.Calls);
    }

    [Fact]
    public async Task Verify_AtkUnavailable_Returns503()
    {
        await using var h = await CreateAsync();
        h.Atk.Respond = () => FakeAtkCa.Json(HttpStatusCode.ServiceUnavailable, "{\"error\":\"down\"}");
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);

        var response = await client.PostAsync($"/v1/registers/{register.Id}/verify", null);

        Assert.Equal(ProblemCodes.AtkUnavailable, (await Problem(response, HttpStatusCode.ServiceUnavailable)).Code);
    }

    [Fact]
    public async Task Verify_AtkRejects_Returns400WithAtkMessage()
    {
        await using var h = await CreateAsync();
        h.Atk.Respond = () => FakeAtkCa.Json(HttpStatusCode.NotFound, "{\"error\":\"business not registered\"}");
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);

        var problem = await Problem(await client.PostAsync($"/v1/registers/{register.Id}/verify", null), HttpStatusCode.BadRequest);

        Assert.Equal(ProblemCodes.AtkRejected, problem.Code);
        Assert.Contains("business not registered", problem.Message);
    }

    [Fact]
    public async Task Verify_RegisterWithoutNui_Returns400_BeforeAtk()
    {
        await using var h = await CreateAsync();
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client, Till with { BusinessId = 0 });

        var problem = await Problem(await client.PostAsync($"/v1/registers/{register.Id}/verify", null), HttpStatusCode.BadRequest);

        Assert.Equal(ProblemCodes.Validation, problem.Code);
        Assert.Equal(0, h.Atk.Calls);
    }

    [Fact]
    public async Task Onboard_StoresProtectedKeyAndCertificate_AndNeverReturnsKey()
    {
        await using var h = await CreateAsync();
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);

        var response = await Onboard(client, register.Id);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonSerializer.Deserialize<RegisterResponse>(text, Json)!;
        Assert.True(body.KeyAvailable);
        Assert.Contains("O=811234567", body.CertificateSubject);
        Assert.NotNull(body.CertificateNotAfter);

        var row = await Row(h.Api, register.Id);
        Assert.Equal(ThumbprintOf(row.CertificatePem!), body.CertificateThumbprint);
        Assert.Empty(await History(h.Api));
        Assert.StartsWith("fk1.", row.EncryptedPrivateKeyPem);
        Assert.NotNull(row.CertificatePem);
        Assert.Equal(77UL, row.ApplicationId);
        var pem = h.Api.Keys.Unprotect(row.EncryptedPrivateKeyPem!, register.Id);
        using var held = ECDsa.Create();
        held.ImportFromPem(pem);
        using var certificate = X509Certificate2.CreateFromPem(row.CertificatePem!);
        using var certKey = certificate.GetECDsaPublicKey()!;
        Assert.Equal(held.ExportSubjectPublicKeyInfo(), certKey.ExportSubjectPublicKeyInfo());

        var sign = JsonDocument.Parse(h.Atk.Requests.Single(r => r.Path == "/ca/signcsr").Body).RootElement;
        Assert.Equal(("Market Co", "123456", 77UL), (sign.GetProperty("business_name").GetString(), sign.GetProperty("verification_code").GetString(),
            sign.GetProperty("application_id").GetUInt64()));

        var list = await client.GetStringAsync("/v1/registers");
        Assert.Equal(certificate.ExportCertificatePem(), body.CertificatePem);
        var secrets = Secrets(pem, held).ToList();
        foreach (var output in new[] { WithoutCertificatePem(text), WithoutCertificatePem(list), h.Logs.All })
        {
            Assert.DoesNotContain("PRIVATE KEY", output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("fk1.", output);
            foreach (var secret in secrets) Assert.DoesNotContain(secret, output);
        }
        var scalar = held.ExportParameters(true).D!;
        foreach (var output in new[] { text, list })
        {
            Assert.DoesNotContain(Convert.ToBase64String(scalar), output);
            Assert.DoesNotContain(Convert.ToBase64String(scalar).Replace("+", "\\u002B"), output);
            Assert.DoesNotContain(Convert.ToHexString(scalar), output, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Contains(h.Logs.Lines, l => l.Contains(register.Id.ToString()));
    }

    private static string WithoutCertificatePem(string json)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        foreach (var item in node is System.Text.Json.Nodes.JsonArray array ? array.Select(i => i!.AsObject()) : [node.AsObject()])
        {
            Assert.StartsWith("-----BEGIN CERTIFICATE-----", item["certificatePem"]!.GetValue<string>());
            item.Remove("certificatePem");
        }
        return node.ToJsonString();
    }

    private static IEnumerable<string> Secrets(string pem, ECDsa key)
    {
        var body = string.Concat(pem.Split('\n').Where(l => !l.StartsWith("-----", StringComparison.Ordinal)).Select(l => l.Trim()));
        yield return body;
        for (var i = 0; i + 24 <= body.Length; i += 24) yield return body.Substring(i, 24);
        yield return Convert.ToBase64String(key.ExportParameters(true).D!);
        yield return Convert.ToHexString(key.ExportParameters(true).D!);
    }

    [Fact]
    public async Task Onboard_CertificateForOtherKey_IsRefusedAndNothingStored()
    {
        await using var h = await CreateAsync();
        h.Atk.SignOtherKey = true;
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);

        var response = await Onboard(client, register.Id);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        AssertNoKeyMaterial(text);
        Assert.Equal(ProblemCodes.AtkRejected, JsonSerializer.Deserialize<ProblemResponse>(text, Json)!.Code);
        var row = await Row(h.Api, register.Id);
        Assert.Null(row.EncryptedPrivateKeyPem);
        Assert.Null(row.CertificatePem);
        Assert.DoesNotContain("PRIVATE KEY", h.Logs.All, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Onboard_AtkRejects_StoresNothing()
    {
        await using var h = await CreateAsync();
        h.Atk.Respond = () => FakeAtkCa.Json(HttpStatusCode.BadRequest, "{\"error\":\"verification code expired\"}");
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);

        var response = await Onboard(client, register.Id);
        AssertNoKeyMaterial(await response.Content.ReadAsStringAsync());
        var problem = await Problem(response, HttpStatusCode.BadRequest);

        Assert.Equal(ProblemCodes.AtkRejected, problem.Code);
        Assert.Contains("verification code expired", problem.Message);
        AssertNoKeyMaterial(h.Logs.All);
        var row = await Row(h.Api, register.Id);
        Assert.Null(row.EncryptedPrivateKeyPem);
        Assert.Null(row.CertificatePem);
    }

    [Fact]
    public async Task Onboard_AtkUnavailable_Returns503_StoresNothing()
    {
        await using var h = await CreateAsync();
        h.Atk.Respond = () => FakeAtkCa.Json(HttpStatusCode.BadGateway, "{\"error\":\"down\"}");
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);

        var response = await Onboard(client, register.Id);
        AssertNoKeyMaterial(await response.Content.ReadAsStringAsync());
        Assert.Equal(ProblemCodes.AtkUnavailable, (await Problem(response, HttpStatusCode.ServiceUnavailable)).Code);
        var row = await Row(h.Api, register.Id);
        Assert.Null(row.EncryptedPrivateKeyPem);
        Assert.Null(row.CertificatePem);
        AssertNoKeyMaterial(h.Logs.All);
    }

    [Fact]
    public async Task Onboard_AlreadyOnboardedActiveRegister_Returns409()
    {
        await using var h = await CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await h.Api.AddRegisterAsync(tenant);

        var response = await Onboard(h.Api.ClientFor(tenant), register.Id);

        Assert.Equal(ProblemCodes.RegisterExists, (await Problem(response, HttpStatusCode.Conflict)).Code);
        Assert.Equal(0, h.Atk.Calls);
        Assert.Equal(register.EncryptedPrivateKeyPem, (await Row(h.Api, register.Id)).EncryptedPrivateKeyPem);
    }

    [Fact]
    public async Task Onboard_ExpiredCertificate_IsReplaced()
    {
        await using var h = await CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await h.Api.AddRegisterAsync(tenant, expired: true);

        var response = await Onboard(h.Api.ClientFor(tenant), register.Id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var row = await Row(h.Api, register.Id);
        Assert.NotEqual(register.EncryptedPrivateKeyPem, row.EncryptedPrivateKeyPem);
        Assert.NotEqual(register.CertificatePem, row.CertificatePem);
        var archived = Assert.Single(await History(h.Api));
        Assert.Equal((tenant, register.Id, register.CertificatePem, ThumbprintOf(register.CertificatePem!)),
            (archived.TenantId, archived.RegisterId, archived.CertificatePem, archived.Thumbprint));
        Assert.NotNull(archived.NotAfter);
    }

    private static Sef.Core.Keys.AesGcmKeyStore OtherStore(string id) =>
        new(new Dictionary<string, byte[]> { [id] = RandomNumberGenerator.GetBytes(32) }, id, "SEF_KEY");

    [Fact]
    public async Task Onboard_UnknownKeyId_Returns503_NoAtkCall_RowUnchanged()
    {
        await using var h = await CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await h.Api.AddRegisterAsync(tenant, protectWith: OtherStore("v9"));

        var response = await Onboard(h.Api.ClientFor(tenant), register.Id);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = JsonSerializer.Deserialize<ProblemResponse>(text, Json)!;
        Assert.Equal(ProblemCodes.KeyUnavailable, problem.Code);
        Assert.Contains("'v9'", problem.Message);
        AssertNoKeyMaterial(text);
        Assert.Equal(0, h.Atk.Calls);
        var row = await Row(h.Api, register.Id);
        Assert.Equal((register.CertificatePem, register.EncryptedPrivateKeyPem), (row.CertificatePem, row.EncryptedPrivateKeyPem));
        Assert.Empty(await History(h.Api));
    }

    [Fact]
    public async Task Onboard_KeyStoreWithNoKeys_Returns503_NoAtkCall()
    {
        await using var h = await CreateAsync(keyStore: new Sef.Core.Keys.AesGcmKeyStore(new Dictionary<string, byte[]>(), null, "SEF_KEY"));
        var tenant = Guid.NewGuid();
        var register = await h.Api.AddRegisterAsync(tenant, protectWith: OtherStore("v1"));

        var response = await Onboard(h.Api.ClientFor(tenant), register.Id);

        Assert.Equal(ProblemCodes.KeyUnavailable, (await Problem(response, HttpStatusCode.ServiceUnavailable)).Code);
        Assert.Equal(0, h.Atk.Calls);
        Assert.Equal(register.EncryptedPrivateKeyPem, (await Row(h.Api, register.Id)).EncryptedPrivateKeyPem);
    }

    [Fact]
    public async Task Onboard_WrongKeyBytes_Returns409_WithoutFlag_AndReplacedAndArchivedWithFlag()
    {
        await using var h = await CreateAsync();
        var tenant = Guid.NewGuid();
        var client = h.Api.ClientFor(tenant);
        var register = await h.Api.AddRegisterAsync(tenant, protectWith: OtherStore(Sef.Core.Keys.AesGcmKeyStore.DevKeyId));

        var refused = await Onboard(client, register.Id);

        Assert.Equal(ProblemCodes.KeyUnreadable, (await Problem(refused, HttpStatusCode.Conflict)).Code);
        Assert.Equal(0, h.Atk.Calls);
        Assert.Equal(register.EncryptedPrivateKeyPem, (await Row(h.Api, register.Id)).EncryptedPrivateKeyPem);
        Assert.Empty(await History(h.Api));

        var replaced = await client.PostAsJsonAsync($"/v1/registers/{register.Id}/onboard", Onboarding with { ReplaceUnreadableKey = true }, Json);

        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.True((await replaced.Content.ReadFromJsonAsync<RegisterResponse>(Json))!.KeyAvailable);
        var row = await Row(h.Api, register.Id);
        Assert.NotEqual(register.EncryptedPrivateKeyPem, row.EncryptedPrivateKeyPem);
        var archived = Assert.Single(await History(h.Api));
        Assert.Equal((tenant, register.CertificatePem), (archived.TenantId, archived.CertificatePem));
        var critical = Assert.Single(h.Logs.Lines, l => l.StartsWith("Critical:", StringComparison.Ordinal));
        Assert.Contains(register.Id.ToString(), critical);
        Assert.Contains("key id dev", critical);
        AssertNoKeyMaterial(critical);
        Assert.DoesNotContain(register.EncryptedPrivateKeyPem!, critical);
        AssertNoKeyMaterial(h.Logs.All);
    }

    [Fact]
    public void OnboardRequest_ToString_RedactsTheVerificationCode()
    {
        Assert.DoesNotContain("123456", Onboarding.ToString());
        Assert.DoesNotContain("x".PadLeft(10, 'x'), new UploadCertificateRequest("x".PadLeft(10, 'x')).ToString());
    }

    [Fact]
    public async Task Onboard_TwoAtOnce_CallAtkOnce()
    {
        await using var h = await CreateAsync();
        h.Atk.SignDelay = TimeSpan.FromMilliseconds(500);
        var tenant = Guid.NewGuid();
        var register = await CreateRegisterAsync(h.Api.ClientFor(tenant));

        var responses = await Task.WhenAll(Onboard(h.Api.ClientFor(tenant), register.Id), Onboard(h.Api.ClientFor(tenant), register.Id));

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], responses.Select(r => r.StatusCode).OrderBy(s => s));
        Assert.Equal(1, h.Atk.SignCalls);
        var refused = responses.Single(r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(ProblemCodes.OnboardingInProgress, (await refused.Content.ReadFromJsonAsync<ProblemResponse>(Json))!.Code);
        Assert.Empty(await History(h.Api));
    }

    [Fact]
    public async Task Onboard_WithPendingCoupons_Returns409()
    {
        await using var h = await CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await h.Api.AddRegisterAsync(tenant, expired: true);
        await h.Api.AddCouponAsync(register, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow);

        var response = await Onboard(h.Api.ClientFor(tenant), register.Id);

        Assert.Equal(ProblemCodes.PendingCoupons, (await Problem(response, HttpStatusCode.Conflict)).Code);
        Assert.Equal(0, h.Atk.Calls);
        var row = await Row(h.Api, register.Id);
        Assert.Equal((register.CertificatePem, register.EncryptedPrivateKeyPem), (row.CertificatePem, row.EncryptedPrivateKeyPem));
        Assert.Empty(await History(h.Api));
    }

    [Fact]
    public async Task Onboard_RegisterWithoutNui_Returns400_BeforeAtk()
    {
        await using var h = await CreateAsync();
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client, Till with { BusinessId = 0 });

        Assert.Equal(ProblemCodes.Validation, (await Problem(await Onboard(client, register.Id), HttpStatusCode.BadRequest)).Code);
        Assert.Equal(0, h.Atk.Calls);
    }

    [Fact]
    public async Task Onboard_ForeignTenantRegister_Returns404()
    {
        await using var h = await CreateAsync();
        var register = await CreateRegisterAsync(h.Api.ClientFor(Guid.NewGuid()));

        var response = await Onboard(h.Api.ClientFor(Guid.NewGuid()), register.Id);

        Assert.Equal(ProblemCodes.NotFound, (await Problem(response, HttpStatusCode.NotFound)).Code);
        Assert.Equal(0, h.Atk.Calls);
        Assert.Null((await Row(h.Api, register.Id)).CertificatePem);
    }

    [Fact]
    public async Task Certificate_UploadWithPrivateKey_IsRefused_AndNotStored()
    {
        await using var h = await CreateAsync();
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);
        using var key = FiscalPki.GenerateKey();

        var response = await Upload(client, register.Id, SelfSigned(key) + key.ExportPkcs8PrivateKeyPem());

        Assert.Equal(ProblemCodes.Validation, (await Problem(response, HttpStatusCode.BadRequest)).Code);
        var row = await Row(h.Api, register.Id);
        Assert.Null(row.CertificatePem);
        Assert.Null(row.EncryptedPrivateKeyPem);
        Assert.DoesNotContain("PRIVATE KEY", h.Logs.All, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Certificate_ForDifferentKey_IsRefused()
    {
        await using var h = await CreateAsync();
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);
        using var held = FiscalPki.GenerateKey();
        await HoldKeyAsync(h.Api, register.Id, held);
        using var stranger = FiscalPki.GenerateKey();

        var refused = await Upload(client, register.Id, SelfSigned(stranger));

        Assert.Equal(ProblemCodes.Validation, (await Problem(refused, HttpStatusCode.BadRequest)).Code);
        Assert.Null((await Row(h.Api, register.Id)).CertificatePem);
        var accepted = await Upload(client, register.Id, SelfSigned(held));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.True((await accepted.Content.ReadFromJsonAsync<RegisterResponse>(Json))!.KeyAvailable);
    }

    [Theory]
    [InlineData("C=RKS, O=999999999, OU=1, L=1, CN=X")]
    [InlineData("C=RKS, O=811234567, OU=2, L=1, CN=X")]
    [InlineData("C=RKS, O=811234567, OU=1, L=9, CN=X")]
    [InlineData("CN=X")]
    public async Task Certificate_ForOtherBusinessOrPos_IsRefused(string subject)
    {
        await using var h = await CreateAsync();
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);
        using var key = FiscalPki.GenerateKey();
        await HoldKeyAsync(h.Api, register.Id, key);

        var problem = await Problem(await Upload(client, register.Id, SelfSigned(key, subject)), HttpStatusCode.BadRequest);
        Assert.Equal(ProblemCodes.Validation, problem.Code);
        Assert.Contains("another business", problem.Message);
        Assert.Null((await Row(h.Api, register.Id)).CertificatePem);
    }

    [Theory]
    [InlineData("x")]
    [InlineData("-----BEGIN CERTIFICATE-----\nnot a certificate\n-----END CERTIFICATE-----")]
    public async Task Certificate_Malformed_Returns400(string pem)
    {
        await using var h = await CreateAsync();
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);
        using var key = FiscalPki.GenerateKey();
        await HoldKeyAsync(h.Api, register.Id, key);

        var problem = await Problem(await Upload(client, register.Id, pem), HttpStatusCode.BadRequest);
        Assert.Equal(ProblemCodes.Validation, problem.Code);
        Assert.Contains("not a valid", problem.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Certificate_WithoutHeldKey_IsRefused_OnboardFirst(bool strict)
    {
        await using var h = await CreateAsync(new SefAtkOptions { ApplicationId = 77, Strict = strict });
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);
        using var key = FiscalPki.GenerateKey();

        var problem = await Problem(await Upload(client, register.Id, SelfSigned(key)), HttpStatusCode.BadRequest);

        Assert.Equal(ProblemCodes.Validation, problem.Code);
        Assert.Contains("onboard", problem.Message);
        Assert.Null((await Row(h.Api, register.Id)).CertificatePem);
    }

    [Fact]
    public async Task Certificate_MultiValuedSubject_Returns400()
    {
        await using var h = await CreateAsync();
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);
        using var key = FiscalPki.GenerateKey();
        await HoldKeyAsync(h.Api, register.Id, key);

        var writer = new System.Formats.Asn1.AsnWriter(System.Formats.Asn1.AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSetOf())
            {
                foreach (var (oid, value) in new[] { ("2.5.4.10", "811234567"), ("2.5.4.11", "1") })
                {
                    using (writer.PushSequence())
                    {
                        writer.WriteObjectIdentifier(oid);
                        writer.WriteCharacterString(System.Formats.Asn1.UniversalTagNumber.UTF8String, value);
                    }
                }
            }
        }
        var multiValued = new X500DistinguishedName(writer.Encode());
        Assert.True(multiValued.EnumerateRelativeDistinguishedNames().First().HasMultipleElements);
        using var cert = new CertificateRequest(multiValued, key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));

        var response = await Upload(client, register.Id, cert.ExportCertificatePem());

        var problem = await Problem(response, HttpStatusCode.BadRequest);
        Assert.Equal(ProblemCodes.Validation, problem.Code);
        Assert.Contains("not a valid", problem.Message);
    }

    [Fact]
    public async Task Certificate_ChainNotToCaRoot_IsRefused()
    {
        var ca = new FakeAtkCa();
        await using var h = await CreateAsync(new SefAtkOptions { ApplicationId = 77, CaRoots = [X509CertificateLoader.LoadCertificate(ca.Ca.RawData)] });
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);
        using var good = FiscalPki.GenerateKey();
        await HoldKeyAsync(h.Api, register.Id, good);

        var problem = await Problem(await Upload(client, register.Id, SelfSigned(good)), HttpStatusCode.BadRequest);
        Assert.Equal(ProblemCodes.Validation, problem.Code);
        Assert.Contains("trusted", problem.Message);
        Assert.Null((await Row(h.Api, register.Id)).CertificatePem);

        Assert.Equal(HttpStatusCode.OK, (await Upload(client, register.Id, ca.Leaf(good, Subject))).StatusCode);
    }

    [Fact]
    public async Task Certificate_Replacement_ArchivesTheOldCertificate_WriteOnce()
    {
        await using var h = await CreateAsync();
        var tenant = Guid.NewGuid();
        var client = h.Api.ClientFor(tenant);
        var register = await CreateRegisterAsync(client);
        using var key = FiscalPki.GenerateKey();
        await HoldKeyAsync(h.Api, register.Id, key);
        var first = SelfSigned(key);
        var second = SelfSigned(key, "C=RKS, O=811234567, OU=1, L=1, CN=Renewed");

        Assert.Equal(HttpStatusCode.OK, (await Upload(client, register.Id, first)).StatusCode);
        Assert.Empty(await History(h.Api));
        Assert.Equal(HttpStatusCode.OK, (await Upload(client, register.Id, first)).StatusCode);
        Assert.Empty(await History(h.Api));
        Assert.Equal(HttpStatusCode.OK, (await Upload(client, register.Id, second)).StatusCode);

        Assert.Equal(second.Trim(), (await Row(h.Api, register.Id)).CertificatePem);
        var archived = Assert.Single(await History(h.Api));
        Assert.Equal((tenant, register.Id, first.Trim(), ThumbprintOf(first)), (archived.TenantId, archived.RegisterId, archived.CertificatePem, archived.Thumbprint));

        await using var db = h.Api.Database.CreateContext();
        foreach (var sql in new[]
        {
            "UPDATE sef.register_certificates SET \"Thumbprint\" = 'x'",
            "UPDATE sef.register_certificates SET \"ReplacedAt\" = now()",
            "DELETE FROM sef.register_certificates",
            "TRUNCATE sef.register_certificates",
        })
        {
            var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql));
            Assert.Contains("write-once", error.MessageText);
        }
        Assert.Single(await History(h.Api));
    }

    private static async Task<List<SefAuditEvent>> Events(SefApi api, string kind)
    {
        await using var db = api.Database.CreateContext();
        return await db.AuditEvents.AsNoTracking().Where(e => e.Kind == kind).ToListAsync();
    }

    [Fact]
    public async Task Create_WritesOneRegisterCreatedEvent_RefusedCreateWritesNone()
    {
        await using var h = await CreateAsync();
        var tenant = Guid.NewGuid();
        var (credential, token) = h.Api.Mint(tenant);
        var client = h.Api.ClientWithToken(token);

        var register = await CreateRegisterAsync(client);
        var duplicate = await client.PostAsJsonAsync("/v1/registers", Till with { FiscalizationNo = "FN-0002" }, Json);
        var outOfRange = await client.PostAsJsonAsync("/v1/registers", Till with { Branch = 0 }, Json);

        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, outOfRange.StatusCode);
        var created = Assert.Single(await Events(h.Api, AuditKinds.RegisterCreated));
        Assert.Equal((tenant, (Guid?)credential.Id, (Guid?)register.Id), (created.TenantId, created.CredentialId, created.RegisterId));
        Assert.Contains("branch 1, POS 1", created.Detail);
        Assert.DoesNotContain(token, created.Detail);
    }

    [Fact]
    public async Task Certificate_Upload_WritesOneCertificateUploadedEvent_RefusedOrUnchangedWritesNone()
    {
        await using var h = await CreateAsync();
        var tenant = Guid.NewGuid();
        var (credential, token) = h.Api.Mint(tenant);
        var client = h.Api.ClientWithToken(token);
        var register = await CreateRegisterAsync(client);
        using var key = FiscalPki.GenerateKey();
        using var other = FiscalPki.GenerateKey();
        await HoldKeyAsync(h.Api, register.Id, key);
        var pem = SelfSigned(key);

        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(client, register.Id, SelfSigned(other))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(client, register.Id, pem + key.ExportPkcs8PrivateKeyPem())).StatusCode);
        Assert.Empty(await Events(h.Api, AuditKinds.CertificateUploaded));

        Assert.Equal(HttpStatusCode.OK, (await Upload(client, register.Id, pem)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Upload(client, register.Id, pem)).StatusCode);

        var uploaded = Assert.Single(await Events(h.Api, AuditKinds.CertificateUploaded));
        Assert.Equal((tenant, (Guid?)credential.Id, (Guid?)register.Id), (uploaded.TenantId, uploaded.CredentialId, uploaded.RegisterId));
        Assert.Contains(ThumbprintOf(pem), uploaded.Detail);
        AssertNoKeyMaterial(uploaded.Detail!);
    }

    [Fact]
    public async Task Certificate_ForeignTenantRegister_Returns404()
    {
        await using var h = await CreateAsync();
        var register = await CreateRegisterAsync(h.Api.ClientFor(Guid.NewGuid()));
        using var key = FiscalPki.GenerateKey();

        var response = await Upload(h.Api.ClientFor(Guid.NewGuid()), register.Id, SelfSigned(key));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null((await Row(h.Api, register.Id)).CertificatePem);
    }

    [Fact]
    public async Task Register_List_NeverExposesKeyColumn()
    {
        await using var h = await CreateAsync();
        var tenant = Guid.NewGuid();
        var client = h.Api.ClientFor(tenant);
        var register = await CreateRegisterAsync(client);
        Assert.Equal(HttpStatusCode.OK, (await Onboard(client, register.Id)).StatusCode);
        await h.Api.AddRegisterAsync(tenant, branch: 2);

        var text = await client.GetStringAsync("/v1/registers");

        var items = JsonDocument.Parse(text).RootElement.EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        foreach (var item in items)
        {
            var names = item.EnumerateObject().Select(p => p.Name).ToList();
            Assert.Equal(["id", "branch", "pos", "certificateSubject", "certificateNotAfter", "keyAvailable", "isActive", "certificateThumbprint", "certificatePem", "couponIdFloor", "dailyNumberFloor", "dailyNumberFloorDate"], names);
        }
        Assert.DoesNotContain("fk1.", text);
        Assert.DoesNotContain("PRIVATE", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(text.Split("BEGIN").Length - 1, text.Split("BEGIN CERTIFICATE").Length - 1);
        Assert.Contains("BEGIN CERTIFICATE", text);
    }

    [Fact]
    public async Task Issue_RegisterWithoutNui_Returns409_RegisterNotReady()
    {
        await using var h = await CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await h.Api.AddRegisterAsync(tenant);
        await using (var db = h.Api.Database.CreateContext())
        {
            await db.Registers.Where(r => r.Id == register.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.BusinessId, 0UL));
        }
        var request = new IssueCouponRequest("key-1", register.Id, CouponKind.Sale, DateTimeOffset.UtcNow, "operator-1",
            [new IssueLine("Kafe", 2m, 1.50m, 3.00m, "E", "TT", "ITEM-001", "cope")], [new IssuePayment(PaymentKind.Cash, 3.00m)], null, 0m);

        var response = await h.Api.ClientFor(tenant).PostAsJsonAsync("/v1/coupons", request, Json);

        Assert.Equal(ProblemCodes.RegisterNotReady, (await Problem(response, HttpStatusCode.Conflict)).Code);
        await using var check = h.Api.Database.CreateContext();
        Assert.Equal(0, await check.Coupons.CountAsync());
    }
}
