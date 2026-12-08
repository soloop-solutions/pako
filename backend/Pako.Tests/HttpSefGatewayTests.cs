using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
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
using Sef.Client;
using Sef.Contracts;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Atk;
using Sef.Fiscal.Xk.Issuing;
using RegisterResponse = Pako.Api.Contracts.RegisterResponse;

namespace Pako.Tests;

public partial class PosTests
{
    private static DateTimeOffset SefNow => new(TillNow.AddSeconds(3), TimeSpan.Zero);
    private static readonly Guid LinkedSefRegister = Guid.Parse("5ef00000-0000-0000-0000-000000000001");

    private sealed class FakeSef : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
        private long _next = PosService.CouponIdFor(1, 1, 1);

        public Dictionary<string, (string Request, CouponResponse Coupon)> Stored { get; } = [];
        public List<IssueCouponRequest> Issued { get; } = [];
        public List<string> Paths { get; } = [];
        public List<string?> Authorizations { get; } = [];
        public bool Down { get; set; }
        public bool DropNextResponse { get; set; }
        public ProblemResponse? Problem { get; set; }
        public HttpStatusCode ProblemStatus { get; set; } = HttpStatusCode.Conflict;
        public string? Details { get; set; }
        public ulong Pos { get; set; } = 1;

        private string Build(IssueCouponRequest request, long couponId) => Convert.ToBase64String(CouponBuilder.Build(new FiscalCouponRequest(
            new FiscalIssuer(811234567, 1, Pos, 77, "Prishtinë"), (ulong)couponId,
            request.Kind switch { CouponKind.Cancel => FiscalCouponType.Cancel, CouponKind.Return => FiscalCouponType.Return, _ => FiscalCouponType.Sale },
            request.Time, request.OperatorId, "ABCDEF0123456789",
            request.Lines.Select(l => new FiscalCouponLine(l.Name, l.Unit ?? "copë", l.Quantity, l.UnitPrice, l.LineTotal, l.TaxLetter, l.CategoryCode ?? "TT")).ToList(),
            request.Payments.Select(p => new FiscalCouponPayment((FiscalPaymentType)(int)p.Kind, p.Amount)).ToList(),
            (ulong)(request.ReferenceCouponId ?? 0), request.TotalDiscount)).Pos.ToByteArray());

        public CouponResponse Store(IssueCouponRequest request, DateTimeOffset issuedAt)
        {
            var id = _next++;
            var coupon = new CouponResponse(Guid.NewGuid(), id, (int)(_next - PosService.CouponIdFor(1, 1, 1)), "ABCDEF0123456789", issuedAt,
                "https://qr.example/sef", Details ?? Build(request, id), "c2lnbmF0dXJl", Sef.Contracts.CouponState.Pending, issuedAt.AddHours(48), null, null);
            Stored[request.IdempotencyKey] = (JsonSerializer.Serialize(request, Json), coupon);
            return coupon;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Authorizations.Add(request.Headers.Authorization?.ToString());
            Paths.Add($"{request.Method} {path}");
            if (Down) throw new HttpRequestException("the SEF is down in this test");
            if (request.Method == HttpMethod.Post && path == "/v1/coupons")
            {
                var body = (await request.Content!.ReadFromJsonAsync<IssueCouponRequest>(Json, cancellationToken))!;
                Issued.Add(body);
                if (Problem is { } problem) return Reply(ProblemStatus, problem);
                if (Stored.TryGetValue(body.IdempotencyKey, out var stored))
                {
                    return stored.Request == JsonSerializer.Serialize(body, Json)
                        ? Reply(HttpStatusCode.OK, stored.Coupon)
                        : Reply(HttpStatusCode.Conflict, new ProblemResponse(ProblemCodes.DuplicateKeyDifferentPayload, "different payload"));
                }
                var coupon = Store(body, SefNow);
                if (DropNextResponse)
                {
                    DropNextResponse = false;
                    throw new HttpRequestException("the response was lost");
                }
                return Reply(HttpStatusCode.Created, coupon);
            }
            const string byKey = "/v1/coupons/by-key/";
            if (request.Method == HttpMethod.Get && path.StartsWith(byKey, StringComparison.Ordinal))
            {
                var key = Uri.UnescapeDataString(request.RequestUri.AbsolutePath[byKey.Length..]);
                return Stored.TryGetValue(key, out var stored)
                    ? Reply(HttpStatusCode.OK, stored.Coupon)
                    : Reply(HttpStatusCode.NotFound, new ProblemResponse(ProblemCodes.NotFound, "none"));
            }
            if (request.Method == HttpMethod.Get && path == "/v1/coupons")
            {
                var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                var (from, to) = (DateTimeOffset.Parse(query["from"]!, CultureInfo.InvariantCulture), DateTimeOffset.Parse(query["to"]!, CultureInfo.InvariantCulture));
                var (page, size) = (int.Parse(query["page"]!, CultureInfo.InvariantCulture), Math.Min(ListPageSize, int.Parse(query["pageSize"]!, CultureInfo.InvariantCulture)));
                if (to - from > TimeSpan.FromDays(31)) return Reply(HttpStatusCode.BadRequest, new ProblemResponse(ProblemCodes.Validation, "too wide"));
                ListWindows.Add((from, to));
                var all = Stored.Values.Where(s => s.Coupon.IssuedAt >= from && s.Coupon.IssuedAt < to)
                    .OrderBy(s => s.Coupon.IssuedAt).ThenBy(s => s.Coupon.CouponId)
                    .Select(s => (s.Coupon, Request: JsonSerializer.Deserialize<IssueCouponRequest>(s.Request, Json)!))
                    .Select(s => new CouponListItem(s.Coupon.Id, s.Request.IdempotencyKey, s.Coupon.CouponId, s.Request.Kind.ToString(), s.Coupon.IssuedAt, s.Coupon.State))
                    .ToList();
                return Reply(HttpStatusCode.OK, new CouponListResponse(all.Skip((page - 1) * size).Take(size).ToList(), all.Count, page, size));
            }
            return Reply(HttpStatusCode.NotFound, new ProblemResponse(ProblemCodes.NotFound, "none"));
        }

        public List<(DateTimeOffset From, DateTimeOffset To)> ListWindows { get; } = [];

        public int ListPageSize { get; set; } = 500;

        private static HttpResponseMessage Reply<T>(HttpStatusCode status, T body) => new(status) { Content = JsonContent.Create(body, options: Json) };
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception) + (exception is null ? "" : " | " + exception)));
        }
    }

    private static InProcessSefGateway InProcess(Co c) => new(new CouponIssuer(new EfFiscalNumbering(c.Db), SignatureEncoding.Der));

    private static HttpSefGateway Remote(Co c, FakeSef fake, ILogger<HttpSefGateway>? logger = null) =>
        new(SefOver(c, fake), InProcess(c), new NullStringLocalizer<ErrorMessages>(), logger ?? NullLogger<HttpSefGateway>.Instance);

    private static PosController PosWith(Co c, ISefGateway gateway, IFiscalKeyProtector keys, DateTime? now = null) =>
        As(new PosController(c.Db, new PosService(c.Db, new StockService(c.Db, new NullStringLocalizer<ErrorMessages>()), new NullStringLocalizer<ErrorMessages>(),
            new AtkFiscalClient(new HttpClient(new OfflineAtk()) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) }), NullLogger<PosService>.Instance,
            new AtkOptions { ApplicationId = 77 }, keys, gateway, new FixedClock(now ?? TillNow)),
            new PriceListService(c.Db, new StockService(c.Db, new NullStringLocalizer<ErrorMessages>()), new NumberSeriesService(c.Db), new NullStringLocalizer<ErrorMessages>()),
            new NullStringLocalizer<ErrorMessages>(), CompanyAccessContext.Unrestricted(), Operators(c)), c.UserId);

    private static string Text(string key) => new NullStringLocalizer<ErrorMessages>()[key].Value;

    private async Task<(Co C, RegisterResponse Register, SessionSummaryResponse Session)> RemoteRegisterAsync()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        using var key = FiscalPki.GenerateKey();
        var request = new CertificateRequest("C=RKS, O=811234567, OU=1, L=1, CN=X", key, HashAlgorithmName.SHA256);
        using var expired = request.CreateSelfSigned(TillNow.AddYears(-2), TillNow.AddDays(-1));
        var entity = await c.Db.PosRegisters.SingleAsync();
        entity.CertificatePem = expired.ExportCertificatePem();
        entity.EncryptedPrivateKeyPem = "fk1.unreadable";
        entity.SefRegisterId = LinkedSefRegister;
        await c.Db.SaveChangesAsync();
        return (c, register, session);
    }

    private async Task<(Co C, RegisterResponse Register, SessionSummaryResponse Session)> SignedRegisterAsync()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var session = await OpenAsync(c, register.Id);
        var (key, certificate) = TillCertificate(811234567);
        using (key)
        {
            var entity = await c.Db.PosRegisters.SingleAsync();
            entity.CertificatePem = certificate;
            entity.EncryptedPrivateKeyPem = Keys.Protect(key.ExportECPrivateKeyPem(), entity.Id);
            entity.SefRegisterId = LinkedSefRegister;
            await c.Db.SaveChangesAsync();
        }
        return (c, register, session);
    }

    private static PosOrderRequest OneLaptop(Co c, Guid sessionId, Guid? clientUuid = null) =>
        Sale(c, sessionId, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) }, clientUuid);

    private static async Task AssertNothingPersisted(Co c)
    {
        Assert.Empty(await c.Db.PosOrders.AsNoTracking().ToListAsync());
        Assert.Empty(await c.Db.FiscalDocuments.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Remote_Issues_ThroughSef_AndPersistsReturnedCoupon()
    {
        var (c, register, session) = await RemoteRegisterAsync();
        var fake = new FakeSef();
        var clientUuid = Guid.NewGuid();

        var result = await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, clientUuid));

        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
        var sent = Assert.Single(fake.Issued);
        Assert.Equal((LinkedSefRegister, CouponKind.Sale, $"{register.Id:N}:{clientUuid:N}:Sale", (long?)null), (sent.RegisterId, sent.Kind, sent.IdempotencyKey, sent.ReferenceCouponId));
        var line = Assert.Single(sent.Lines);
        Assert.Equal(("Laptop", 1m, 236m, 236m, "E"), (line.Name, line.Quantity, line.UnitPrice, line.LineTotal, line.TaxLetter));
        Assert.Equal((PaymentKind.Cash, 236m), (Assert.Single(sent.Payments).Kind, sent.Payments[0].Amount));
        var coupon = fake.Stored[sent.IdempotencyKey].Coupon;
        var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((coupon.CouponId, coupon.DailyNumber, coupon.VerificationNo, coupon.Details, coupon.Signature, coupon.QrCode),
            (doc.CouponId, doc.DailyNumber, doc.VerificationNo, doc.PosCouponDetails, doc.Signature, doc.QrCode));
        Assert.Equal(SefNow.UtcDateTime, doc.IssuedAt);
        Assert.Equal(SefNow.UtcDateTime + PosService.OfflineDeadline, doc.SendBy);
    }

    [Fact]
    public async Task Remote_SefDown_Throws503_NothingPersisted()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var fake = new FakeSef { Down = true };

        var result = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id))).Result);

        Assert.Equal(503, result.StatusCode);
        Assert.Equal(Text("PosSefUnavailable"), result.Value);
        await AssertNothingPersisted(c);
    }

    [Theory]
    [InlineData(ProblemCodes.Unauthorized, HttpStatusCode.Unauthorized)]
    [InlineData(ProblemCodes.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData(ProblemCodes.NotFound, HttpStatusCode.NotFound)]
    [InlineData(ProblemCodes.Validation, HttpStatusCode.BadRequest)]
    [InlineData(ProblemCodes.TooOld, HttpStatusCode.BadRequest)]
    [InlineData(ProblemCodes.RegisterNotReady, HttpStatusCode.Conflict)]
    public async Task Remote_SefRefusal_MapsToPosSefRefused_502(string code, HttpStatusCode status)
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var fake = new FakeSef { Problem = new ProblemResponse(code, "refused"), ProblemStatus = status };
        var logger = new ListLogger<HttpSefGateway>();

        var result = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, Remote(c, fake, logger), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id))).Result);

        Assert.Equal((502, (object?)Text("PosSefRefused")), (result.StatusCode, result.Value));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(code) && e.Message.Contains(((int)status).ToString()));
        await AssertNothingPersisted(c);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task Remote_Sef5xxProblem_MapsToPosSefUnavailable_503(HttpStatusCode status)
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var fake = new FakeSef { Problem = new ProblemResponse(ProblemCodes.AtkUnavailable, "down"), ProblemStatus = status };

        var result = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id))).Result);

        Assert.Equal((503, (object?)Text("PosSefUnavailable")), (result.StatusCode, result.Value));
        await AssertNothingPersisted(c);
    }

    [Fact]
    public async Task Remote_EmptyClientUuid_IsRefused_BeforeCallingSef()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var fake = new FakeSef();

        var result = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, Guid.Empty))).Result);

        Assert.Equal((400, (object?)Text("PosClientUuidRequired")), (result.StatusCode, result.Value));
        Assert.Empty(fake.Paths);
        await AssertNothingPersisted(c);
    }

    [Fact]
    public async Task Remote_AdoptedCoupon_EditedBasket_IsRefused_NothingPersisted()
    {
        var (c, register, session) = await RemoteRegisterAsync();
        var fake = new FakeSef();
        var clientUuid = Guid.NewGuid();
        var earlier = new DateTimeOffset(TillNow.AddSeconds(-40), TimeSpan.Zero);
        fake.Store(new IssueCouponRequest($"{register.Id:N}:{clientUuid:N}:Sale", register.Id, CouponKind.Sale, earlier, "op",
            [new IssueLine("Laptop", 2m, 236m, 472m, "E", "TT", null, "copë")], [new IssuePayment(PaymentKind.Cash, 472m)], null, 0m), earlier);
        var logger = new ListLogger<HttpSefGateway>();

        var result = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, Remote(c, fake, logger), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, clientUuid))).Result);

        Assert.Equal((409, (object?)Text("PosSefCouponMismatch")), (result.StatusCode, result.Value));
        var error = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("Items", error.Message);
        Assert.DoesNotContain(fake.Stored.Single().Value.Coupon.Details, error.Message);
        await AssertNothingPersisted(c);
    }

    [Fact]
    public async Task Remote_AdoptedCoupon_FromAnotherRegister_IsRefused()
    {
        var (c, register, session) = await RemoteRegisterAsync();
        var fake = new FakeSef { Pos = 2 };
        var clientUuid = Guid.NewGuid();
        var earlier = new DateTimeOffset(TillNow.AddSeconds(-40), TimeSpan.Zero);
        fake.Store(new IssueCouponRequest($"{register.Id:N}:{clientUuid:N}:Sale", register.Id, CouponKind.Sale, earlier, "op",
            [new IssueLine("Laptop", 1m, 236m, 236m, "E", "TT", null, "copë")], [new IssuePayment(PaymentKind.Cash, 236m)], null, 0m), earlier);

        var result = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, clientUuid))).Result);

        Assert.Equal((409, (object?)Text("PosSefCouponMismatch")), (result.StatusCode, result.Value));
        await AssertNothingPersisted(c);
    }

    [Fact]
    public async Task Remote_KeyUnavailable_MapsToPosFiscalKeyUnavailable()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var fake = new FakeSef { Problem = new ProblemResponse(ProblemCodes.KeyUnavailable, "no key"), ProblemStatus = HttpStatusCode.ServiceUnavailable };

        var result = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id))).Result);

        Assert.Equal((503, (object?)Text("PosFiscalKeyUnavailable")), (result.StatusCode, result.Value));
        await AssertNothingPersisted(c);
    }

    [Fact]
    public async Task Remote_CertificateExpired_MapsToPosCertificateExpired()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var fake = new FakeSef { Problem = new ProblemResponse(ProblemCodes.CertificateExpired, "expired") };

        var result = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id))).Result);

        Assert.Equal((400, (object?)Text("PosCertificateExpired")), (result.StatusCode, result.Value));
        await AssertNothingPersisted(c);
    }

    [Fact]
    public async Task Remote_RangeExhausted_MapsToPosCouponIdRangeExhausted()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var fake = new FakeSef { Problem = new ProblemResponse(ProblemCodes.RangeExhausted, "exhausted") };

        var result = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id))).Result);

        Assert.Equal((400, (object?)Text("PosCouponIdRangeExhausted")), (result.StatusCode, result.Value));
        await AssertNothingPersisted(c);
    }

    [Fact]
    public async Task Remote_DuplicateKeyDifferentPayload_AdoptsStoredCoupon_AndItsIssuedAt()
    {
        var (c, register, session) = await RemoteRegisterAsync();
        var fake = new FakeSef();
        var clientUuid = Guid.NewGuid();
        var earlier = new DateTimeOffset(TillNow.AddSeconds(-40), TimeSpan.Zero);
        var stored = fake.Store(new IssueCouponRequest($"{register.Id:N}:{clientUuid:N}:Sale", register.Id, CouponKind.Sale, earlier, "op",
            [new IssueLine("Laptop", 1m, 236m, 236m, "E", "TT", null, "copë")], [new IssuePayment(PaymentKind.Cash, 236m)], null, 0m), earlier);

        var result = await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, clientUuid));

        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
        Assert.Contains($"GET /v1/coupons/by-key/{register.Id:N}%3A{clientUuid:N}%3ASale", fake.Paths);
        var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((stored.CouponId, stored.DailyNumber, earlier.UtcDateTime, earlier.UtcDateTime + PosService.OfflineDeadline),
            (doc.CouponId, doc.DailyNumber, doc.IssuedAt, doc.SendBy));
    }

    [Fact]
    public async Task Remote_ResubmitAfterLostResponse_DoesNotIssueSecondCoupon()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var fake = new FakeSef { DropNextResponse = true };
        var clientUuid = Guid.NewGuid();

        var lost = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, clientUuid))).Result);
        Assert.Equal(503, lost.StatusCode);
        await AssertNothingPersisted(c);

        var retried = await PosWith(c, Remote(c, fake), new ThrowingKeys(), TillNow.AddMinutes(1)).SubmitOrder(c.Id, OneLaptop(c, session.Id, clientUuid));

        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(retried.Result).StatusCode);
        var only = Assert.Single(fake.Stored).Value.Coupon;
        Assert.Equal(2, fake.Issued.Count);
        Assert.NotEqual(fake.Issued[0].Time, fake.Issued[1].Time);
        var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((only.CouponId, only.DailyNumber, only.IssuedAt.UtcDateTime), (doc.CouponId, doc.DailyNumber, doc.IssuedAt));
    }

    [Fact]
    public async Task Remote_Training_NeverCallsSef()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Training);
        var session = await OpenAsync(c, register.Id);
        var fake = new FakeSef { Down = true };

        var result = await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id));

        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
        Assert.Empty(fake.Paths);
        var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((FiscalDocumentType.Training, AtkStatus.NotSent), (doc.Type, doc.AtkStatus));
    }

    [Fact]
    public async Task IdempotencyKey_UsesClientUuid_NotOrderId()
    {
        var (c, register, session) = await RemoteRegisterAsync();
        var gateway = new RemoteGateway(new IssuedCoupon((ulong)PosService.CouponIdFor(1, 1, 7), 7, "ABCDEF0123456789",
            new DateTimeOffset(TillNow, TimeSpan.Zero), "ZGV0YWlscw==", "c2lnbmF0dXJl", "https://qr.example/1"));
        var clientUuid = Guid.NewGuid();

        await PosWith(c, gateway, new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, clientUuid));

        var order = await c.Db.PosOrders.AsNoTracking().SingleAsync();
        var key = Assert.Single(gateway.Calls).IdempotencyKey;
        Assert.Equal($"{register.Id:N}:{clientUuid:N}:Sale", key);
        Assert.DoesNotContain(order.Id.ToString("N"), key);
    }

    [Fact]
    public async Task Shadow_SefFailure_DoesNotAffectTheSale()
    {
        var (c, _, session) = await SignedRegisterAsync();
        var fake = new FakeSef { Down = true };
        var logger = new ListLogger<ShadowSefGateway>();
        var gateway = new ShadowSefGateway(InProcess(c), SefOver(c, fake), logger);

        var result = await PosWith(c, gateway, Keys).SubmitOrder(c.Id, OneLaptop(c, session.Id));
        await gateway.LastShadow;

        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
        Assert.True(gateway.HoldsKeysLocally);
        var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((PosService.CouponIdFor(1, 1, 1), AtkStatus.Pending), (doc.CouponId, doc.AtkStatus));
        Assert.Single(fake.Paths);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("SefShadowFailed"));
    }

    [Fact]
    public async Task Shadow_MismatchIsLogged_WithoutSecrets()
    {
        var (c, register, session) = await SignedRegisterAsync();
        var fake = new FakeSef { Details = Convert.ToBase64String(new PosCoupon { Total = 1 }.ToByteArray()) };
        var logger = new ListLogger<ShadowSefGateway>();
        var gateway = new ShadowSefGateway(InProcess(c), SefOver(c, fake), logger);
        var clientUuid = Guid.NewGuid();

        await PosWith(c, gateway, Keys).SubmitOrder(c.Id, OneLaptop(c, session.Id, clientUuid));
        await gateway.LastShadow;

        var shadow = Assert.Single(fake.Issued);
        Assert.Equal(($"shadow:{register.Id:N}:{clientUuid:N}:Sale", CouponKind.Training, (long?)null), (shadow.IdempotencyKey, shadow.Kind, shadow.ReferenceCouponId));
        var order = await c.Db.PosOrders.AsNoTracking().SingleAsync();
        var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        var mismatch = Assert.Single(logger.Entries, e => e.Message.Contains("SefShadowMismatch"));
        Assert.Equal(LogLevel.Warning, mismatch.Level);
        Assert.Contains(order.Id.ToString(), mismatch.Message);
        Assert.Contains("Items", mismatch.Message);
        Assert.Contains("Total", mismatch.Message);
        foreach (var secret in new[] { doc.Signature, doc.PosCouponDetails, doc.QrCode, fake.Details!, "c2lnbmF0dXJl", "BEGIN" })
        {
            Assert.All(logger.Entries, e => Assert.DoesNotContain(secret, e.Message));
        }
    }

    [Fact]
    public async Task Remote_Issue_WithoutSefRegisterId_Refused_PosSefRegisterNotLinked()
    {
        var (c, _, session) = await RemoteRegisterAsync();
        var entity = await c.Db.PosRegisters.SingleAsync();
        entity.SefRegisterId = null;
        await c.Db.SaveChangesAsync();
        var fake = new FakeSef();

        var result = Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id))).Result);

        Assert.Equal((502, (object?)Text("PosSefRegisterNotLinked")), (result.StatusCode, result.Value));
        Assert.Empty(fake.Paths);
        await AssertNothingPersisted(c);
    }

    [Fact]
    public async Task Remote_Issue_UsesSefRegisterId_ButKeyUsesPakoRegisterId()
    {
        var (c, register, session) = await RemoteRegisterAsync();
        var fake = new FakeSef();
        var clientUuid = Guid.NewGuid();

        await PosWith(c, Remote(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, OneLaptop(c, session.Id, clientUuid));

        var sent = Assert.Single(fake.Issued);
        Assert.Equal(LinkedSefRegister, sent.RegisterId);
        Assert.NotEqual(register.Id, sent.RegisterId);
        Assert.Equal($"{register.Id:N}:{clientUuid:N}:Sale", sent.IdempotencyKey);
        Assert.DoesNotContain(LinkedSefRegister.ToString("N"), sent.IdempotencyKey);
    }

    [Fact]
    public async Task Shadow_WithoutSefRegisterId_SkipsSilently()
    {
        var (c, _, session) = await SignedRegisterAsync();
        var entity = await c.Db.PosRegisters.SingleAsync();
        entity.SefRegisterId = null;
        await c.Db.SaveChangesAsync();
        var fake = new FakeSef();
        var logger = new ListLogger<ShadowSefGateway>();
        var gateway = new ShadowSefGateway(InProcess(c), SefOver(c, fake), logger);

        var result = await PosWith(c, gateway, Keys).SubmitOrder(c.Id, OneLaptop(c, session.Id));
        await gateway.LastShadow;

        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
        Assert.Empty(fake.Paths);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Debug);
    }

    [Fact]
    public async Task Shadow_SendsTheSefRegisterId()
    {
        var (c, _, session) = await SignedRegisterAsync();
        var fake = new FakeSef();
        var gateway = new ShadowSefGateway(InProcess(c), SefOver(c, fake), NullLogger<ShadowSefGateway>.Instance);

        await PosWith(c, gateway, Keys).SubmitOrder(c.Id, OneLaptop(c, session.Id));
        await gateway.LastShadow;

        Assert.Equal(LinkedSefRegister, Assert.Single(fake.Issued).RegisterId);
    }

    private static readonly FiscalIssuer SefIssuer = new(811234567, 1, 1, 77, "Prishtinë");

    private static IssueRequest ReturnRequest(decimal unitPrice = 236m, string taxLetter = "E", string category = "TT",
        FiscalPaymentType payment = FiscalPaymentType.Cash, ulong referenceNo = 1001001) =>
        new(Guid.NewGuid(), Guid.NewGuid(), 1, 1, SefIssuer, FiscalCouponType.Return, new DateTimeOffset(TillNow, TimeSpan.Zero), "op",
            [new FiscalCouponLine("Laptop", "copë", 1m, unitPrice, unitPrice, taxLetter, category)], [new FiscalCouponPayment(payment, unitPrice)], referenceNo);

    private static IssueCouponRequest ReturnContract(IssueRequest r, string key, DateTimeOffset time) => new(key, LinkedSefRegister, CouponKind.Return, time, r.OperatorId,
        r.Lines.Select(l => new IssueLine(l.Name, l.Quantity, l.UnitPrice, l.LineTotal, l.TaxLetter, l.Category, null, l.Unit)).ToList(),
        r.Payments.Select(p => new IssuePayment((PaymentKind)(int)p.Type, p.Amount)).ToList(), (long)r.ReferenceNo, r.TotalDiscount);

    [Theory]
    [InlineData("price", "Items")]
    [InlineData("tax", "TaxGroups")]
    [InlineData("category", "Items")]
    [InlineData("payment", "Payments")]
    [InlineData("reference", "ReferenceNo")]
    public async Task Remote_AdoptedCoupon_Mismatch_IsRefused(string changed, string field)
    {
        var c = await SeedAsync();
        var fake = new FakeSef();
        var key = $"{Guid.NewGuid():N}:{Guid.NewGuid():N}:Return";
        var stored = changed switch
        {
            "price" => ReturnRequest(unitPrice: 200m),
            "tax" => ReturnRequest(taxLetter: "C"),
            "category" => ReturnRequest(category: "XX"),
            "payment" => ReturnRequest(payment: FiscalPaymentType.CreditCard),
            _ => ReturnRequest(referenceNo: 1001002),
        };
        var earlier = new DateTimeOffset(TillNow.AddSeconds(-40), TimeSpan.Zero);
        fake.Store(ReturnContract(stored, key, earlier), earlier);
        var logger = new ListLogger<HttpSefGateway>();

        await Assert.ThrowsAsync<PosSefCouponMismatchException>(() =>
            Remote(c, fake, logger).IssueAsync(new SefIssue(ReturnRequest() with { CompanyId = c.Id }, key, false, null, Guid.NewGuid(), LinkedSefRegister), CancellationToken.None));

        Assert.Contains(field, Assert.Single(logger.Entries, e => e.Level == LogLevel.Error).Message);
    }

    [Fact]
    public async Task Remote_AdoptedCoupon_SameReturn_IsAdopted()
    {
        var c = await SeedAsync();
        var fake = new FakeSef();
        var key = $"{Guid.NewGuid():N}:{Guid.NewGuid():N}:Return";
        var request = ReturnRequest();
        var earlier = new DateTimeOffset(TillNow.AddSeconds(-40), TimeSpan.Zero);
        var stored = fake.Store(ReturnContract(request, key, earlier), earlier);

        var adopted = await Remote(c, fake).IssueAsync(new SefIssue(request with { CompanyId = c.Id }, key, false, null, Guid.NewGuid(), LinkedSefRegister), CancellationToken.None);

        Assert.Equal((ulong)stored.CouponId, adopted.CouponId);
        Assert.Contains($"GET /v1/coupons/by-key/{Uri.EscapeDataString(key)}", fake.Paths);
    }

    [Fact]
    public void PosSefUnavailable_Message_InBothLanguages()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("en");
            Assert.Equal("The fiscal service is unreachable. The sale was not saved.", Text("PosSefUnavailable"));
            CultureInfo.CurrentUICulture = new CultureInfo("sq");
            Assert.Equal("Shërbimi fiskal nuk arrihet. Shitja nuk u ruajt.", Text("PosSefUnavailable"));
            Assert.Equal("Shërbimi fiskal e refuzoi kërkesën. Shitja nuk u ruajt.", Text("PosSefRefused"));
            CultureInfo.CurrentUICulture = new CultureInfo("en");
            Assert.Equal("The fiscal service refused the request. The sale was not saved.", Text("PosSefRefused"));
            foreach (var key in new[] { "PosClientUuidRequired", "PosSefCouponMismatch" })
            {
                var en = Text(key);
                CultureInfo.CurrentUICulture = new CultureInfo("sq");
                Assert.NotEqual(en, Text(key));
                Assert.NotEqual(key, Text(key));
                CultureInfo.CurrentUICulture = new CultureInfo("en");
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
