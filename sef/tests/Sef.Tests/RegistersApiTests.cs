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
            owner.Lines.Enqueue(formatter(state, exception) + " " + exception);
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

    private static async Task<Harness> CreateAsync(SefAtkOptions? options = null)
    {
        var atk = new FakeAtkCa();
        var logs = new CapturingLoggerProvider();
        var effective = options ?? new SefAtkOptions { ApplicationId = 77 };
        var api = await SefApi.CreateAsync(atk: atk, services: s =>
        {
            s.AddSingleton<ILoggerProvider>(logs);
            s.AddSingleton(effective);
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
        var secrets = Secrets(pem, held).ToList();
        foreach (var output in new[] { text, list, h.Logs.All })
        {
            Assert.DoesNotContain("PRIVATE KEY", output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("fk1.", output);
            foreach (var secret in secrets) Assert.DoesNotContain(secret, output);
        }
        Assert.Contains(h.Logs.Lines, l => l.Contains(register.Id.ToString()));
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

        Assert.Equal(ProblemCodes.AtkRejected, (await Problem(response, HttpStatusCode.BadGateway)).Code);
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

        var problem = await Problem(await Onboard(client, register.Id), HttpStatusCode.BadRequest);

        Assert.Equal(ProblemCodes.AtkRejected, problem.Code);
        Assert.Contains("verification code expired", problem.Message);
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

        Assert.Equal(ProblemCodes.AtkUnavailable, (await Problem(await Onboard(client, register.Id), HttpStatusCode.ServiceUnavailable)).Code);
        Assert.Null((await Row(h.Api, register.Id)).EncryptedPrivateKeyPem);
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
    }

    [Fact]
    public async Task Onboard_WithPendingCoupons_Returns409()
    {
        await using var h = await CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await h.Api.AddRegisterAsync(tenant, expired: true);
        await h.Api.AddCouponAsync(register, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow);

        var response = await Onboard(h.Api.ClientFor(tenant), register.Id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(0, h.Atk.Calls);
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

        Assert.Equal(ProblemCodes.Validation, (await Problem(await Upload(client, register.Id, SelfSigned(key, subject)), HttpStatusCode.BadRequest)).Code);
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

        Assert.Equal(ProblemCodes.Validation, (await Problem(await Upload(client, register.Id, pem), HttpStatusCode.BadRequest)).Code);
    }

    [Fact]
    public async Task Certificate_StrictWithoutCaRootsAndNoHeldKey_IsDisabled()
    {
        await using var h = await CreateAsync(new SefAtkOptions { ApplicationId = 77, Strict = true });
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);
        using var key = FiscalPki.GenerateKey();

        var problem = await Problem(await Upload(client, register.Id, SelfSigned(key)), HttpStatusCode.BadRequest);

        Assert.Equal(ProblemCodes.Validation, problem.Code);
        Assert.Contains("disabled", problem.Message);
        Assert.Null((await Row(h.Api, register.Id)).CertificatePem);
    }

    [Fact]
    public async Task Certificate_ChainNotToCaRoot_IsRefused()
    {
        var ca = new FakeAtkCa();
        await using var h = await CreateAsync(new SefAtkOptions { ApplicationId = 77, CaRoots = [X509CertificateLoader.LoadCertificate(ca.Ca.RawData)] });
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);
        using var rogue = FiscalPki.GenerateKey();
        using var good = FiscalPki.GenerateKey();

        var problem = await Problem(await Upload(client, register.Id, SelfSigned(rogue)), HttpStatusCode.BadRequest);
        Assert.Equal(ProblemCodes.Validation, problem.Code);
        Assert.Contains("trusted", problem.Message);
        Assert.Null((await Row(h.Api, register.Id)).CertificatePem);

        Assert.Equal(HttpStatusCode.OK, (await Upload(client, register.Id, ca.Leaf(good, Subject))).StatusCode);
    }

    [Fact]
    public async Task Certificate_ReplacingAValidCertificateByAnUnrelatedOne_IsRefused()
    {
        await using var h = await CreateAsync();
        var client = h.Api.ClientFor(Guid.NewGuid());
        var register = await CreateRegisterAsync(client);
        using var key1 = FiscalPki.GenerateKey();
        using var key2 = FiscalPki.GenerateKey();
        var first = SelfSigned(key1);

        Assert.Equal(HttpStatusCode.OK, (await Upload(client, register.Id, first)).StatusCode);
        Assert.Equal(ProblemCodes.Validation, (await Problem(await Upload(client, register.Id, SelfSigned(key2)), HttpStatusCode.BadRequest)).Code);
        Assert.Equal(first.Trim(), (await Row(h.Api, register.Id)).CertificatePem);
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
            Assert.Equal(["id", "branch", "pos", "certificateSubject", "certificateNotAfter", "keyAvailable", "isActive"], names);
        }
        Assert.DoesNotContain("fk1.", text);
        Assert.DoesNotContain("PRIVATE", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BEGIN", text);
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
