using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pako.Api;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Services;
using Pako.Api.Services.Fiscal;
using Pako.Api.Services.Sef;
using Pako.Domain.Pos;
using Pako.Infrastructure.Identity;
using Sef.Contracts;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Issuing;

namespace Pako.Tests;

public partial class PosTests
{
    private sealed class SefHttp(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("https://sef.test/") };
    }

    private sealed class FakeSefTenants : HttpMessageHandler
    {
        public Dictionary<string, Guid> Tenants { get; } = [];
        public List<string?> Authorizations { get; } = [];
        public bool Down { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var authorization = request.Headers.Authorization;
            Authorizations.Add(authorization?.ToString());
            if (Down) throw new HttpRequestException("the SEF is down in this test");
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/v1/tenant"
                && authorization?.Parameter is { } token && Tenants.TryGetValue(token, out var tenant))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new TenantResponse(tenant, null)) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = JsonContent.Create(new ProblemResponse(ProblemCodes.Unauthorized, "A valid API credential is required.")),
            });
        }
    }

    private static string NewSefToken() =>
        "sef_" + Guid.NewGuid().ToString("N") + "_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static SefCredentialStore Credentials(Co c) => new(c.Db, Keys);

    private static void StoreCredential(Co c, Guid companyId, string token)
    {
        c.Db.SefCredentials.Add(new SefCredential
        {
            CompanyId = companyId, ProtectedToken = Keys.Protect(token, SefCredentialStore.Purpose, companyId), TenantId = companyId,
            SetAt = DateTime.UtcNow, SetByUserId = c.UserId,
        });
        c.Db.SaveChanges();
        c.Db.ChangeTracker.Clear();
    }

    private static SefClientFactory SefOver(Co c, HttpMessageHandler fake, string? token = null, bool credential = true)
    {
        if (credential && !c.Db.SefCredentials.AsNoTracking().Any(x => x.CompanyId == c.Id)) StoreCredential(c, c.Id, token ?? NewSefToken());
        return new SefClientFactory(new SefHttp(fake), Credentials(c));
    }

    private static SefCredentialController CredentialApi(Co c, ILogger<SefCredentialController>? logger = null) =>
        As(new SefCredentialController(c.Db, Credentials(c), new NullStringLocalizer<ErrorMessages>(), logger ?? NullLogger<SefCredentialController>.Instance), c.UserId);

    private static async Task<Guid> SecondCompanyAsync(Co c)
    {
        var created = await As(new CompaniesController(c.Db, new NullStringLocalizer<ErrorMessages>()), c.UserId).Create(new CreateCompanyRequest("Other Co"));
        return ((CompanyResponse)Assert.IsAssignableFrom<ObjectResult>(created.Result).Value!).Id;
    }

    private static IssueRequest SaleFor(Guid companyId) =>
        new(companyId, Guid.NewGuid(), 1, 1, SefIssuer, FiscalCouponType.Sale, new DateTimeOffset(TillNow, TimeSpan.Zero), "op",
            [new FiscalCouponLine("Laptop", "copë", 1m, 236m, 236m, "E", "TT")], [new FiscalCouponPayment(FiscalPaymentType.Cash, 236m)], 0);

    [Fact]
    public async Task PutCredential_TokenOfOtherTenant_Returns409_AndStoresNothing()
    {
        var c = await SeedAsync();
        var token = NewSefToken();
        var fake = new FakeSefTenants { Tenants = { [token] = Guid.NewGuid() } };

        var result = await CredentialApi(c).Put(c.Id, new SaveSefCredentialRequest(token), new SefClientFactory(new SefHttp(fake), Credentials(c)));

        Assert.Equal(Text("PosSefCredentialTenantMismatch"), Assert.IsType<ConflictObjectResult>(result.Result).Value);
        Assert.Equal(["Bearer " + token], fake.Authorizations);
        Assert.Empty(await c.Db.SefCredentials.AsNoTracking().ToListAsync());
        Assert.False(await c.Db.AuditEntries.AsNoTracking().AnyAsync(a => a.Action == "SefCredentialSet"));
    }

    [Fact]
    public async Task PutCredential_StoresOnlyCiphertext_GetNeverReturnsToken()
    {
        var c = await SeedAsync();
        var token = NewSefToken();
        var fake = new FakeSefTenants { Tenants = { [token] = c.Id } };
        var secret = token[(token.LastIndexOf('_') + 1)..];

        var put = await CredentialApi(c).Put(c.Id, new SaveSefCredentialRequest(token), new SefClientFactory(new SefHttp(fake), Credentials(c)));
        var saved = Assert.IsType<SefCredentialResponse>(Assert.IsType<OkObjectResult>(put.Result).Value);
        var got = Assert.IsType<SefCredentialResponse>(Assert.IsType<OkObjectResult>((await CredentialApi(c).Get(c.Id)).Result).Value);

        Assert.Equal((true, (Guid?)c.Id), (got.Configured, got.TenantId));
        Assert.NotNull(got.SetAt);
        Assert.Equal(saved, got);
        foreach (var json in new[] { JsonSerializer.Serialize(saved), JsonSerializer.Serialize(got), new SaveSefCredentialRequest(token).ToString() })
        {
            Assert.DoesNotContain(secret, json);
        }
        var row = await c.Db.SefCredentials.AsNoTracking().SingleAsync();
        Assert.Equal((c.Id, c.Id, c.UserId), (row.CompanyId, row.TenantId, row.SetByUserId));
        Assert.StartsWith("fk1.", row.ProtectedToken);
        Assert.DoesNotContain(secret, row.ProtectedToken);
        Assert.DoesNotContain(token[4..36], row.ProtectedToken);
        Assert.Equal(token, Keys.Unprotect(row.ProtectedToken, SefCredentialStore.Purpose, c.Id));
        Assert.Throws<FiscalKeyUnreadableException>(() => Keys.Unprotect(row.ProtectedToken, SefCredentialStore.Purpose, Guid.NewGuid()));
        Assert.Throws<FiscalKeyUnreadableException>(() => Keys.Unprotect(row.ProtectedToken, c.Id));
        Assert.Equal(token, await Credentials(c).GetTokenAsync(c.Id, CancellationToken.None));

        Assert.IsType<NoContentResult>(await CredentialApi(c).Delete(c.Id));
        var cleared = Assert.IsType<SefCredentialResponse>(Assert.IsType<OkObjectResult>((await CredentialApi(c).Get(c.Id)).Result).Value);
        Assert.Equal(new SefCredentialResponse(false), cleared);
        await Assert.ThrowsAsync<SefCredentialMissingException>(() => Credentials(c).GetTokenAsync(c.Id, CancellationToken.None));

        var audit = await c.Db.AuditEntries.AsNoTracking().Where(a => a.EntityType == "SefCredential").OrderBy(a => a.OccurredAtUtc).ToListAsync();
        Assert.Equal(["SefCredentialSet", "SefCredentialCleared"], audit.Select(a => a.Action));
        Assert.All(audit, a => Assert.DoesNotContain(secret, a.Changes ?? string.Empty));
        Assert.All(audit, a => Assert.DoesNotContain(token[4..36], a.Changes ?? string.Empty));
    }

    [Fact]
    public async Task PutCredential_MalformedOrRefusedOrUnreachable_StoresNothing()
    {
        var c = await SeedAsync();
        var fake = new FakeSefTenants();
        var factory = new SefClientFactory(new SefHttp(fake), Credentials(c));

        var malformed = Assert.IsType<BadRequestObjectResult>((await CredentialApi(c).Put(c.Id, new SaveSefCredentialRequest("not-a-token"), factory)).Result);
        var refused = Assert.IsType<BadRequestObjectResult>((await CredentialApi(c).Put(c.Id, new SaveSefCredentialRequest(NewSefToken()), factory)).Result);
        fake.Down = true;
        var down = Assert.IsAssignableFrom<ObjectResult>((await CredentialApi(c).Put(c.Id, new SaveSefCredentialRequest(NewSefToken()), factory)).Result);
        var noSef = Assert.IsAssignableFrom<ObjectResult>((await CredentialApi(c).Put(c.Id, new SaveSefCredentialRequest(NewSefToken()))).Result);

        Assert.Equal(Text("PosSefCredentialRefused"), malformed.Value);
        Assert.Equal(Text("PosSefCredentialRefused"), refused.Value);
        Assert.Equal((503, (object?)Text("PosSefOnboardingUnavailable")), (down.StatusCode, down.Value));
        Assert.Equal((503, (object?)Text("PosSefOnboardingUnavailable")), (noSef.StatusCode, noSef.Value));
        Assert.Equal(2, fake.Authorizations.Count);
        Assert.Empty(await c.Db.SefCredentials.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task PutCredential_NonPlatformAdmin_Forbidden()
    {
        var c = await SeedAsync();
        var admin = new AppUser { Id = Guid.NewGuid(), UserName = "root@pako.test", Email = "root@pako.test", IsPlatformAdmin = true };
        c.Db.Users.Add(admin);
        await c.Db.SaveChangesAsync();

        Assert.NotNull(typeof(SefCredentialController).GetCustomAttribute<RequirePlatformAdminAttribute>());
        Assert.Equal("api/companies/{companyId:guid}/pos/sef-credential", typeof(SefCredentialController).GetCustomAttribute<RouteAttribute>()!.Template);
        async Task<IActionResult?> Filter(Guid userId)
        {
            var http = new DefaultHttpContext { User = As(new SefCredentialController(c.Db, Credentials(c), new NullStringLocalizer<ErrorMessages>(),
                NullLogger<SefCredentialController>.Instance), userId).User };
            var context = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);
            await new PlatformAdminFilter(c.Db).OnAuthorizationAsync(context);
            return context.Result;
        }

        Assert.IsType<ForbidResult>(await Filter(c.UserId));
        Assert.Null(await Filter(admin.Id));
    }

    [Fact]
    public async Task Remote_Issue_UsesTheCompanysOwnToken()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var other = await SecondCompanyAsync(c);
        var tokenA = NewSefToken();
        var tokenB = NewSefToken();
        StoreCredential(c, other, tokenB);
        var fake = new FakeSef();
        var gateway = new HttpSefGateway(SefOver(c, fake, tokenA), InProcess(c), new NullStringLocalizer<ErrorMessages>(), NullLogger<HttpSefGateway>.Instance);

        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, gateway, new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id))).Result).StatusCode);
        await gateway.IssueAsync(new SefIssue(SaleFor(other), "b-key", false, null, Guid.NewGuid(), LinkedSefRegister), CancellationToken.None);
        await gateway.IssueAsync(new SefIssue(SaleFor(c.Id), "a-key", false, null, Guid.NewGuid(), LinkedSefRegister), CancellationToken.None);

        Assert.Equal(["Bearer " + tokenA, "Bearer " + tokenB, "Bearer " + tokenA], fake.Authorizations);
    }

    [Fact]
    public async Task Remote_Issue_NoCredential_Refused_PosSefCredentialMissing_NoSefCall()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        StoreCredential(c, await SecondCompanyAsync(c), NewSefToken());
        var fake = new FakeSef();
        var logger = new ListLogger<HttpSefGateway>();
        var gateway = new HttpSefGateway(SefOver(c, fake, credential: false), InProcess(c), new NullStringLocalizer<ErrorMessages>(), logger);

        var result = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, gateway, new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id))).Result);

        Assert.Equal((502, (object?)Text("PosSefCredentialMissing")), (result.StatusCode, result.Value));
        Assert.Empty(fake.Paths);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(c.Id.ToString()));
        await AssertNothingPersisted(c);
    }

    [Fact]
    public async Task Onboard_UsesTheCompanysToken()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var token = NewSefToken();
        StoreCredential(c, await SecondCompanyAsync(c), NewSefToken());
        var fake = new FakeSefRegisters();

        var verify = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), new AtkOptions { ApplicationId = 77 }, RemoteMode, SefOver(c, fake, token));
        var onboard = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(new CountingAtkHandler()),
            new AtkOptions { ApplicationId = 77 }, new ThrowingKeys(), RemoteMode, SefOver(c, fake));

        Assert.IsType<OkObjectResult>(verify.Result);
        Assert.IsType<OkObjectResult>(onboard.Result);
        Assert.Equal(3, fake.Authorizations.Count);
        Assert.All(fake.Authorizations, a => Assert.Equal("Bearer " + token, a));
    }

    [Fact]
    public async Task Onboard_NoCredential_Refused_PosSefCredentialMissing_NoSefCall()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var fake = new FakeSefRegisters();

        var result = Assert.IsAssignableFrom<ObjectResult>((await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"),
            AtkOver(new CountingAtkHandler()), new AtkOptions { ApplicationId = 77 }, new ThrowingKeys(), RemoteMode, SefOver(c, fake, credential: false))).Result);

        Assert.Equal((502, (object?)Text("PosSefCredentialMissing")), (result.StatusCode, result.Value));
        Assert.Empty(fake.Paths);
    }

    [Fact]
    public void SefCredential_Messages_InBothLanguages()
    {
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en");
            Assert.Equal("No fiscal service credential is set for this company.", Text("PosSefCredentialMissing"));
            Assert.Equal("This credential belongs to another company.", Text("PosSefCredentialTenantMismatch"));
            System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("sq");
            Assert.Equal("Nuk është vendosur kredenciali i shërbimit fiskal për këtë kompani.", Text("PosSefCredentialMissing"));
            Assert.Equal("Ky kredencial i përket një kompanie tjetër.", Text("PosSefCredentialTenantMismatch"));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = previous;
        }
    }

    private sealed class CaptureLogs : ILoggerProvider
    {
        public List<(string Category, string Message)> Entries { get; } = [];

        public List<(string Category, string Message)> Snapshot()
        {
            lock (Entries) return Entries.ToList();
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
                lock (owner.Entries) owner.Entries.Add((category, formatter(state, exception) + (exception is null ? "" : " | " + exception)));
            }
        }
    }

    [Fact]
    public async Task CredentialNeverLogged()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var token = NewSefToken();
        var capture = new CaptureLogs();
        var tenants = new FakeSefTenants { Tenants = { [token] = c.Id } };
        var sef = new FakeSef();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        SefClientFactory.AddHttpClient(services, new Uri("https://sef.test/"));
        services.AddHttpClient(SefClientFactory.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new ByPath(tenants, sef));
        await using var provider = services.BuildServiceProvider();
        var http = provider.GetRequiredService<IHttpClientFactory>();
        var loggers = provider.GetRequiredService<ILoggerFactory>();

        var put = await CredentialApi(c, loggers.CreateLogger<SefCredentialController>()).Put(c.Id, new SaveSefCredentialRequest(token), new SefClientFactory(http, Credentials(c)));
        Assert.IsType<OkObjectResult>(put.Result);
        var mismatch = await CredentialApi(c, loggers.CreateLogger<SefCredentialController>())
            .Put(c.Id, new SaveSefCredentialRequest(NewSefToken()), new SefClientFactory(http, Credentials(c)));
        Assert.IsType<BadRequestObjectResult>(mismatch.Result);

        var gateway = new HttpSefGateway(new SefClientFactory(http, Credentials(c)), InProcess(c), new NullStringLocalizer<ErrorMessages>(), loggers.CreateLogger<HttpSefGateway>());
        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, gateway, new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id))).Result).StatusCode);
        sef.Problem = new ProblemResponse(ProblemCodes.Unauthorized, "refused");
        sef.ProblemStatus = HttpStatusCode.Unauthorized;
        Assert.Equal(502, Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, gateway, new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id))).Result).StatusCode);

        Assert.Equal(2, sef.Authorizations.Count);
        Assert.All(sef.Authorizations, a => Assert.Equal("Bearer " + token, a));
        var entries = capture.Snapshot();
        Assert.Contains(entries, e => e.Category.StartsWith("System.Net.Http.HttpClient.sef", StringComparison.Ordinal) && e.Message.Contains("Authorization"));
        Assert.Contains(entries, e => e.Category.Contains(nameof(SefCredentialController)));
        Assert.Contains(entries, e => e.Category.Contains(nameof(HttpSefGateway)));
        var secret = token[(token.LastIndexOf('_') + 1)..];
        Assert.All(entries, e => Assert.DoesNotContain(secret, e.Message));
        Assert.All(entries, e => Assert.DoesNotContain(token[4..36], e.Message));
    }

    private sealed class ByPath(HttpMessageHandler tenants, HttpMessageHandler coupons) : DelegatingHandler
    {
        private readonly HttpMessageInvoker _tenants = new(tenants, disposeHandler: false);
        private readonly HttpMessageInvoker _coupons = new(coupons, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            (request.RequestUri!.AbsolutePath == "/v1/tenant" ? _tenants : _coupons).SendAsync(request, cancellationToken);
    }
}
