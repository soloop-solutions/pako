using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Sef.Client;
using Sef.Contracts;
using Sef.Core.Keys;
using Sef.Fiscal.Xk.Issuing;
using SefAtkOptions = Sef.Core.Atk.SefAtkOptions;
using SefProblemException = Sef.Client.SefProblemException;

namespace Sef.Tests;

public class SefClientTests
{
    private const string Token = "sef_live_secret-token-value-0123456789";

    private static IssueCouponRequest Sale(Guid registerId, string key = "key-1", decimal price = 1.50m) => new(
        key, registerId, CouponKind.Sale, DateTimeOffset.UtcNow, "operator-1",
        [new IssueLine("Kafe", 2m, price, price * 2, "E", "TT", "ITEM-001", "cope")],
        [new IssuePayment(PaymentKind.Cash, price * 2)], null, 0m);

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private static SefClient ClientOver(Handler handler, TimeSpan? timeout = null)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://sef.test/"), Timeout = timeout ?? TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return new SefClient(http);
    }

    [Fact]
    public async Task SefClient_GetOutboxStatus()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        await api.AddCouponAsync(register, DateTime.UtcNow.AddHours(-30), DateTime.UtcNow);
        var client = new SefClient(api.ClientFor(tenant));

        var status = await client.GetOutboxStatusAsync(CancellationToken.None);

        Assert.Equal((1, 1, 0, 0, 0), (status.Pending, status.Past24h, status.Past36h, status.Overdue, status.Rejected));
        Assert.NotNull(status.OldestPendingIssuedAt);
    }

    [Fact]
    public async Task Issue_ReturnsCouponAndReplayedFlag()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = new SefClient(api.ClientFor(tenant));

        var result = await client.IssueCouponAsync(Sale(register.Id), CancellationToken.None);

        Assert.False(result.Replayed);
        Assert.Equal(CouponIds.CouponIdFor(1, 1, 1), result.Coupon.CouponId);
        Assert.Equal(1, result.Coupon.DailyNumber);
        Assert.Equal(CouponState.Pending, result.Coupon.State);
        Assert.False(string.IsNullOrEmpty(result.Coupon.Signature));
        Assert.Equal(result.Coupon, await client.GetCouponAsync(result.Coupon.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Issue_SameKeyTwice_ReplayedTrue_SameCoupon()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = new SefClient(api.ClientFor(tenant));
        var request = Sale(register.Id);

        var first = await client.IssueCouponAsync(request, CancellationToken.None);
        var second = await client.IssueCouponAsync(request, CancellationToken.None);

        Assert.False(first.Replayed);
        Assert.True(second.Replayed);
        Assert.Equal(first.Coupon, second.Coupon);
    }

    [Fact]
    public async Task Issue_DifferentPayload_ThrowsProblem_DuplicateKeyDifferentPayload()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = new SefClient(api.ClientFor(tenant));
        await client.IssueCouponAsync(Sale(register.Id), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<SefProblemException>(() => client.IssueCouponAsync(Sale(register.Id, price: 2m), CancellationToken.None));

        Assert.Equal(ProblemCodes.DuplicateKeyDifferentPayload, ex.Code);
        Assert.Equal(409, ex.Status);
    }

    [Fact]
    public async Task Issue_KeyUnavailable_ThrowsProblem_NotUnavailable()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var other = new AesGcmKeyStore(new Dictionary<string, byte[]> { ["v1"] = RandomNumberGenerator.GetBytes(32) }, "v1", "SEF_KEY");
        var register = await api.AddRegisterAsync(tenant, protectWith: other);
        var client = new SefClient(api.ClientFor(tenant));

        var ex = await Assert.ThrowsAsync<SefProblemException>(() => client.IssueCouponAsync(Sale(register.Id), CancellationToken.None));

        Assert.Equal(ProblemCodes.KeyUnavailable, ex.Code);
        Assert.Equal(503, ex.Status);
    }

    [Fact]
    public async Task Issue_ServerDown_ThrowsSefUnavailable()
    {
        var refused = ClientOver(new Handler((_, _) => throw new HttpRequestException("Connection refused")));
        await Assert.ThrowsAsync<SefUnavailableException>(() => refused.IssueCouponAsync(Sale(Guid.NewGuid()), CancellationToken.None));

        var gateway = ClientOver(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<html><body>502 Bad Gateway</body></html>", Encoding.UTF8, "text/html"),
        })));
        await Assert.ThrowsAsync<SefUnavailableException>(() => gateway.IssueCouponAsync(Sale(Guid.NewGuid()), CancellationToken.None));
    }

    [Fact]
    public async Task Issue_Timeout_ThrowsSefUnavailable()
    {
        var slow = ClientOver(new Handler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.Created);
        }), TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAsync<SefUnavailableException>(() => slow.IssueCouponAsync(Sale(Guid.NewGuid()), CancellationToken.None));
    }

    [Fact]
    public async Task Issue_CallerCancels_ThrowsOperationCanceled()
    {
        var slow = ClientOver(new Handler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.Created);
        }));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.IssueCouponAsync(Sale(Guid.NewGuid()), cts.Token));
    }

    [Fact]
    public async Task Issue_Unauthorized_ThrowsProblem_Unauthorized()
    {
        await using var api = await SefApi.CreateAsync();
        var client = new SefClient(api.ClientWithToken("sef_bogus_token"));

        var ex = await Assert.ThrowsAsync<SefProblemException>(() => client.IssueCouponAsync(Sale(Guid.NewGuid()), CancellationToken.None));

        Assert.Equal(ProblemCodes.Unauthorized, ex.Code);
        Assert.Equal(401, ex.Status);
    }

    [Fact]
    public async Task Onboard_Verify_List_RoundTrip()
    {
        var atk = new FakeAtkCa();
        await using var api = await SefApi.CreateAsync(atk: atk, services: s => s.AddSingleton(new SefAtkOptions { ApplicationId = 77 }));
        var client = new SefClient(api.ClientFor(Guid.NewGuid()));

        var created = await client.CreateRegisterAsync(new CreateRegisterRequest(1, 1, 811234567, "FN-0001", "Prishtinë"), CancellationToken.None);
        var verified = await client.VerifyRegisterAsync(created.Id, CancellationToken.None);
        var onboarded = await client.OnboardRegisterAsync(created.Id, new OnboardRegisterRequest(verified.VerificationCode, verified.BusinessName), CancellationToken.None);
        var list = await client.ListRegistersAsync(CancellationToken.None);

        Assert.False(created.KeyAvailable);
        Assert.Equal(("Market Co", "123456"), (verified.BusinessName, verified.VerificationCode));
        Assert.True(onboarded.KeyAvailable);
        Assert.NotNull(onboarded.CertificateThumbprint);
        Assert.Equal(onboarded, Assert.Single(list));
    }

    [Fact]
    public async Task Get_ForeignTenant_ThrowsNotFound()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var issued = await new SefClient(api.ClientFor(tenant)).IssueCouponAsync(Sale(register.Id), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<SefProblemException>(() => new SefClient(api.ClientFor(Guid.NewGuid())).GetCouponAsync(issued.Coupon.Id, CancellationToken.None));

        Assert.Equal(ProblemCodes.NotFound, ex.Code);
        Assert.Equal(404, ex.Status);
    }

    [Fact]
    public async Task Client_NeverLogsOrIncludesTheTokenInExceptions()
    {
        var failures = new List<Exception>
        {
            await Assert.ThrowsAsync<SefUnavailableException>(() =>
                ClientOver(new Handler((_, _) => throw new HttpRequestException("Connection refused"))).IssueCouponAsync(Sale(Guid.NewGuid()), CancellationToken.None)),
            await Assert.ThrowsAsync<SefUnavailableException>(() =>
                ClientOver(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)))).ListRegistersAsync(CancellationToken.None)),
            await Assert.ThrowsAsync<SefProblemException>(() =>
                ClientOver(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)))).GetCouponAsync(Guid.NewGuid(), CancellationToken.None)),
            await Assert.ThrowsAsync<SefProblemException>(() =>
                ClientOver(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("{\"code\":\"Validation\",\"message\":\"bad\"}", Encoding.UTF8, "application/json"),
                }))).IssueCouponAsync(Sale(Guid.NewGuid()), CancellationToken.None)),
        };

        Assert.Equal(401, ((SefProblemException)failures[2]).Status);
        Assert.Equal((ProblemCodes.Validation, 409, "bad"), (((SefProblemException)failures[3]).Code, ((SefProblemException)failures[3]).Status, failures[3].Message));
        foreach (var failure in failures)
        {
            Assert.DoesNotContain(Token, failure.ToString());
            Assert.DoesNotContain("secret-token", failure.ToString());
        }
    }
}
