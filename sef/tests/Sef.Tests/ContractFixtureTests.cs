using System.Text.Json;
using System.Text.Json.Nodes;
using Sef.Contracts;

namespace Sef.Tests;

public class ContractFixtureTests
{
    private static string Load(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static void RoundTrips<T>(string name)
    {
        var json = Load(name);
        var value = JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web);
        Assert.NotNull(value);
        var again = JsonSerializer.Serialize(value, JsonSerializerOptions.Web);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(again)), name + " does not round-trip: " + again);
    }

    [Theory]
    [InlineData("coupon-sale-response.json")]
    [InlineData("coupon-cancel-response.json")]
    [InlineData("coupon-return-response.json")]
    [InlineData("coupon-rejected-response.json")]
    public void CouponFixtures_RoundTrip(string name) => RoundTrips<CouponResponse>(name);

    [Fact]
    public void IssueRequestFixture_RoundTrips() => RoundTrips<IssueCouponRequest>("issue-sale-request.json");

    [Fact]
    public void OutboxStatusFixture_RoundTrips() => RoundTrips<OutboxStatusResponse>("outbox-status-response.json");

    [Fact]
    public void LocalTenantRequestFixture_RoundTrips() => RoundTrips<LocalTenantRequest>("local-tenant-request.json");

    [Fact]
    public void RegisterFixture_RoundTrips() => RoundTrips<RegisterResponse>("register-response.json");

    [Fact]
    public void VerifyRegisterFixture_RoundTrips() => RoundTrips<VerifyRegisterResponse>("register-verify-response.json");

    [Fact]
    public void OnboardRegisterFixture_RoundTrips() => RoundTrips<OnboardRegisterRequest>("register-onboard-request.json");

    [Theory]
    [InlineData("problem-key-unavailable.json", ProblemCodes.KeyUnavailable)]
    [InlineData("problem-duplicate-key.json", ProblemCodes.DuplicateKeyDifferentPayload)]
    [InlineData("problem-register-not-ready.json", ProblemCodes.RegisterNotReady)]
    [InlineData("problem-register-exists.json", ProblemCodes.RegisterExists)]
    public void ProblemFixtures_RoundTrip(string name, string code)
    {
        RoundTrips<ProblemResponse>(name);
        Assert.Equal(code, JsonSerializer.Deserialize<ProblemResponse>(Load(name), JsonSerializerOptions.Web)!.Code);
    }

    [Fact]
    public void RejectedFixture_CarriesAtkDetails()
    {
        var c = JsonSerializer.Deserialize<CouponResponse>(Load("coupon-rejected-response.json"), JsonSerializerOptions.Web)!;
        Assert.Equal(CouponState.Rejected, c.State);
        Assert.NotNull(c.AtkTransactionNo);
        Assert.NotNull(c.AtkError);
    }
}
