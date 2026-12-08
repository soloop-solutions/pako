using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Sef.Contracts;

namespace Sef.Tests;

public class StubApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public StubApiTests(WebApplicationFactory<Program> factory) => _factory = factory;

    private static string Load(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public async Task PostCoupons_Returns201AndTheSaleFixture()
    {
        var request = JsonSerializer.Deserialize<IssueCouponRequest>(Load("issue-sale-request.json"), JsonSerializerOptions.Web);
        var response = await _factory.CreateClient().PostAsJsonAsync("/v1/coupons", request, JsonSerializerOptions.Web);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Load("coupon-sale-response.json")), body));
    }

    [Fact]
    public async Task GetRegisters_ReturnsTheRegisterFixture()
    {
        var response = await _factory.CreateClient().GetAsync("/v1/registers");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray();
        Assert.Single(body);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Load("register-response.json")), body[0]));
    }
}
