using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pako.Api;
using Pako.Api.Contracts;
using Pako.Api.Services;
using Pako.Api.Services.Fiscal;
using Pako.Api.Services.Sef;
using Pako.Domain.Pos;
using Sef.Contracts;
using Sef.Core.Sending;
using Sef.Fiscal.Xk;
using Sef.Local;
using SefRegisterResponse = Sef.Contracts.RegisterResponse;

namespace Pako.Tests;

public partial class PosTests
{
    public sealed class SefLocalModeTests : IAsyncLifetime
    {
        private readonly PosTests _t = new();
        private readonly string _token = NewSefToken();

        public Task InitializeAsync() => _t.InitializeAsync();

        public Task DisposeAsync() => _t.DisposeAsync();

        private SefModeOptions LocalMode => new() { Mode = SefMode.Local, BaseUrl = new Uri("http://127.0.0.1:5399/"), LocalToken = _token };

        private SefClientFactory LocalSef(Co c, HttpMessageHandler handler) => new(new SefHttp(handler), Credentials(c), LocalMode);

        private HttpSefGateway LocalGateway(Co c, HttpMessageHandler handler) =>
            new(LocalSef(c, handler), InProcess(c), new NullStringLocalizer<ErrorMessages>(), NullLogger<HttpSefGateway>.Instance);

        private static AtkOptions Atk77 => new() { ApplicationId = 77 };

        private static async Task<ObjectResult> SubmitThrough(Co c, ISefGateway gateway, PosOrderRequest order, DateTime? now = null) =>
            Assert.IsAssignableFrom<ObjectResult>((await PosWith(c, gateway, new ThrowingKeys(), now).SubmitOrder(c.Id, order)).Result);

        [Fact]
        public async Task Local_Issue_UsesLocalToken_NoCredentialRow()
        {
            var (c, _, session) = await _t.RemoteRegisterAsync();
            var fake = new FakeSef();

            var result = await SubmitThrough(c, LocalGateway(c, fake), OneLaptop(c, session.Id));

            Assert.Equal(201, result.StatusCode);
            Assert.Single(fake.Issued);
            Assert.All(fake.Authorizations, a => Assert.Equal("Bearer " + _token, a));
            Assert.Empty(await c.Db.SefCredentials.AsNoTracking().ToListAsync());
        }

        [Fact]
        public async Task Local_PutCredential_409_PosSefCredentialLocal()
        {
            var c = await _t.SeedAsync();
            var fake = new FakeSefTenants { Tenants = { [_token] = c.Id } };

            var put = await CredentialApi(c).Put(c.Id, new SaveSefCredentialRequest(_token), LocalSef(c, fake), LocalMode);
            var delete = await CredentialApi(c).Delete(c.Id, LocalMode);
            var get = await CredentialApi(c).Get(c.Id, LocalMode);

            Assert.Equal(Text("PosSefCredentialLocal"), Assert.IsType<ConflictObjectResult>(put.Result).Value);
            Assert.Equal(Text("PosSefCredentialLocal"), Assert.IsType<ConflictObjectResult>(delete).Value);
            Assert.Equal(new SefCredentialResponse(true, null, null), Assert.IsType<OkObjectResult>(get.Result).Value);
            Assert.Empty(fake.Authorizations);
            Assert.Empty(await c.Db.SefCredentials.AsNoTracking().ToListAsync());
            Assert.False(await c.Db.AuditEntries.AsNoTracking().AnyAsync(a => a.Action == "SefCredentialSet" || a.Action == "SefCredentialCleared"));
        }

        [Fact]
        public async Task Local_Link_BindsTenantBeforeCreate()
        {
            var (c, register) = await _t.UnlinkedRegisterAsync();
            var fake = new FakeSefRegisters();

            var result = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), Atk77, LocalMode, LocalSef(c, fake));

            Assert.IsType<OkObjectResult>(result.Result);
            Assert.Equal(["PUT /v1/local/tenant", "POST /v1/registers", $"POST /v1/registers/{fake.SefId}/verify"], fake.Paths);
            Assert.Equal([c.Id], fake.Binds);
            Assert.All(fake.Authorizations, a => Assert.Equal("Bearer " + _token, a));
            Assert.Equal(fake.SefId, (await ReloadRegisterAsync(c)).SefRegisterId);
            Assert.Empty(await c.Db.SefCredentials.AsNoTracking().ToListAsync());
        }

        [Fact]
        public async Task Local_Link_OtherCompany_409_PosSefLocalTenantTaken()
        {
            var (c, register) = await _t.UnlinkedRegisterAsync();
            var fake = new FakeSefRegisters { BoundTenant = Guid.NewGuid() };

            var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(new CountingAtkHandler()), Atk77,
                new ThrowingKeys(), LocalMode, LocalSef(c, fake));

            var error = Assert.IsAssignableFrom<ObjectResult>(result.Result);
            Assert.Equal((409, (object?)Text("PosSefLocalTenantTaken")), (error.StatusCode, error.Value));
            Assert.Equal(["PUT /v1/local/tenant"], fake.Paths);
            Assert.Null((await ReloadRegisterAsync(c)).SefRegisterId);
        }

        [Fact]
        public async Task Local_Link_AfterOlderPakoRestore_AdoptsExistingSefRegister()
        {
            var (c, register) = await _t.UnlinkedRegisterAsync();
            var fake = new FakeSefRegisters
            {
                ProblemOn = "POST /v1/registers", Problem = new ProblemResponse(ProblemCodes.RegisterExists, "exists"), ProblemStatus = HttpStatusCode.Conflict,
            };
            var floor = PosService.CouponIdFor(1, 1, 7);
            fake.Existing.Add(new SefRegisterResponse(Guid.NewGuid(), 1, 1, null, null, false, false));
            fake.Existing.Add(new SefRegisterResponse(Guid.NewGuid(), 1, 2, null, null, true, true));
            fake.Existing.Add(new SefRegisterResponse(fake.SefId, 1, 1, null, null, true, true, null, null, floor));

            var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(new CountingAtkHandler()), Atk77,
                new ThrowingKeys(), LocalMode, LocalSef(c, fake));

            Assert.IsType<OkObjectResult>(result.Result);
            Assert.Equal(["PUT /v1/local/tenant", "POST /v1/registers", "GET /v1/registers", $"POST /v1/registers/{fake.SefId}/onboard"], fake.Paths);
            var entity = await ReloadRegisterAsync(c);
            Assert.Equal((fake.SefId, (long?)floor), (entity.SefRegisterId, entity.SefCouponIdFloor));
            var adopted = await c.Db.AuditEntries.AsNoTracking().SingleAsync(a => a.EntityType == "PosRegister" && a.Action == "SefRegisterAdopted");
            Assert.Equal(register.Id.ToString(), adopted.EntityId);
            Assert.Single(fake.Onboarded);
        }

        [Fact]
        public async Task Local_Link_Adopted_RaisesSefFloorAbovePakoCoupons_NeverLowers()
        {
            var (c, register) = await _t.UnlinkedRegisterAsync();
            var session = await OpenAsync(c, register.Id);
            var now = DateTime.UtcNow;
            await AddFiscalDocumentAsync(c, register.Id, session.Id, PosService.CouponIdFor(1, 1, 20), 7, now, FiscalDocumentType.Sale);
            var sefFloor = PosService.CouponIdFor(1, 1, 5);
            var fake = new FakeSefRegisters
            {
                ProblemOn = "POST /v1/registers", Problem = new ProblemResponse(ProblemCodes.RegisterExists, "exists"), ProblemStatus = HttpStatusCode.Conflict,
            };
            fake.Existing.Add(new SefRegisterResponse(fake.SefId, 1, 1, null, null, true, true, null, null, sefFloor, 0, null));

            var result = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), Atk77, LocalMode, LocalSef(c, fake));

            Assert.IsType<OkObjectResult>(result.Result);
            Assert.Equal(["PUT /v1/local/tenant", "POST /v1/registers", "GET /v1/registers", "GET /v1/registers",
                $"PUT /v1/registers/{fake.SefId}/numbering-floor", $"POST /v1/registers/{fake.SefId}/verify"], fake.Paths);
            var today = DateOnly.FromDateTime(PosService.LocalTime(DateTime.UtcNow));
            var raised = Assert.Single(fake.Floors);
            Assert.Equal(new NumberingFloorRequest(PosService.CouponIdFor(1, 1, 20), 7, today), raised);
            Assert.True(raised.CouponIdFloor > sefFloor);
            var entity = await ReloadRegisterAsync(c);
            Assert.Equal((fake.SefId, (long?)PosService.CouponIdFor(1, 1, 20)), (entity.SefRegisterId, entity.SefCouponIdFloor));
            Assert.True(await c.Db.AuditEntries.AsNoTracking().AnyAsync(a => a.Action == "SefRegisterAdopted"));
            Assert.True(await c.Db.AuditEntries.AsNoTracking().AnyAsync(a => a.Action == "SefNumberingFloorRaised"));
        }

        [Fact]
        public async Task Remote_Link_RegisterExists_StillConflict()
        {
            var (c, register) = await _t.UnlinkedRegisterAsync();
            var fake = new FakeSefRegisters
            {
                ProblemOn = "POST /v1/registers", Problem = new ProblemResponse(ProblemCodes.RegisterExists, "exists"), ProblemStatus = HttpStatusCode.Conflict,
            };
            fake.Existing.Add(new SefRegisterResponse(fake.SefId, 1, 1, null, null, true, true));

            var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), AtkOver(new CountingAtkHandler()), Atk77,
                new ThrowingKeys(), RemoteMode, SefOver(c, fake));

            var error = Assert.IsAssignableFrom<ObjectResult>(result.Result);
            Assert.Equal((409, (object?)Text("PosSefRegisterConflict")), (error.StatusCode, error.Value));
            Assert.Equal(["POST /v1/registers"], fake.Paths);
            Assert.Empty(fake.Binds);
            Assert.Null((await ReloadRegisterAsync(c)).SefRegisterId);
        }

        [Fact]
        public async Task Local_Onboard_ForwardsReplaceUnreadableKey()
        {
            var (c, register) = await _t.UnlinkedRegisterAsync();
            var fake = new FakeSefRegisters();

            var result = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co", ReplaceUnreadableKey: true),
                AtkOver(new CountingAtkHandler()), Atk77, new ThrowingKeys(), LocalMode, LocalSef(c, fake));

            Assert.IsType<OkObjectResult>(result.Result);
            Assert.True(Assert.Single(fake.Onboarded).ReplaceUnreadableKey);
        }

        [Fact]
        public async Task Local_Sale_StoredSefManaged_AndSyncJobRegistered()
        {
            var (c, _, session) = await _t.RemoteRegisterAsync();
            var fake = new FakeSef();

            Assert.Equal(201, (await SubmitThrough(c, LocalGateway(c, fake), OneLaptop(c, session.Id))).StatusCode);

            var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
            Assert.Equal((AtkStatus.SefManaged, (DateTime?)null), (doc.AtkStatus, doc.NextRetryAt));
            var sync = new SefCouponSync(c.Db, LocalSef(c, fake), new FixedClock(doc.IssuedAt.AddMinutes(10)), NullLogger<SefCouponSync>.Instance);
            Assert.Equal(1, (await sync.RunAsync(c.Id, SefCouponSync.BatchSize, CancellationToken.None)).Checked);
            Assert.All(fake.Authorizations, a => Assert.Equal("Bearer " + _token, a));

            await using var db = await PostgresTestDatabase.CreateAsync();
            using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Production");
                b.UseSetting("ConnectionStrings:Default", db.Database.GetConnectionString());
                b.UseSetting("Jwt:Key", new string('k', 48));
                b.UseSetting("PAKO_FISCAL_KEY", Convert.ToBase64String(new byte[32]));
                b.UseSetting("ATK_APPLICATION_ID", "1");
                b.UseSetting("ATK_BASE_URL", "https://fiskalizimi.atk-ks.org");
                b.UseSetting("Desktop:Enabled", "true");
                b.UseSetting("Desktop:LaunchSecret", "s3cret");
                b.UseSetting("Sef:Mode", "Local");
                b.UseSetting("Sef:BaseUrl", "http://127.0.0.1:5399/");
                b.UseSetting("Sef:LocalToken", _token);
            });

            Assert.Contains(host.Services.GetServices<IHostedService>(), s => s is SefCouponSyncJob);
            using var scope = host.Services.CreateScope();
            Assert.IsType<HttpSefGateway>(scope.ServiceProvider.GetRequiredService<ISefGateway>());
            Assert.Equal(SefMode.Local, scope.ServiceProvider.GetRequiredService<SefModeOptions>().Mode);
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<SefCouponSync>());
        }

        [Fact]
        public async Task Local_TillSigned_Refused()
        {
            var (c, _, session) = await _t.RemoteRegisterAsync();
            var fake = new FakeSef();
            using var key = FiscalPki.GenerateKey();
            var tillSigned = Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) },
                fiscal: SignedCoupon(key, PosService.CouponIdFor(1, 1, 1), 1m, 236m));

            var result = await PosWith(c, LocalGateway(c, fake), new ThrowingKeys()).SubmitOrder(c.Id, tillSigned);

            Assert.Equal(Text("PosSefTillSignedRefused"), Assert.IsType<BadRequestObjectResult>(result.Result).Value);
            Assert.Empty(fake.Paths);
            await AssertNothingPersisted(c);
        }

        [Fact]
        public async Task Local_ClockRejected_MessageInBothLanguages()
        {
            var previous = CultureInfo.CurrentUICulture;
            try
            {
                var (c, _, session) = await _t.RemoteRegisterAsync();
                var fake = new FakeSef { Problem = new ProblemResponse(ProblemCodes.ClockRejected, "clock"), ProblemStatus = HttpStatusCode.Conflict };

                CultureInfo.CurrentUICulture = new CultureInfo("en");
                var en = await SubmitThrough(c, LocalGateway(c, fake), OneLaptop(c, session.Id));
                CultureInfo.CurrentUICulture = new CultureInfo("sq");
                var sq = await SubmitThrough(c, LocalGateway(c, fake), OneLaptop(c, session.Id));

                Assert.Equal((409, (object?)"This PC's clock is wrong, so no fiscal coupon can be signed. Correct the Windows date and time: small forward and backward corrections heal after about a minute; a large forward jump needs a restart of PAKO."), (en.StatusCode, en.Value));
                Assert.Equal((409, (object?)"Ora e këtij kompjuteri është e gabuar, prandaj nuk mund të nënshkruhet asnjë kupon fiskal. Korrigjoni datën dhe orën e Windows-it: korrigjimet e vogla përpara dhe prapa rregullohen pas rreth një minute; një kërcim i madh përpara kërkon rinisjen e PAKO-s."),
                    (sq.StatusCode, sq.Value));
                await AssertNothingPersisted(c);

                fake.Problem = new ProblemResponse(ProblemCodes.RegisterRestored, "restored");
                var restoredSq = await SubmitThrough(c, LocalGateway(c, fake), OneLaptop(c, session.Id));
                CultureInfo.CurrentUICulture = new CultureInfo("en");
                var restoredEn = await SubmitThrough(c, LocalGateway(c, fake), OneLaptop(c, session.Id));
                Assert.Equal((409, (object?)"Të dhënat fiskale të kësaj arke erdhën nga një kopje rezervë, prandaj ajo nuk mund të lëshojë më kupona. Krijoni një arkë të re (regjistër të ri) dhe regjistrojeni për të vazhduar shitjen."),
                    (restoredSq.StatusCode, restoredSq.Value));
                Assert.Equal((409, (object?)"This till's fiscal data came from a backup, so it can no longer issue coupons. Create a new till (new register) and onboard it to keep selling."),
                    (restoredEn.StatusCode, restoredEn.Value));

                fake.Problem = new ProblemResponse(ProblemCodes.TenantUnbound, "unbound");
                var unbound = await SubmitThrough(c, LocalGateway(c, fake), OneLaptop(c, session.Id));
                Assert.Equal((502, (object?)Text("PosSefRefused")), (unbound.StatusCode, unbound.Value));

                Assert.Equal("This PC's fiscal service uses its own credential; it cannot be changed here.", Text("PosSefCredentialLocal"));
                Assert.Equal("The fiscal service on this PC already belongs to another company.", Text("PosSefLocalTenantTaken"));
                CultureInfo.CurrentUICulture = new CultureInfo("sq");
                Assert.Equal("Shërbimi fiskal i këtij kompjuteri përdor kredencialin e vet; nuk mund të ndryshohet këtu.", Text("PosSefCredentialLocal"));
                Assert.Equal("Shërbimi fiskal në këtë kompjuter i përket tashmë një kompanie tjetër.", Text("PosSefLocalTenantTaken"));
                await AssertNothingPersisted(c);
            }
            finally
            {
                CultureInfo.CurrentUICulture = previous;
            }
        }

        [Fact]
        public async Task Local_EndToEnd_LinkOnboardIssueSendSync_Accepted()
        {
            await using var sef = await LocalSefHost.StartAsync(_token);
            var (c, register) = await _t.UnlinkedRegisterAsync();
            c.Clock = TimeProvider.System;
            var handler = sef.Handler;

            var verify = await Pos(c).AtkVerify(c.Id, register.Id, AtkOver(new CountingAtkHandler()), Atk77, LocalMode, LocalSef(c, handler));
            var verified = Assert.IsType<Pako.Api.Contracts.AtkVerifyResponse>(Assert.IsType<OkObjectResult>(verify.Result).Value);
            var onboard = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest(verified.VerificationCode, verified.BusinessName),
                AtkOver(new CountingAtkHandler()), Atk77, new ThrowingKeys(), LocalMode, LocalSef(c, handler));
            Assert.IsType<OkObjectResult>(onboard.Result);
            var linked = await ReloadRegisterAsync(c);
            Assert.NotNull(linked.SefRegisterId);
            Assert.Null(linked.EncryptedPrivateKeyPem);
            Assert.Contains("BEGIN CERTIFICATE", linked.CertificatePem);

            var session = await OpenAsync(c, register.Id);
            var now = DateTime.UtcNow;
            var sale = Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) }) with { OrderedAt = now };
            var issued = await SubmitThrough(c, LocalGateway(c, handler), sale, now);
            Assert.Equal(201, issued.StatusCode);
            var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
            Assert.Equal(AtkStatus.SefManaged, doc.AtkStatus);
            Assert.Equal(0, sef.Atk.CouponSends);

            sef.Advance(SendPolicy.Grace + TimeSpan.FromSeconds(1));
            await sef.RunSendOnceAsync();
            Assert.Equal(1, sef.Atk.CouponSends);
            Assert.Equal(doc.PosCouponDetails, sef.Atk.SentDetails.Single());

            var sync = new SefCouponSync(c.Db, LocalSef(c, handler), new FixedClock(doc.IssuedAt.AddMinutes(10)), NullLogger<SefCouponSync>.Instance);
            Assert.Equal((1, 1, 0), await sync.RunAsync(c.Id, SefCouponSync.BatchSize, CancellationToken.None));
            var synced = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
            Assert.Equal(AtkStatus.Accepted, synced.AtkStatus);
            Assert.NotNull(synced.AtkTransactionNo);
            Assert.Empty(await c.Db.SefCredentials.AsNoTracking().ToListAsync());
        }

        private sealed class LocalSefHost : IAsyncDisposable
        {
            private readonly WebApplicationFactory<LocalProgram> _factory;
            private readonly SteppingClock _clock;
            private readonly string _directory;

            private LocalSefHost(WebApplicationFactory<LocalProgram> factory, SteppingClock clock, FakeAtkCa atk, string directory)
            {
                _factory = factory;
                _clock = clock;
                Atk = atk;
                _directory = directory;
                Handler = factory.Server.CreateHandler();
            }

            public HttpMessageHandler Handler { get; }

            public FakeAtkCa Atk { get; }

            public static Task<LocalSefHost> StartAsync(string token)
            {
                var directory = Path.Combine(Path.GetTempPath(), "pako-sef-local-" + Guid.NewGuid().ToString("N"));
                var clock = new SteppingClock(new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero));
                var atk = new FakeAtkCa();
                var factory = new WebApplicationFactory<LocalProgram>().WithWebHostBuilder(b =>
                {
                    b.UseEnvironment("Testing");
                    b.UseSetting("SEF_LOCAL_DATA", directory);
                    b.UseSetting("SEF_LOCAL_TOKEN", token);
                    b.UseSetting("SEF_ATK_APPLICATION_ID", "77");
                    b.UseSetting("urls", "http://127.0.0.1:0");
                    b.UseSetting("Sef:Jobs:Send:Enabled", "false");
                    b.UseSetting("Sef:Jobs:Deadline:Enabled", "false");
                    b.UseSetting("Sef:AllowDevKey", "true");
                    b.ConfigureLogging(l => l.ClearProviders());
                    b.ConfigureTestServices(s =>
                    {
                        s.AddSingleton<TimeProvider>(clock);
                        s.AddHttpClient<AtkFiscalClient>().ConfigurePrimaryHttpMessageHandler(() => atk);
                    });
                });
                return Task.FromResult(new LocalSefHost(factory, clock, atk, directory));
            }

            public void Advance(TimeSpan by) => _clock.Now += by;

            public Task RunSendOnceAsync() => ActivatorUtilities.CreateInstance<CouponSendJob>(_factory.Services).RunOnceAsync(CancellationToken.None);

            public async ValueTask DisposeAsync()
            {
                Handler.Dispose();
                await _factory.DisposeAsync();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                try
                {
                    Directory.Delete(_directory, true);
                }
                catch (IOException)
                {
                }
                Atk.Dispose();
            }
        }

        private sealed class SteppingClock(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = now;

            public override DateTimeOffset GetUtcNow() => Now;
        }

        private sealed class FakeAtkCa : HttpMessageHandler
        {
            private readonly X509Certificate2 _ca;
            private readonly List<string> _sent = [];
            private int _transaction = 5000;

            public FakeAtkCa()
            {
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var request = new CertificateRequest("CN=PAKO Test ATK CA", key, HashAlgorithmName.SHA256);
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
                using var self = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddYears(10));
                _ca = X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
            }

            public int CouponSends { get { lock (_sent) return _sent.Count; } }

            public IReadOnlyList<string> SentDetails { get { lock (_sent) return _sent.ToList(); } }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (path.StartsWith("/ca/verify/", StringComparison.Ordinal))
                {
                    return Json(new { business_name = "Market Co", verification_code = "654321" });
                }
                if (path == "/ca/signcsr")
                {
                    var csr = CertificateRequest.LoadSigningRequestPem(body.RootElement.GetProperty("csr").GetString()!, HashAlgorithmName.SHA256);
                    using var leaf = csr.Create(_ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2), RandomNumberGenerator.GetBytes(8));
                    return Json(new { signed_certificate = leaf.ExportCertificatePem() });
                }
                if (path == "/pos/coupon")
                {
                    lock (_sent) _sent.Add(body.RootElement.GetProperty("details").GetString()!);
                    return Json(new { message = "ok", transaction_id = Interlocked.Increment(ref _transaction) });
                }
                if (path == "/citizen/coupon") return Json(new { message = "ok" });
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            private static HttpResponseMessage Json(object body) =>
                new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

            protected override void Dispose(bool disposing)
            {
                if (disposing) _ca.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
