using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Pako.Api;
using Pako.Api.Contracts;
using Pako.Api.Services;
using Pako.Api.Services.Fiscal;
using Pako.Api.Services.Sef;
using Pako.Domain.Pos;
using Sef.Client;
using Sef.Contracts;
using Sef.Fiscal.Xk;
using RegisterResponse = Pako.Api.Contracts.RegisterResponse;
using SefRegisterResponse = Sef.Contracts.RegisterResponse;

namespace Pako.Tests;

public partial class PosTests
{
    private static readonly SefModeOptions RemoteMode = new() { Mode = SefMode.Remote };

    private sealed class FakeSefRegisters : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

        public Guid SefId { get; } = Guid.NewGuid();
        public List<string> Paths { get; } = [];
        public List<string?> Authorizations { get; } = [];
        public List<CreateRegisterRequest> Created { get; } = [];
        public List<OnboardRegisterRequest> Onboarded { get; } = [];
        public List<UploadCertificateRequest> Uploaded { get; } = [];
        public List<NumberingFloorRequest> Floors { get; } = [];
        public List<SefRegisterResponse> Existing { get; } = [];
        public string CertificatePem { get; set; } = TillCertificate(811234567).CertificatePem;
        public string? ProblemOn { get; set; }
        public ProblemResponse? Problem { get; set; }
        public HttpStatusCode ProblemStatus { get; set; } = HttpStatusCode.Conflict;
        public bool Down { get; set; }
        public Guid? BoundTenant { get; set; }
        public List<Guid> Binds { get; } = [];

        public SefRegisterResponse Onboard(string pem)
        {
            using var certificate = X509Certificate2.CreateFromPem(pem);
            return new SefRegisterResponse(SefId, 1, 1, certificate.Subject, new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero), true, true,
                certificate.Thumbprint, pem);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var route = $"{request.Method} {path}";
            Authorizations.Add(request.Headers.Authorization?.ToString());
            Paths.Add(route);
            if (Down) throw new HttpRequestException("the SEF is down in this test");
            if (Problem is { } problem && ProblemOn is not null && route.EndsWith(ProblemOn, StringComparison.Ordinal)) return Reply(ProblemStatus, problem);
            if (request.Method == HttpMethod.Put && path == "/v1/local/tenant")
            {
                var bind = (await request.Content!.ReadFromJsonAsync<LocalTenantRequest>(Json, cancellationToken))!;
                Binds.Add(bind.TenantId);
                if (BoundTenant is { } bound && bound != bind.TenantId) return Reply(HttpStatusCode.Conflict, new ProblemResponse(ProblemCodes.TenantTaken, "taken"));
                BoundTenant = bind.TenantId;
                return Reply(HttpStatusCode.OK, new TenantResponse(bind.TenantId, null));
            }
            if (request.Method == HttpMethod.Post && path == "/v1/registers")
            {
                Created.Add((await request.Content!.ReadFromJsonAsync<CreateRegisterRequest>(Json, cancellationToken))!);
                return Reply(HttpStatusCode.Created, new SefRegisterResponse(SefId, 1, 1, null, null, false, true));
            }
            if (request.Method == HttpMethod.Get && path == "/v1/registers") return Reply(HttpStatusCode.OK, Existing.ToArray());
            if (request.Method == HttpMethod.Post && path == $"/v1/registers/{SefId}/verify")
            {
                return Reply(HttpStatusCode.OK, new VerifyRegisterResponse("Market Co", "654321"));
            }
            if (request.Method == HttpMethod.Post && path == $"/v1/registers/{SefId}/onboard")
            {
                Onboarded.Add((await request.Content!.ReadFromJsonAsync<OnboardRegisterRequest>(Json, cancellationToken))!);
                return Reply(HttpStatusCode.OK, Onboard(CertificatePem));
            }
            if (request.Method == HttpMethod.Put && path == $"/v1/registers/{SefId}/numbering-floor")
            {
                var floor = (await request.Content!.ReadFromJsonAsync<NumberingFloorRequest>(Json, cancellationToken))!;
                Floors.Add(floor);
                return Reply(HttpStatusCode.OK, new SefRegisterResponse(SefId, 1, 1, null, null, true, true, null, null,
                    floor.CouponIdFloor, floor.DailyNumberFloor, floor.DailyNumberFloorDate));
            }
            if (request.Method == HttpMethod.Put && path == $"/v1/registers/{SefId}/certificate")
            {
                var upload = (await request.Content!.ReadFromJsonAsync<UploadCertificateRequest>(Json, cancellationToken))!;
                Uploaded.Add(upload);
                return Reply(HttpStatusCode.OK, Onboard(upload.CertificatePem.Trim()));
            }
            return Reply(HttpStatusCode.NotFound, new ProblemResponse(ProblemCodes.NotFound, "none"));
        }

        private static HttpResponseMessage Reply<T>(HttpStatusCode status, T body) => new(status) { Content = JsonContent.Create(body, options: Json) };
    }

    private sealed class CountingAtkHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            throw new HttpRequestException("ATK must not be called from PAKO in Remote mode");
        }
    }

    private static AtkFiscalClient AtkOver(CountingAtkHandler atk) => new(new HttpClient(atk) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) });

    private async Task<(Co C, RegisterResponse Register)> UnlinkedRegisterAsync(string? fiscalizationNumber = "FN-1")
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var entity = await c.Db.PosRegisters.SingleAsync();
        entity.FiscalizationNumber = fiscalizationNumber;
        await c.Db.SaveChangesAsync();
        return (c, register);
    }

    private static async Task<PosRegister> ReloadRegisterAsync(Co c) => await c.Db.PosRegisters.AsNoTracking().SingleAsync();

    [Fact]
    public async Task Remote_Onboard_CallsSefClient_NeverReadsLocalKey()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var fake = new FakeSefRegisters();
        var atk = new CountingAtkHandler();

        var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(atk), new AtkOptions { ApplicationId = 77 },
            new ThrowingKeys(), RemoteMode, SefOver(c, fake));

        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(["POST /v1/registers", $"POST /v1/registers/{fake.SefId}/onboard"], fake.Paths);
        var created = Assert.Single(fake.Created);
        Assert.Equal((1, 1, 811234567UL, "FN-1", "Prishtinë"), (created.Branch, created.Pos, created.BusinessId, created.FiscalizationNo, created.StoreLocation));
        var onboarded = Assert.Single(fake.Onboarded);
        Assert.Equal(("123456", "Market Co", false), (onboarded.VerificationCode, onboarded.BusinessName, onboarded.ReplaceUnreadableKey));
        Assert.Equal(0, atk.Calls);
        Assert.Null((await ReloadRegisterAsync(c)).EncryptedPrivateKeyPem);
    }

    [Fact]
    public async Task Remote_Onboard_StoresSefRegisterId_AndPublicCertificateData_Only()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var fake = new FakeSefRegisters();
        var expected = fake.Onboard(fake.CertificatePem);

        var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(new CountingAtkHandler()),
            new AtkOptions { ApplicationId = 77 }, new ThrowingKeys(), RemoteMode, SefOver(c, fake));

        var response = (AtkOnboardResponse)Assert.IsType<OkObjectResult>(result.Result).Value!;
        Assert.Equal((expected.CertificateNotAfter!.Value.UtcDateTime, expected.CertificateThumbprint), (response.CertificateExpiry, response.Thumbprint));
        var entity = await ReloadRegisterAsync(c);
        Assert.Equal(fake.SefId, entity.SefRegisterId);
        Assert.Equal((fake.CertificatePem.Trim(), expected.CertificateThumbprint, expected.CertificateNotAfter.Value.UtcDateTime),
            (entity.CertificatePem, entity.CertificateThumbprint, entity.CertificateNotAfter));
        Assert.Null(entity.EncryptedPrivateKeyPem);
        Assert.DoesNotContain("PRIVATE KEY", entity.CertificatePem);

        fake.CertificatePem = TillCertificate(811234567).CertificatePem;
        var again = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(new CountingAtkHandler()),
            new AtkOptions { ApplicationId = 77 }, new ThrowingKeys(), RemoteMode, SefOver(c, fake));

        Assert.IsType<OkObjectResult>(again.Result);
        Assert.Single(fake.Created);
        Assert.Equal(fake.CertificatePem.Trim(), (await ReloadRegisterAsync(c)).CertificatePem);
        Assert.Equal(1, await c.Db.PosRegisterCertificateHistory.CountAsync());
    }

    [Fact]
    public async Task Remote_Onboard_RegisterExistsAtSef_IsRefused_NotAdopted()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var fake = new FakeSefRegisters
        {
            ProblemOn = "POST /v1/registers", Problem = new ProblemResponse(ProblemCodes.RegisterExists, "exists"), ProblemStatus = HttpStatusCode.Conflict,
        };
        fake.Existing.Add(new SefRegisterResponse(fake.SefId, 1, 1, null, null, true, true));

        var onboard = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(new CountingAtkHandler()),
            new AtkOptions { ApplicationId = 77 }, new ThrowingKeys(), RemoteMode, SefOver(c, fake));
        var verify = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), new AtkOptions { ApplicationId = 77 }, RemoteMode, SefOver(c, fake));

        foreach (var result in new[] { onboard.Result, verify.Result })
        {
            var error = Assert.IsAssignableFrom<ObjectResult>(result);
            Assert.Equal((409, (object?)Text("PosSefRegisterConflict")), (error.StatusCode, error.Value));
        }
        Assert.Equal(["POST /v1/registers", "POST /v1/registers"], fake.Paths);
        Assert.Empty(fake.Onboarded);
        var entity = await ReloadRegisterAsync(c);
        Assert.Equal(((Guid?)null, (string?)null, (string?)null), (entity.SefRegisterId, entity.CertificatePem, entity.EncryptedPrivateKeyPem));
    }

    [Fact]
    public async Task Remote_Onboard_PendingPakoCoupons_RefusedBeforeSef()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            Assert.IsType<OkObjectResult>((await Pos(c).SaveCertificate(c.Id, register.Id, new SaveRegisterCertificateRequest(certificate), new AtkOptions(), Keys)).Result);
            Assert.IsAssignableFrom<ObjectResult>(await Submit(c, Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) },
                fiscal: SignedCoupon(key, PosService.CouponIdFor(1, 1, 1), 1m, 236m))));
        }
        Assert.Equal(AtkStatus.Pending, (await c.Db.FiscalDocuments.AsNoTracking().SingleAsync()).AtkStatus);
        var fake = new FakeSefRegisters();

        var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(new CountingAtkHandler()),
            new AtkOptions { ApplicationId = 77 }, new ThrowingKeys(), RemoteMode, SefOver(c, fake));

        Assert.Equal(Text("PosReonboardPendingCoupons"), Assert.IsType<BadRequestObjectResult>(result.Result).Value);
        Assert.Empty(fake.Paths);
        Assert.Null((await ReloadRegisterAsync(c)).SefRegisterId);
    }

    [Fact]
    public async Task Remote_WithoutSefClient_Returns503_AndNeverTouchesTheKey()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var (key, pem) = TillCertificate(811234567);
        key.Dispose();

        var results = new[]
        {
            (await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), new AtkOptions { ApplicationId = 77 }, RemoteMode)).Result,
            (await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(new CountingAtkHandler()),
                new AtkOptions { ApplicationId = 77 }, new ThrowingKeys(), RemoteMode)).Result,
            (await Pos(c).SaveCertificate(c.Id, register.Id, new SaveRegisterCertificateRequest(pem), new AtkOptions(), new ThrowingKeys(), RemoteMode)).Result,
        };

        foreach (var result in results)
        {
            var error = Assert.IsAssignableFrom<ObjectResult>(result);
            Assert.Equal((503, (object?)Text("PosSefOnboardingUnavailable")), (error.StatusCode, error.Value));
        }
    }

    [Fact]
    public async Task Remote_Verify_CreatesSefRegister_AndNeverCallsAtk()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var fake = new FakeSefRegisters();
        var atk = new CountingAtkHandler();

        var result = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(atk), new AtkOptions { ApplicationId = 77 }, RemoteMode, SefOver(c, fake));

        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(["POST /v1/registers", $"POST /v1/registers/{fake.SefId}/verify"], fake.Paths);
        Assert.Equal(0, atk.Calls);
        Assert.Equal(fake.SefId, (await ReloadRegisterAsync(c)).SefRegisterId);
    }

    [Theory]
    [InlineData(ProblemCodes.KeyUnavailable, HttpStatusCode.ServiceUnavailable, 503, "PosFiscalKeyUnavailable")]
    [InlineData(ProblemCodes.PendingCoupons, HttpStatusCode.Conflict, 400, "PosReonboardPendingCoupons")]
    [InlineData(ProblemCodes.AtkRejected, HttpStatusCode.UnprocessableEntity, 502, "PosCertificateKeyMismatch")]
    [InlineData(ProblemCodes.OnboardingInProgress, HttpStatusCode.Conflict, 409, "PosSefOnboardingInProgress")]
    [InlineData(ProblemCodes.KeyUnreadable, HttpStatusCode.Conflict, 409, "PosSefKeyUnreadable")]
    [InlineData(ProblemCodes.RegisterExists, HttpStatusCode.Conflict, 409, "PosSefRegisterAlreadyOnboarded")]
    [InlineData(ProblemCodes.CertificateExpired, HttpStatusCode.Conflict, 400, "PosCertificateExpired")]
    [InlineData(ProblemCodes.Unauthorized, HttpStatusCode.Unauthorized, 502, "PosSefCredentialRefused")]
    [InlineData(ProblemCodes.Forbidden, HttpStatusCode.Forbidden, 502, "PosSefCredentialRefused")]
    [InlineData(ProblemCodes.AtkUnavailable, HttpStatusCode.ServiceUnavailable, 503, "PosSefOnboardingUnavailable")]
    public async Task Remote_Onboard_MapsKeyUnavailable_PendingCoupons_Mismatch(string code, HttpStatusCode status, int expectedStatus, string expectedKey)
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var fake = new FakeSefRegisters { ProblemOn = "/onboard", Problem = new ProblemResponse(code, "sef says no"), ProblemStatus = status };

        var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(new CountingAtkHandler()),
            new AtkOptions { ApplicationId = 77 }, new ThrowingKeys(), RemoteMode, SefOver(c, fake));

        var error = Assert.IsAssignableFrom<ObjectResult>(result.Result);
        Assert.Equal((expectedStatus, (object?)Text(expectedKey)), (error.StatusCode, error.Value));
        var entity = await ReloadRegisterAsync(c);
        Assert.Equal((fake.SefId, (string?)null, (string?)null), (entity.SefRegisterId, entity.CertificatePem, entity.EncryptedPrivateKeyPem));
    }

    [Theory]
    [InlineData(ProblemCodes.Validation, HttpStatusCode.BadRequest, "PosSefOnboardingRefused")]
    [InlineData(ProblemCodes.AtkRejected, HttpStatusCode.BadRequest, "PosSefAtkRejected")]
    [InlineData(ProblemCodes.RegisterNotReady, HttpStatusCode.Conflict, "PosSefOnboardingRefused")]
    [InlineData(ProblemCodes.NotFound, HttpStatusCode.NotFound, "PosSefRegisterNotLinked")]
    public async Task Remote_Onboard_OtherRefusals_AreLocalized_NotTheSefText(string code, HttpStatusCode status, string expectedKey)
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var fake = new FakeSefRegisters { ProblemOn = "/onboard", Problem = new ProblemResponse(code, "sef says no"), ProblemStatus = status };

        var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(new CountingAtkHandler()),
            new AtkOptions { ApplicationId = 77 }, new ThrowingKeys(), RemoteMode, SefOver(c, fake));

        var error = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal(Text(expectedKey), error.Value);
        Assert.DoesNotContain("sef says no", (string)error.Value!);
    }

    [Fact]
    public async Task Remote_Onboard_SefDown_Returns503()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var fake = new FakeSefRegisters { Down = true };

        var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(new CountingAtkHandler()),
            new AtkOptions { ApplicationId = 77 }, new ThrowingKeys(), RemoteMode, SefOver(c, fake));

        var error = Assert.IsAssignableFrom<ObjectResult>(result.Result);
        Assert.Equal((503, (object?)Text("PosSefOnboardingUnavailable")), (error.StatusCode, error.Value));
        Assert.Null((await ReloadRegisterAsync(c)).SefRegisterId);
    }

    [Fact]
    public async Task Remote_UploadCertificate_GoesToSef()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var fake = new FakeSefRegisters();
        var (key, pem) = TillCertificate(811234567);
        key.Dispose();

        var unlinked = await Pos(c).SaveCertificate(c.Id, register.Id, new SaveRegisterCertificateRequest(pem), new AtkOptions(), new ThrowingKeys(), RemoteMode, SefOver(c, fake));
        Assert.Equal(Text("PosSefRegisterNotLinked"), Assert.IsType<BadRequestObjectResult>(unlinked.Result).Value);
        Assert.Empty(fake.Paths);

        var entity = await c.Db.PosRegisters.SingleAsync();
        entity.SefRegisterId = fake.SefId;
        await c.Db.SaveChangesAsync();

        var result = await Pos(c).SaveCertificate(c.Id, register.Id, new SaveRegisterCertificateRequest(pem), new AtkOptions(), new ThrowingKeys(), RemoteMode, SefOver(c, fake));

        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal([$"PUT /v1/registers/{fake.SefId}/certificate"], fake.Paths);
        Assert.Equal(pem, Assert.Single(fake.Uploaded).CertificatePem);
        var expected = fake.Onboard(pem.Trim());
        var saved = await ReloadRegisterAsync(c);
        Assert.Equal((pem.Trim(), expected.CertificateThumbprint, expected.CertificateNotAfter!.Value.UtcDateTime, (string?)null),
            (saved.CertificatePem, saved.CertificateThumbprint, saved.CertificateNotAfter, saved.EncryptedPrivateKeyPem));
    }

    [Fact]
    public async Task Remote_UploadCertificate_SefValidationRefusal_IsCertificateInvalid()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var fake = new FakeSefRegisters { ProblemOn = "/certificate", Problem = new ProblemResponse(ProblemCodes.Validation, "subject"), ProblemStatus = HttpStatusCode.BadRequest };
        var entity = await c.Db.PosRegisters.SingleAsync();
        entity.SefRegisterId = fake.SefId;
        await c.Db.SaveChangesAsync();
        var (key, pem) = TillCertificate(811234567);
        key.Dispose();

        var result = await Pos(c).SaveCertificate(c.Id, register.Id, new SaveRegisterCertificateRequest(pem), new AtkOptions(), new ThrowingKeys(), RemoteMode, SefOver(c, fake));

        Assert.Equal(Text("PosCertificateInvalid"), Assert.IsType<BadRequestObjectResult>(result.Result).Value);
        Assert.Null((await ReloadRegisterAsync(c)).CertificatePem);
    }

    [Fact]
    public async Task Remote_UploadCertificate_PrivateKey_RefusedBeforeSef()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var fake = new FakeSefRegisters();
        using var key = FiscalPki.GenerateKey();

        var result = await Pos(c).SaveCertificate(c.Id, register.Id, new SaveRegisterCertificateRequest(key.ExportPkcs8PrivateKeyPem()), new AtkOptions(), new ThrowingKeys(),
            RemoteMode, SefOver(c, fake));

        Assert.Equal(Text("PosPrivateKeyRefused"), Assert.IsType<BadRequestObjectResult>(result.Result).Value);
        Assert.Empty(fake.Paths);
    }

    [Theory]
    [InlineData(SefMode.InProcess)]
    [InlineData(SefMode.Shadow)]
    public async Task InProcess_Onboard_UnchangedBehaviour(SefMode mode)
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var fake = new FakeSefRegisters();
        var atk = new CountingAtkHandler();

        var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(atk), new AtkOptions { ApplicationId = 77 },
            Keys, new SefModeOptions { Mode = mode }, SefOver(c, fake));

        Assert.Equal(502, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
        Assert.Equal(1, atk.Calls);
        Assert.Empty(fake.Paths);
        Assert.Null((await ReloadRegisterAsync(c)).SefRegisterId);
    }

    private static async Task AddFiscalDocumentAsync(Co c, Guid registerId, Guid sessionId, long couponId, int dailyNumber, DateTime issuedAt, FiscalDocumentType type)
    {
        var storeId = await c.Db.PosRegisters.AsNoTracking().Where(r => r.Id == registerId).Select(r => r.StoreId).SingleAsync();
        var order = new PosOrder
        {
            Id = Guid.NewGuid(), CompanyId = c.Id, ClientUuid = Guid.NewGuid(), SessionId = sessionId, RegisterId = registerId, StoreId = storeId,
            Number = $"K1-{couponId}", OrderedAt = issuedAt, OperatorName = "Arta",
        };
        c.Db.PosOrders.Add(order);
        c.Db.FiscalDocuments.Add(new FiscalDocument
        {
            Id = Guid.NewGuid(), CompanyId = c.Id, RegisterId = registerId, OrderId = order.Id, Type = type, CouponId = couponId, DailyNumber = dailyNumber,
            VerificationNo = "0123456789ABCDEF", IssuedAt = issuedAt, PosCouponDetails = "x", Signature = "x", QrCode = "x",
            AtkStatus = type == FiscalDocumentType.Training ? AtkStatus.NotSent : AtkStatus.Accepted,
        });
        await c.Db.SaveChangesAsync();
        c.Db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Remote_Link_SendsFloorAboveMaxCouponId_IncludingTraining()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var session = await OpenAsync(c, register.Id);
        var now = DateTime.UtcNow;
        await AddFiscalDocumentAsync(c, register.Id, session.Id, PosService.CouponIdFor(1, 1, 2), 40, now.AddDays(-2), FiscalDocumentType.Sale);
        await AddFiscalDocumentAsync(c, register.Id, session.Id, PosService.CouponIdFor(1, 1, 5), 3, now, FiscalDocumentType.Sale);
        await AddFiscalDocumentAsync(c, register.Id, session.Id, PosService.CouponIdFor(1, 1, 9), 4, now, FiscalDocumentType.Training);
        await AddFiscalDocumentAsync(c, register.Id, session.Id, PosService.CouponIdFor(1, 2, 50), 5, now.AddDays(-2), FiscalDocumentType.Sale);
        var fake = new FakeSefRegisters();

        var result = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), new AtkOptions { ApplicationId = 77 }, RemoteMode, SefOver(c, fake));

        Assert.IsType<OkObjectResult>(result.Result);
        var created = Assert.Single(fake.Created);
        var today = DateOnly.FromDateTime(PosService.LocalTime(DateTime.UtcNow));
        Assert.Equal(((long?)PosService.CouponIdFor(1, 1, 9), (int?)4, (DateOnly?)today),
            (created.CouponIdFloor, created.DailyNumberFloor, created.DailyNumberFloorDate));
    }

    [Fact]
    public async Task Remote_Link_NoFiscalDocuments_SendsNoFloor()
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var fake = new FakeSefRegisters();

        var result = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), new AtkOptions { ApplicationId = 77 }, RemoteMode, SefOver(c, fake));

        Assert.IsType<OkObjectResult>(result.Result);
        var created = Assert.Single(fake.Created);
        Assert.Equal(((long?)null, (int?)null, (DateOnly?)null), (created.CouponIdFloor, created.DailyNumberFloor, created.DailyNumberFloorDate));
    }

    private async Task<(Co C, RegisterResponse Register, FakeSefRegisters Fake)> LinkedAfterRollbackAsync(long sefFloor)
    {
        var (c, register) = await UnlinkedRegisterAsync();
        var session = await OpenAsync(c, register.Id);
        var now = DateTime.UtcNow;
        await AddFiscalDocumentAsync(c, register.Id, session.Id, PosService.CouponIdFor(1, 1, 5), 2, now, FiscalDocumentType.Sale);
        await AddFiscalDocumentAsync(c, register.Id, session.Id, PosService.CouponIdFor(1, 1, 20), 7, now, FiscalDocumentType.Sale);
        var fake = new FakeSefRegisters();
        fake.Existing.Add(new SefRegisterResponse(fake.SefId, 1, 1, null, null, true, true, null, null, sefFloor, 0, null));
        var entity = await c.Db.PosRegisters.SingleAsync();
        entity.SefRegisterId = fake.SefId;
        await c.Db.SaveChangesAsync();
        c.Db.ChangeTracker.Clear();
        return (c, register, fake);
    }

    [Fact]
    public async Task Remote_Relink_AfterInProcessRollback_RaisesFloor()
    {
        var (c, register, fake) = await LinkedAfterRollbackAsync(PosService.CouponIdFor(1, 1, 5));

        var result = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), new AtkOptions { ApplicationId = 77 }, RemoteMode, SefOver(c, fake));

        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(["GET /v1/registers", $"PUT /v1/registers/{fake.SefId}/numbering-floor", $"POST /v1/registers/{fake.SefId}/verify"], fake.Paths);
        Assert.Empty(fake.Created);
        var today = DateOnly.FromDateTime(PosService.LocalTime(DateTime.UtcNow));
        Assert.Equal(new NumberingFloorRequest(PosService.CouponIdFor(1, 1, 20), 7, today), Assert.Single(fake.Floors));
    }

    [Fact]
    public async Task Remote_Relink_SefFloorAlreadyHigher_NoPut()
    {
        var (c, register, fake) = await LinkedAfterRollbackAsync(PosService.CouponIdFor(1, 1, 20));

        var result = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), new AtkOptions { ApplicationId = 77 }, RemoteMode, SefOver(c, fake));

        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(["GET /v1/registers", $"POST /v1/registers/{fake.SefId}/verify"], fake.Paths);
        Assert.Empty(fake.Floors);
    }

    [Fact]
    public async Task Remote_Relink_FloorRefused_Returns502_PosSefRefused()
    {
        var (c, register, fake) = await LinkedAfterRollbackAsync(PosService.CouponIdFor(1, 1, 5));
        fake.ProblemOn = "/numbering-floor";
        fake.Problem = new ProblemResponse(ProblemCodes.Validation, "below issued");
        fake.ProblemStatus = HttpStatusCode.Conflict;

        var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(new CountingAtkHandler()),
            new AtkOptions { ApplicationId = 77 }, new ThrowingKeys(), RemoteMode, SefOver(c, fake));

        var error = Assert.IsAssignableFrom<ObjectResult>(result.Result);
        Assert.Equal((502, (object?)Text("PosSefRefused")), (error.StatusCode, error.Value));
        Assert.Equal(["GET /v1/registers", $"PUT /v1/registers/{fake.SefId}/numbering-floor"], fake.Paths);
    }

    [Fact]
    public void SefOnboarding_Messages_InBothLanguages()
    {
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            foreach (var key in new[] { "PosSefRegisterNotLinked", "PosSefOnboardingInProgress", "PosSefKeyUnreadable", "PosSefRegisterAlreadyOnboarded",
                         "PosSefCredentialRefused", "PosSefOnboardingUnavailable", "PosSefOnboardingRefused", "PosSefRegisterConflict", "PosSefAtkRejected" })
            {
                System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en");
                var en = Text(key);
                System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("sq");
                Assert.NotEqual(key, en);
                Assert.NotEqual(key, Text(key));
                Assert.NotEqual(en, Text(key));
            }
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = previous;
        }
    }
}
