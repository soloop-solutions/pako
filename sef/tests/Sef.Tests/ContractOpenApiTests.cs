using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Sef.Contracts;

namespace Sef.Tests;

public class ContractOpenApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public ContractOpenApiTests(WebApplicationFactory<Program> factory) => _factory = factory;

    [Fact]
    public async Task OpenApiDocument_BuildsAndParses()
    {
        var response = await _factory.CreateClient().GetAsync("/openapi/v1.json");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("paths").TryGetProperty("/v1/coupons", out _));
    }

    [Fact]
    public void ContractRecords_HaveNoNonNullableStructDefaults()
    {
        var offenders = new List<string>();
        foreach (var type in typeof(CouponResponse).Assembly.GetTypes().Where(t => t.IsPublic))
        {
            foreach (var ctor in type.GetConstructors())
            {
                foreach (var p in ctor.GetParameters())
                {
                    var t = p.ParameterType;
                    if (!p.HasDefaultValue || !t.IsValueType || Nullable.GetUnderlyingType(t) is not null) continue;
                    if (t.IsPrimitive || t.IsEnum || t == typeof(decimal)) continue;
                    offenders.Add($"{type.Name}.{p.Name} ({t.Name})");
                }
            }
        }

        Assert.True(offenders.Count == 0, string.Join(", ", offenders));
    }
}
