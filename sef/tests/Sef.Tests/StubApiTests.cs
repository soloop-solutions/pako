using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Sef.Contracts;

namespace Sef.Tests;

public class StubApiTests
{
    private static string Load(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public async Task PostCoupons_WithoutTenant_Returns401Problem()
    {
        await using var api = await SefApi.CreateAsync();
        var request = JsonSerializer.Deserialize<IssueCouponRequest>(Load("issue-sale-request.json"), JsonSerializerOptions.Web);

        var response = await api.AnonymousClient().PostAsJsonAsync("/v1/coupons", request, JsonSerializerOptions.Web);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(ProblemCodes.Unauthorized, (await response.Content.ReadFromJsonAsync<ProblemResponse>(JsonSerializerOptions.Web))!.Code);
    }

    [Theory]
    [InlineData("POST", "/v1/coupons/11111111-1111-1111-1111-111111111111/retry")]
    [InlineData("POST", "/v1/registers")]
    [InlineData("POST", "/v1/registers/11111111-1111-1111-1111-111111111111/verify")]
    [InlineData("POST", "/v1/registers/11111111-1111-1111-1111-111111111111/onboard")]
    [InlineData("PUT", "/v1/registers/11111111-1111-1111-1111-111111111111/certificate")]
    public async Task NotYetBuiltRoutes_Return501Problem(string method, string path)
    {
        await using var api = await SefApi.CreateAsync();

        var response = await api.ClientFor(Guid.NewGuid()).SendAsync(Message(method, path));

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.NotNull(await response.Content.ReadFromJsonAsync<ProblemResponse>(JsonSerializerOptions.Web));
    }

    [Theory]
    [InlineData("POST", "/v1/coupons/11111111-1111-1111-1111-111111111111/retry")]
    [InlineData("POST", "/v1/registers")]
    [InlineData("POST", "/v1/registers/11111111-1111-1111-1111-111111111111/verify")]
    [InlineData("POST", "/v1/registers/11111111-1111-1111-1111-111111111111/onboard")]
    [InlineData("PUT", "/v1/registers/11111111-1111-1111-1111-111111111111/certificate")]
    public async Task NotYetBuiltRoutes_WithoutTenant_Return401Problem(string method, string path)
    {
        await using var api = await SefApi.CreateAsync();

        var response = await api.AnonymousClient().SendAsync(Message(method, path));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(ProblemCodes.Unauthorized, (await response.Content.ReadFromJsonAsync<ProblemResponse>(JsonSerializerOptions.Web))!.Code);
    }

    private static HttpRequestMessage Message(string method, string path)
    {
        var body = path.EndsWith("/registers") ? "{\"branch\":1,\"pos\":1,\"businessId\":811234567,\"fiscalizationNo\":\"811234567\",\"storeLocation\":\"Prishtine\"}" : path.EndsWith("/certificate") ? "{\"certificatePem\":\"x\"}" : "{}";
        return new HttpRequestMessage(new HttpMethod(method), path) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }
}
