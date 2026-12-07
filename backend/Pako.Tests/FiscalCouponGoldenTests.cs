using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Pako.Fiscal.Xk;

namespace Pako.Tests;

internal static class GoldenFile
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static void Check(string name, JsonNode actual)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Golden", name);
        var text = actual.ToJsonString(Indented).ReplaceLineEndings("\n") + "\n";
        if (Environment.GetEnvironmentVariable("GOLDEN_UPDATE") == "1")
        {
            var source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Golden", name));
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            File.WriteAllText(source, text);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return;
        }
        Assert.True(File.Exists(path), $"Golden file {name} is missing; run with GOLDEN_UPDATE=1.");
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), text);
    }
}

public class FiscalCouponGoldenTests
{
    private static readonly FiscalIssuer Issuer = new(811234567, 1, 1, 77, "Prishtinë");
    private static readonly DateTimeOffset At = new(2026, 12, 7, 10, 30, 0, TimeSpan.Zero);

    private static FiscalCouponRequest Request(FiscalCouponType type, ulong couponId, ulong reference, IReadOnlyList<FiscalCouponLine> lines,
        IReadOnlyList<FiscalCouponPayment> payments, decimal discount = 0m) =>
        new(Issuer, couponId, type, At, "operator-1", "A1B2C3D4E5F60718", lines, payments, reference, discount);

    private static FiscalCouponLine Coffee => new("Kafe", "cope", 2m, 1.50m, 3.00m, "E");

    private static JsonObject Describe(BuiltCoupon built) => new()
    {
        ["pos"] = Convert.ToBase64String(built.Pos.ToByteArray()),
        ["citizen"] = Convert.ToBase64String(built.Citizen.ToByteArray()),
        ["posJson"] = JsonNode.Parse(JsonFormatter.Default.Format(built.Pos)),
        ["citizenJson"] = JsonNode.Parse(JsonFormatter.Default.Format(built.Citizen)),
        ["taxTotals"] = new JsonArray(built.TaxTotals
            .Select(t => (JsonNode)new JsonObject { ["letter"] = t.TaxLetter, ["net"] = t.Net, ["tax"] = t.Tax, ["gross"] = t.Gross }).ToArray()),
        ["total"] = built.Total,
        ["totalTax"] = built.TotalTax,
        ["totalNoTax"] = built.TotalNoTax,
    };

    [Fact]
    public void CouponBuilder_FixedRequests_MatchTheGoldenFiles()
    {
        var cash = new FiscalCouponPayment(FiscalPaymentType.Cash, 3.00m);
        var sale = Request(FiscalCouponType.Sale, 100001, 0, [Coffee], [cash]);
        var cancel = Request(FiscalCouponType.Cancel, 100002, 100001, [Coffee], [cash]);
        var ret = Request(FiscalCouponType.Return, 100003, 100001, [Coffee], [cash]);
        var mixed = Request(FiscalCouponType.Sale, 100004, 0,
        [
            new FiscalCouponLine("Buke", "cope", 3m, 1.08m, 3.24m, "D"),
            new FiscalCouponLine("Uje", "cope", 1m, 2.50m, 2.00m, "E"),
            new FiscalCouponLine("Cokollate", "cope", 2m, 5.90m, 11.80m, "E"),
        ],
        [new FiscalCouponPayment(FiscalPaymentType.Cash, 10.00m), new FiscalCouponPayment(FiscalPaymentType.CreditCard, 7.04m)],
        discount: 0.50m);

        GoldenFile.Check("sale.json", Describe(CouponBuilder.Build(sale)));
        GoldenFile.Check("cancel.json", Describe(CouponBuilder.Build(cancel)));
        GoldenFile.Check("return.json", Describe(CouponBuilder.Build(ret)));
        GoldenFile.Check("discount-mixed-tax.json", Describe(CouponBuilder.Build(mixed)));
    }
}
