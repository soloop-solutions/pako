using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Pako.Fiscal.Xk;
using Pako.Fiscal.Xk.Atk;
using Pako.Fiscal.Xk.Issuing;

namespace Pako.Tests;

public class CouponIssuerTests
{
    private static readonly FiscalIssuer Issuer = new(811234567, 1, 1, 77, "Prishtinë");
    private static readonly DateTimeOffset At = new(2026, 12, 7, 10, 30, 0, TimeSpan.Zero);
    private static readonly Guid CompanyId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid RegisterId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private sealed class FakeNumbering(ulong couponId, int dailyNumber) : IFiscalNumbering
    {
        public List<(Guid CompanyId, Guid RegisterId, int Branch, int Pos, DateTimeOffset Time)> Calls { get; } = [];

        public Task<(ulong CouponId, int DailyNumber)> ReserveNextAsync(Guid companyId, Guid registerId, int branch, int pos,
            DateTimeOffset time, CancellationToken ct)
        {
            Calls.Add((companyId, registerId, branch, pos, time));
            return Task.FromResult((couponId, dailyNumber));
        }
    }

    private static IssueRequest Sale(IReadOnlyList<FiscalCouponLine>? lines = null) => new(
        CompanyId, RegisterId, 3, 4, Issuer, FiscalCouponType.Sale, At, "operator-1",
        lines ?? [new FiscalCouponLine("Kafe", "cope", 2m, 1.50m, 3.00m, "E")],
        [new FiscalCouponPayment(FiscalPaymentType.Cash, 3.00m)]);

    [Fact]
    public async Task Issue_ReservesNumbers_BuildsAndSigns_AndTheSignatureVerifies()
    {
        using var key = FiscalPki.GenerateKey();
        var numbering = new FakeNumbering(100001, 7);

        var issued = await new CouponIssuer(numbering, SignatureEncoding.Der).IssueAsync(Sale(), key, CancellationToken.None);

        Assert.Single(numbering.Calls);
        Assert.Equal(100001UL, issued.CouponId);
        Assert.Equal(7, issued.DailyNumber);
        Assert.Equal(At, issued.IssuedAt);
        Assert.True(CouponVerifier.Verify(key, issued.Details, issued.Signature, SignatureEncoding.Der));
        var pos = PosCoupon.Parser.ParseFrom(Convert.FromBase64String(issued.Details));
        Assert.Equal(100001UL, pos.CouponId);
        Assert.Equal(issued.VerificationNo, pos.VerificationNo);
        var citizen = CouponVerifier.ReadQrCode(key, issued.QrCode, SignatureEncoding.Der);
        Assert.NotNull(citizen);
        Assert.Equal(100001UL, citizen.CouponId);
        Assert.Equal(issued.VerificationNo, citizen.VerificationNo);
    }

    [Fact]
    public async Task Issue_VerificationNo_Is16HexCharacters_AndDiffersPerCall()
    {
        using var key = FiscalPki.GenerateKey();
        var issuer = new CouponIssuer(new FakeNumbering(100001, 1), SignatureEncoding.Der);

        var first = await issuer.IssueAsync(Sale(), key, CancellationToken.None);
        var second = await issuer.IssueAsync(Sale(), key, CancellationToken.None);

        Assert.Matches("^[0-9A-F]{16}$", first.VerificationNo);
        Assert.Matches("^[0-9A-F]{16}$", second.VerificationNo);
        Assert.NotEqual(first.VerificationNo, second.VerificationNo);
    }

    [Fact]
    public async Task Issue_PassesCompanyRegisterBranchPosAndTimeToTheNumberingPort()
    {
        using var key = FiscalPki.GenerateKey();
        var numbering = new FakeNumbering(100001, 1);

        await new CouponIssuer(numbering, SignatureEncoding.Der).IssueAsync(Sale(), key, CancellationToken.None);

        Assert.Equal((CompanyId, RegisterId, 3, 4, At), Assert.Single(numbering.Calls));
    }

    [Fact]
    public async Task Issue_BuildFailure_ThrowsFiscalCouponException_AndDoesNotSign()
    {
        using var key = FiscalPki.GenerateKey();
        var numbering = new FakeNumbering(100001, 1);
        IssuedCoupon? issued = null;

        await Assert.ThrowsAsync<FiscalCouponException>(async () =>
            issued = await new CouponIssuer(numbering, SignatureEncoding.Der).IssueAsync(Sale(lines: []), key, CancellationToken.None));

        Assert.Single(numbering.Calls);
        Assert.Null(issued);
    }

    [Fact]
    public async Task Issue_MatchesTheGoldenCoupon_ForTheSameRequest()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var golden = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Golden", "sale.json")))!;

        var issued = await new CouponIssuer(new FakeNumbering(100001, 1), SignatureEncoding.Der).IssueAsync(Sale(), key, CancellationToken.None);

        var pos = PosCoupon.Parser.ParseFrom(Convert.FromBase64String(issued.Details));
        pos.VerificationNo = golden["posJson"]!["VerificationNo"]!.GetValue<string>();
        Assert.Equal(golden["posJson"]!.ToJsonString(), JsonNode.Parse(JsonFormatter.Default.Format(pos))!.ToJsonString());
        Assert.Equal(golden["pos"]!.GetValue<string>(), Convert.ToBase64String(pos.ToByteArray()));
    }
}
