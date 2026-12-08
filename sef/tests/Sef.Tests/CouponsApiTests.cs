using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Sef.Cloud.Data;
using Sef.Cloud.Services;
using Sef.Contracts;
using Sef.Core.Keys;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Atk;
using Sef.Fiscal.Xk.Issuing;
using ContractState = Sef.Contracts.CouponState;
using DataState = Sef.Cloud.Data.CouponState;

namespace Sef.Tests;

public class CouponsApiTests
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private static readonly DateTimeOffset GoldenTime = new(2026, 12, 7, 10, 30, 0, TimeSpan.Zero);

    private static string Load(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, name));

    private static IssueCouponRequest Sale(Guid registerId, string key = "key-1", DateTimeOffset? time = null) => new(
        key, registerId, CouponKind.Sale, time ?? DateTimeOffset.UtcNow, "operator-1",
        [new IssueLine("Kafe", 2m, 1.50m, 3.00m, "E", "TT", "ITEM-001", "cope")],
        [new IssuePayment(PaymentKind.Cash, 3.00m)], null, 0m);

    private static long FirstCouponId(int branch = 1, int pos = 1) => CouponIds.CouponIdFor(branch, pos, 1);

    private static async Task<(HttpStatusCode Status, CouponResponse? Body)> Post(HttpClient client, IssueCouponRequest request)
    {
        var response = await client.PostAsJsonAsync("/v1/coupons", request, Json);
        var body = response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<CouponResponse>(Json) : null;
        return (response.StatusCode, body);
    }

    private static async Task<ProblemResponse> PostProblem(HttpClient client, IssueCouponRequest request, HttpStatusCode expected)
    {
        var response = await client.PostAsJsonAsync("/v1/coupons", request, Json);
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ProblemResponse>(Json))!;
    }

    private static async Task<List<SefCoupon>> Rows(SefApi api)
    {
        await using var db = api.Database.CreateContext();
        return await db.Coupons.AsNoTracking().OrderBy(c => c.CouponId).ToListAsync();
    }

    [Fact]
    public async Task Issue_NewKey_Returns201_AndPersistsOneRow()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);

        var (status, body) = await Post(api.ClientFor(tenant), Sale(register.Id));

        Assert.Equal(HttpStatusCode.Created, status);
        var row = Assert.Single(await Rows(api));
        Assert.Equal(body!.Id, row.Id);
        Assert.Equal(tenant, row.TenantId);
        Assert.Equal(register.Id, row.RegisterId);
        Assert.Equal("key-1", row.IdempotencyKey);
        Assert.Equal("Sale", row.Kind);
        Assert.Equal(FirstCouponId(), row.CouponId);
        Assert.Equal(1, row.DailyNumber);
        Assert.Equal(DataState.Pending, row.State);
        Assert.Equal(row.IssuedAt + TimeSpan.FromHours(48), row.SendBy);
        Assert.NotNull(row.NextRetryAt);
        Assert.Equal(ContractState.Pending, body.State);
    }

    [Fact]
    public async Task Coupon_RecordsTheCertificateThumbprintThatSignedIt()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        using var certificate = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(register.CertificatePem);

        var (status, _) = await Post(api.ClientFor(tenant), Sale(register.Id));

        Assert.Equal(HttpStatusCode.Created, status);
        var row = Assert.Single(await Rows(api));
        Assert.Equal(certificate.Thumbprint, row.CertificateThumbprint);

        await using var db = api.Database.CreateContext();
        var tamper = () => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE sef.coupons SET \"CertificateThumbprint\" = 'forged' WHERE \"Id\" = {row.Id}");
        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(tamper);
        Assert.Equal(Npgsql.PostgresErrorCodes.IntegrityConstraintViolation, refused.SqlState);
    }

    [Fact]
    public async Task Issue_SameKeyTwice_Returns200_SameCoupon()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = api.ClientFor(tenant);
        var request = Sale(register.Id);

        var first = await Post(client, request);
        var second = await Post(client, request);

        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.Equal(HttpStatusCode.OK, second.Status);
        Assert.Equal(first.Body, second.Body);
        Assert.Single(await Rows(api));
    }

    [Fact]
    public async Task Issue_SameKeyConcurrently_CreatesOneCoupon()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = api.ClientFor(tenant);
        var request = Sale(register.Id, "race");

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Post(client, request)));

        Assert.Equal(1, results.Count(r => r.Status == HttpStatusCode.Created));
        Assert.Equal(7, results.Count(r => r.Status == HttpStatusCode.OK));
        Assert.Single(results.Select(r => r.Body!.Id).Distinct());
        var row = Assert.Single(await Rows(api));
        Assert.Equal(FirstCouponId(), row.CouponId);
    }

    [Fact]
    public async Task Issue_SameKeyDifferentPayload_Returns409()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = api.ClientFor(tenant);
        var request = Sale(register.Id);
        await Post(client, request);

        var problem = await PostProblem(client, request with { OperatorId = "operator-2" }, HttpStatusCode.Conflict);

        Assert.Equal(ProblemCodes.DuplicateKeyDifferentPayload, problem.Code);
        Assert.Single(await Rows(api));
    }

    [Fact]
    public async Task Issue_SameKeyTwoTenants_TwoCoupons()
    {
        await using var api = await SefApi.CreateAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var registerA = await api.AddRegisterAsync(tenantA);
        var registerB = await api.AddRegisterAsync(tenantB);

        var a = await Post(api.ClientFor(tenantA), Sale(registerA.Id, "shared"));
        var b = await Post(api.ClientFor(tenantB), Sale(registerB.Id, "shared"));

        Assert.Equal(HttpStatusCode.Created, a.Status);
        Assert.Equal(HttpStatusCode.Created, b.Status);
        Assert.NotEqual(a.Body!.Id, b.Body!.Id);
        Assert.Equal(FirstCouponId(), a.Body.CouponId);
        Assert.Equal(FirstCouponId(), b.Body.CouponId);
        Assert.Equal(2, (await Rows(api)).Count);
    }

    [Fact]
    public async Task Issue_ForeignTenantRegister_Returns404()
    {
        await using var api = await SefApi.CreateAsync();
        var register = await api.AddRegisterAsync(Guid.NewGuid());

        var problem = await PostProblem(api.ClientFor(Guid.NewGuid()), Sale(register.Id), HttpStatusCode.NotFound);

        Assert.Equal(ProblemCodes.NotFound, problem.Code);
        Assert.Empty(await Rows(api));
    }

    [Fact]
    public async Task Issue_RegisterWithUnreadableKey_Returns503_KeyUnavailable_AndSignsNothing()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var other = new AesGcmKeyStore(new Dictionary<string, byte[]> { ["v1"] = RandomNumberGenerator.GetBytes(32) }, "v1", "SEF_KEY");
        var register = await api.AddRegisterAsync(tenant, protectWith: other);

        var problem = await PostProblem(api.ClientFor(tenant), Sale(register.Id), HttpStatusCode.ServiceUnavailable);

        Assert.Equal(ProblemCodes.KeyUnavailable, problem.Code);
        Assert.DoesNotContain("PRIVATE KEY", problem.Message);
        Assert.Empty(await Rows(api));
    }

    [Fact]
    public async Task Issue_ExpiredCertificate_Refused_Neni26_5()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant, expired: true);

        var problem = await PostProblem(api.ClientFor(tenant), Sale(register.Id), HttpStatusCode.Conflict);

        Assert.Equal(ProblemCodes.CertificateExpired, problem.Code);
        Assert.Empty(await Rows(api));
    }

    [Fact]
    public async Task Issue_TrainingKind_NeverPending()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);

        var (status, body) = await Post(api.ClientFor(tenant), Sale(register.Id) with { Kind = CouponKind.Training });

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(ContractState.NotSent, body!.State);
        Assert.Null(body.SendBy);
        var row = Assert.Single(await Rows(api));
        Assert.Equal("Training", row.Kind);
        Assert.Equal(DataState.NotSent, row.State);
        Assert.Null(row.SendBy);
        Assert.Null(row.NextRetryAt);
        Assert.Equal(CouponType.Sale, PosCoupon.Parser.ParseFrom(Convert.FromBase64String(body.Details)).Type);
    }

    [Theory]
    [InlineData(CouponKind.Cancel)]
    [InlineData(CouponKind.Return)]
    public async Task Issue_CancelWithoutReference_Returns400(CouponKind kind)
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);

        var problem = await PostProblem(api.ClientFor(tenant), Sale(register.Id) with { Kind = kind }, HttpStatusCode.BadRequest);

        Assert.Equal(ProblemCodes.Validation, problem.Code);
        Assert.Empty(await Rows(api));
    }

    [Theory]
    [InlineData(CouponKind.Cancel, CouponType.Cancel)]
    [InlineData(CouponKind.Return, CouponType.Return)]
    public async Task Issue_CancelAndReturn_CarryTheReferenceCouponId(CouponKind kind, CouponType type)
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = api.ClientFor(tenant);
        var sale = (await Post(client, Sale(register.Id, "sale"))).Body!;

        var (status, body) = await Post(client, Sale(register.Id, "reverse") with { Kind = kind, ReferenceCouponId = sale.CouponId });

        Assert.Equal(HttpStatusCode.Created, status);
        var pos = PosCoupon.Parser.ParseFrom(Convert.FromBase64String(body!.Details));
        Assert.Equal(type, pos.Type);
        Assert.Equal((ulong)sale.CouponId, pos.ReferenceNo);
        var row = (await Rows(api)).Single(r => r.Id == body.Id);
        Assert.Equal(sale.CouponId, row.ReferenceCouponId);
        Assert.Equal(kind.ToString(), row.Kind);
        Assert.Equal(DataState.Pending, row.State);
    }

    [Fact]
    public async Task Issue_CommittedBeforeResponse()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);

        var (_, body) = await Post(api.ClientFor(tenant), Sale(register.Id));

        var row = Assert.Single(await Rows(api));
        var stored = new CouponResponse(row.Id, row.CouponId, row.DailyNumber, row.VerificationNo,
            new DateTimeOffset(row.IssuedAt, TimeSpan.Zero), row.QrCode, row.PosCouponDetails, row.Signature, ContractState.Pending,
            row.SendBy is { } sendBy ? new DateTimeOffset(sendBy, TimeSpan.Zero) : null, row.AtkTransactionNo, row.AtkError);
        Assert.Equal(stored, body);
    }

    [Fact]
    public async Task Issue_RangeExhausted_Returns409()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        await using (var db = api.Database.CreateContext())
        {
            db.Coupons.Add(new SefCoupon
            {
                Id = Guid.NewGuid(), TenantId = tenant, RegisterId = register.Id, IdempotencyKey = "last", RequestHash = "h", Kind = "Sale",
                CouponId = CouponIds.CouponIdFor(1, 1, CouponIds.LastSequence), DailyNumber = 1, VerificationNo = "V",
                IssuedAt = DateTime.UtcNow.AddDays(-2), PosCouponDetails = "d", Signature = "s", QrCode = "q", State = DataState.Accepted,
            });
            await db.SaveChangesAsync();
        }

        var problem = await PostProblem(api.ClientFor(tenant), Sale(register.Id), HttpStatusCode.Conflict);

        Assert.Equal(ProblemCodes.RangeExhausted, problem.Code);
        Assert.Single(await Rows(api));
    }

    [Fact]
    public async Task Issue_TimeMoreThanFiveMinutesAhead_Returns400()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);

        var problem = await PostProblem(api.ClientFor(tenant), Sale(register.Id, time: DateTimeOffset.UtcNow.AddMinutes(6)), HttpStatusCode.BadRequest);

        Assert.Equal(ProblemCodes.Validation, problem.Code);
        Assert.Empty(await Rows(api));
    }

    [Fact]
    public async Task Get_OwnCoupon_Returns200()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var (_, body) = await Post(api.ClientFor(tenant), Sale(register.Id));

        var own = await api.ClientFor(tenant).GetFromJsonAsync<CouponResponse>($"/v1/coupons/{body!.Id}", Json);

        Assert.Equal(body, own);
    }

    [Fact]
    public async Task Get_ForeignTenantCoupon_Returns404()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var (_, body) = await Post(api.ClientFor(tenant), Sale(register.Id));

        var response = await api.ClientFor(Guid.NewGuid()).GetAsync($"/v1/coupons/{body!.Id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(ProblemCodes.NotFound, (await response.Content.ReadFromJsonAsync<ProblemResponse>(Json))!.Code);
    }

    [Fact]
    public async Task Issue_InvalidLines_Returns400_AndNoRowAndNoNumberConsumed()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = api.ClientFor(tenant);

        var problem = await PostProblem(client, Sale(register.Id, "bad") with { Payments = [new IssuePayment(PaymentKind.Cash, 2.00m)] }, HttpStatusCode.BadRequest);
        var unknownLetter = await PostProblem(client, Sale(register.Id, "bad-letter") with { Lines = [new IssueLine("Kafe", 1m, 3m, 3m, "Z", null, null)] }, HttpStatusCode.BadRequest);

        Assert.Equal(ProblemCodes.Validation, problem.Code);
        Assert.Equal(ProblemCodes.Validation, unknownLetter.Code);
        Assert.Empty(await Rows(api));
        var (status, body) = await Post(client, Sale(register.Id, "good"));
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(FirstCouponId(), body!.CouponId);
        Assert.Equal(1, body.DailyNumber);
    }

    [Fact]
    public async Task Issue_NullUnitAndCategory_UseThePakoFallbacks()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);

        var (_, body) = await Post(api.ClientFor(tenant), Sale(register.Id) with { Lines = [new IssueLine("Kafe", 2m, 1.50m, 3.00m, "E", null, null)] });

        var item = Assert.Single(PosCoupon.Parser.ParseFrom(Convert.FromBase64String(body!.Details)).Items);
        Assert.Equal("copë", item.Unit);
        Assert.Equal("TT", item.Type);
    }

    [Fact]
    public async Task Issue_BlankUnitAndCategory_PassThroughUnchanged()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);

        var (status, body) = await Post(api.ClientFor(tenant), Sale(register.Id) with { Lines = [new IssueLine("Kafe", 2m, 1.50m, 3.00m, "E", "", null, "")] });

        Assert.Equal(HttpStatusCode.Created, status);
        var item = Assert.Single(PosCoupon.Parser.ParseFrom(Convert.FromBase64String(body!.Details)).Items);
        Assert.Equal("", item.Unit);
        Assert.Equal("", item.Type);
    }

    [Theory]
    [InlineData(CouponKind.Sale)]
    [InlineData(CouponKind.Training)]
    public async Task Issue_SaleOrTrainingWithReference_Returns400(CouponKind kind)
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);

        var problem = await PostProblem(api.ClientFor(tenant), Sale(register.Id) with { Kind = kind, ReferenceCouponId = FirstCouponId() }, HttpStatusCode.BadRequest);

        Assert.Equal(ProblemCodes.Validation, problem.Code);
        Assert.Empty(await Rows(api));
    }

    [Fact]
    public async Task Issue_TimeOlderThanTheOfflineDeadline_Returns400_TooOld()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);

        var problem = await PostProblem(api.ClientFor(tenant), Sale(register.Id, time: DateTimeOffset.UtcNow.AddHours(-48).AddMinutes(-6)), HttpStatusCode.BadRequest);

        Assert.Equal(ProblemCodes.TooOld, problem.Code);
        Assert.Empty(await Rows(api));
    }

    [Fact]
    public async Task Issue_ByteParity_WithTheGoldenSaleFixture()
    {
        await using var api = await SefApi.CreateAsync(new FixedClock(GoldenTime));
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var request = JsonSerializer.Deserialize<IssueCouponRequest>(Load("Fixtures/issue-sale-request.json"), Json)! with { RegisterId = register.Id };

        var (status, body) = await Post(api.ClientFor(tenant), request);

        Assert.Equal(HttpStatusCode.Created, status);
        var golden = JsonNode.Parse(Load("Golden/sale.json"))!;
        var pos = PosCoupon.Parser.ParseFrom(Convert.FromBase64String(body!.Details));
        var citizen = CitizenCoupon.Parser.ParseFrom(Convert.FromBase64String(body.QrCode.Split('|')[0]));
        Assert.Equal(GoldenTime, body.IssuedAt);
        Assert.Equal((ulong)FirstCouponId(), pos.CouponId);
        Assert.Equal(body.VerificationNo, pos.VerificationNo);
        Assert.True(JsonNode.DeepEquals(WithoutAssigned(golden["posJson"]!), WithoutAssigned(JsonNode.Parse(JsonFormatter.Default.Format(pos))!)),
            JsonFormatter.Default.Format(pos));
        Assert.True(JsonNode.DeepEquals(WithoutAssigned(golden["citizenJson"]!), WithoutAssigned(JsonNode.Parse(JsonFormatter.Default.Format(citizen))!)),
            JsonFormatter.Default.Format(citizen));

        var (publicKey, _, _, _) = FiscalPki.ReadCertificate(register.CertificatePem!);
        using (publicKey)
        {
            Assert.True(CouponVerifier.Verify(publicKey, body.Details, body.Signature));
            Assert.NotNull(CouponVerifier.ReadQrCode(publicKey, body.QrCode));
        }
    }

    private static JsonObject WithoutAssigned(JsonNode node)
    {
        var copy = node.DeepClone().AsObject();
        copy.Remove("CouponId");
        copy.Remove("VerificationNo");
        return copy;
    }

    [Fact]
    public async Task GetRegisters_ListsOnlyTheTenantsRegisters()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        await api.AddRegisterAsync(Guid.NewGuid());

        var registers = await api.ClientFor(tenant).GetFromJsonAsync<RegisterResponse[]>("/v1/registers", Json);

        var only = Assert.Single(registers!);
        Assert.Equal(register.Id, only.Id);
        Assert.True(only.KeyAvailable);
        Assert.Contains("O=811234567", only.CertificateSubject);
        Assert.NotNull(only.CertificateNotAfter);
    }

    [Fact]
    public async Task GetRegisters_KeyAvailable_IsATestDecrypt()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var healthy = await api.AddRegisterAsync(tenant);
        var unknownKeyId = await api.AddRegisterAsync(tenant, pos: 2, protectWith:
            new AesGcmKeyStore(new Dictionary<string, byte[]> { ["v9"] = RandomNumberGenerator.GetBytes(32) }, "v9", "SEF_KEY"));
        var wrongKey = await api.AddRegisterAsync(tenant, pos: 3, protectWith:
            new AesGcmKeyStore(new Dictionary<string, byte[]> { [AesGcmKeyStore.DevKeyId] = RandomNumberGenerator.GetBytes(32) }, AesGcmKeyStore.DevKeyId, "SEF_KEY"));

        var registers = (await api.ClientFor(tenant).GetFromJsonAsync<RegisterResponse[]>("/v1/registers", Json))!.ToDictionary(r => r.Id);

        Assert.True(registers[healthy.Id].KeyAvailable);
        Assert.False(registers[unknownKeyId.Id].KeyAvailable);
        Assert.False(registers[wrongKey.Id].KeyAvailable);
    }

    [Fact]
    public void RequestHash_IsStable()
    {
        var registerId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var request = Sale(registerId, "k", GoldenTime);

        var hash = CouponService.RequestHash(request);

        Assert.Equal(hash, CouponService.RequestHash(Sale(registerId, "k", GoldenTime)));
        Assert.Equal(64, hash.Length);
        Assert.Equal(hash, CouponService.RequestHash(request with { Time = GoldenTime.ToOffset(TimeSpan.FromHours(1)) }));
        Assert.Equal(hash, CouponService.RequestHash(request with
        {
            Lines = [new IssueLine("Kafe", 2.000m, 1.5m, 3m, "E", "TT", "ITEM-001", "cope")],
            Payments = [new IssuePayment(PaymentKind.Cash, 3m)],
            TotalDiscount = 0.00m,
        }));
        Assert.NotEqual(hash, CouponService.RequestHash(request with { Lines = [new IssueLine("Kafe", 2m, 1.50m, 3.00m, "E", "TT", "ITEM-002", "cope")] }));
        Assert.NotEqual(hash, CouponService.RequestHash(request with { IdempotencyKey = "other" }));
        Assert.NotEqual(hash, CouponService.RequestHash(request with { Kind = CouponKind.Training }));
        Assert.Equal("5b8498319d73bf519d6c277d695fe316f49680f41250b276febb31e9a44d6172", hash);
    }

    private static Task<HttpResponseMessage> Retry(HttpClient client, Guid id) => client.PostAsync($"/v1/coupons/{id}/retry", null);

    [Fact]
    public async Task Retry_WhileJobIsSending_Returns409_CouponBeingSent()
    {
        var clock = MutableClock.StartingNow();
        var atk = new FakeAtk();
        await using var api = await SefApi.CreateAsync(clock, atk);
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var coupon = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), null);
        var client = api.ClientFor(tenant);
        HttpStatusCode? status = null;
        ProblemResponse? problem = null;
        atk.OnSend = async _ =>
        {
            atk.OnSend = null;
            var response = await Retry(client, coupon.Id);
            status = response.StatusCode;
            problem = await response.Content.ReadFromJsonAsync<ProblemResponse>(Json);
        };

        await api.NewJob().RunOnceAsync(CancellationToken.None);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(ProblemCodes.CouponBeingSent, problem!.Code);
        Assert.Equal(1, atk.Calls);
        var row = await api.CouponAsync(coupon.Id);
        Assert.Equal((DataState.Accepted, 1), (row.State, row.Attempts));
    }

    [Fact]
    public async Task Retry_ForeignTenant_Returns404()
    {
        var clock = MutableClock.StartingNow();
        var atk = new FakeAtk();
        await using var api = await SefApi.CreateAsync(clock, atk);
        var register = await api.AddRegisterAsync(Guid.NewGuid());
        var coupon = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), null);

        var response = await Retry(api.ClientFor(Guid.NewGuid()), coupon.Id);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(ProblemCodes.NotFound, (await response.Content.ReadFromJsonAsync<ProblemResponse>(Json))!.Code);
        Assert.Equal(0, atk.Calls);
        Assert.Equal(0, (await api.CouponAsync(coupon.Id)).Attempts);
    }

    [Fact]
    public async Task Retry_Rejected_CanBeRetriedManually()
    {
        var clock = MutableClock.StartingNow();
        var atk = new FakeAtk { Respond = _ => FakeAtk.Reject("bad") };
        await using var api = await SefApi.CreateAsync(clock, atk);
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var coupon = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), null);
        await api.NewJob().RunOnceAsync(CancellationToken.None);
        Assert.Equal(DataState.Rejected, (await api.CouponAsync(coupon.Id)).State);
        atk.Respond = FakeAtk.Accept;

        var response = await Retry(api.ClientFor(tenant), coupon.Id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<CouponResponse>(Json))!;
        Assert.Equal((ContractState.Accepted, 5002UL, (string?)null), (body.State, body.AtkTransactionNo, body.AtkError));
        var row = await api.CouponAsync(coupon.Id);
        Assert.Equal((DataState.Accepted, 2), (row.State, row.Attempts));
        Assert.Equal(2, (await api.LogAsync()).Count);
    }

    [Fact]
    public async Task Retry_WritesOneCouponRetriedEvent_RefusedRetryWritesNone()
    {
        var clock = MutableClock.StartingNow();
        var atk = new FakeAtk();
        await using var api = await SefApi.CreateAsync(clock, atk);
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var coupon = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), null);
        var (credential, token) = api.Mint(tenant);
        var client = api.ClientWithToken(token);

        Assert.Equal(HttpStatusCode.NotFound, (await Retry(api.ClientFor(Guid.NewGuid()), coupon.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Retry(client, coupon.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Retry(client, coupon.Id)).StatusCode);

        await using var db = api.Database.CreateContext();
        var retried = Assert.Single(await db.AuditEvents.AsNoTracking().ToListAsync());
        Assert.Equal((AuditKinds.CouponRetried, tenant, (Guid?)credential.Id, (Guid?)register.Id),
            (retried.Kind, retried.TenantId, retried.CredentialId, retried.RegisterId));
        Assert.Contains(coupon.CouponId.ToString(System.Globalization.CultureInfo.InvariantCulture), retried.Detail);
        Assert.DoesNotContain(token, retried.Detail);
    }

    [Fact]
    public async Task Retry_ExhaustedPending_SendsOnceMore()
    {
        var clock = MutableClock.StartingNow();
        var atk = new FakeAtk();
        await using var api = await SefApi.CreateAsync(clock, atk);
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var coupon = await api.AddCouponAsync(register, clock.UtcNow.AddHours(-10), null, attempts: 10);

        var response = await Retry(api.ClientFor(tenant), coupon.Id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, atk.Calls);
        Assert.Equal((DataState.Accepted, 11), ((await api.CouponAsync(coupon.Id)).State, (await api.CouponAsync(coupon.Id)).Attempts));
    }

    [Fact]
    public async Task Retry_UnreadableOk_StaysPending_AndLogsTheAttempt()
    {
        var clock = MutableClock.StartingNow();
        var atk = new FakeAtk { Respond = _ => FakeAtk.Status(200, "{not json") };
        await using var api = await SefApi.CreateAsync(clock, atk);
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var coupon = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), null);

        var response = await Retry(api.ClientFor(tenant), coupon.Id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ContractState.Pending, (await response.Content.ReadFromJsonAsync<CouponResponse>(Json))!.State);
        var row = await api.CouponAsync(coupon.Id);
        Assert.Equal((DataState.Pending, 1, clock.UtcNow.AddMinutes(1)), (row.State, row.Attempts, row.NextRetryAt));
        Assert.Single(await api.LogAsync());
    }

    [Theory]
    [InlineData(DataState.NotSent)]
    [InlineData(DataState.Accepted)]
    public async Task Retry_TrainingOrAccepted_Returns409(DataState state)
    {
        var clock = MutableClock.StartingNow();
        var atk = new FakeAtk();
        await using var api = await SefApi.CreateAsync(clock, atk);
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var coupon = await api.AddCouponAsync(register, clock.UtcNow.AddMinutes(-10), null, state, kind: state == DataState.NotSent ? "Training" : "Sale");

        var response = await Retry(api.ClientFor(tenant), coupon.Id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(ProblemCodes.Validation, (await response.Content.ReadFromJsonAsync<ProblemResponse>(Json))!.Code);
        Assert.Equal(0, atk.Calls);
    }
}
