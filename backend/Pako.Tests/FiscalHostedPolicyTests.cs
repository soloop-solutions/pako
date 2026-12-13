using Microsoft.AspNetCore.Mvc;
using Pako.Api.Contracts;
using Pako.Api.Services.Fiscal;
using Pako.Api.Services.Sef;
using Pako.Domain.Pos;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Atk;

namespace Pako.Tests;

public partial class PosTests
{
    private static readonly FiscalHostedPolicy HostedDisabled = new() { SigningDisabled = true };

    private static AtkFiscalClient OfflineAtkClient() => new(new HttpClient(new OfflineAtk()) { BaseAddress = AtkFiscalClient.BaseUrl(AtkEnvironment.Test) });

    [Fact]
    public void HostedProduction_WithoutHostedSigning_BootsWithTestAtkUrlAndNoFiscalKey()
    {
        var config = Cfg(("ATK_BASE_URL", AtkOptions.DefaultTestUrl));
        var strict = FiscalHostedPolicy.StrictRequired(config, production: true, desktop: false);

        var options = AtkOptions.From(config, strict);
        var keys = FiscalKeyProtector.From(config, allowDevFallback: false);

        Assert.False(strict);
        Assert.False(options.Strict);
        Assert.False(keys.HasKey);
        Assert.True(FiscalHostedPolicy.From(config, true, false, new SefModeOptions()).SigningDisabled);
    }

    [Fact]
    public void HostedProduction_WithHostedSigning_StillEnforcesTheStrictChecks()
    {
        var config = Cfg(("Fiscal:HostedSigning", "true"), ("ATK_BASE_URL", AtkOptions.DefaultTestUrl));
        var strict = FiscalHostedPolicy.StrictRequired(config, production: true, desktop: false);

        Assert.True(strict);
        var ex = Assert.Throws<InvalidOperationException>(() => AtkOptions.From(config, strict));
        Assert.Contains("ATK_APPLICATION_ID", ex.Message);
        Assert.Contains("test environment", ex.Message);
        Assert.False(FiscalHostedPolicy.From(config, true, false, new SefModeOptions()).SigningDisabled);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Policy_IsOffInDevelopmentAndOnDesktop(bool production, bool desktop)
    {
        Assert.False(FiscalHostedPolicy.From(Cfg(), production, desktop, new SefModeOptions()).SigningDisabled);
    }

    [Fact]
    public void Policy_IsOffWhenTheSefSignsTheCoupons()
    {
        Assert.False(FiscalHostedPolicy.From(Cfg(), true, false, new SefModeOptions { Mode = SefMode.Remote }).SigningDisabled);
    }

    [Fact]
    public async Task HostedSigningDisabled_RefusesVerifyOnboardCertificateAndRetry()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var atk = OfflineAtkClient();
        var expected = Msg("FiscalHostedSigningDisabled");

        var verify = await Pos(c).AtkVerify(c.Id, register.Id, atk, new AtkOptions(), hostedPolicy: HostedDisabled);
        var onboard = await Pos(c).AtkOnboard(c.Id, register.Id, new AtkOnboardRequest("123456", "Market Co"), atk, new AtkOptions(), Keys, hostedPolicy: HostedDisabled);
        var certificate = await Pos(c).SaveCertificate(c.Id, register.Id, new SaveRegisterCertificateRequest("pem"), new AtkOptions(), Keys, hostedPolicy: HostedDisabled);
        var retry = await Pos(c).AtkRetry(c.Id, Guid.NewGuid(), HostedDisabled);

        foreach (var result in new[] { verify.Result, onboard.Result, certificate.Result, retry.Result })
        {
            Assert.Equal(expected, Assert.IsType<BadRequestObjectResult>(result).Value);
        }
        Assert.NotEqual(expected, Msg("PosNuiMissing"));
    }

    [Fact]
    public async Task HostedSigningDisabled_RefusesToIssueASefCoupon()
    {
        var c = await SeedAsync();
        var (_, register) = await SetupAsync(c, FiscalMode.Sef);
        var l = new NullStringLocalizer<Pako.Api.ErrorMessages>();
        var service = new Pako.Api.Services.PosService(c.Db, new Pako.Api.Services.StockService(c.Db, l), l, OfflineAtkClient(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Pako.Api.Services.PosService>.Instance, new AtkOptions { ApplicationId = 77 }, Keys,
            new InProcessSefGateway(new Sef.Fiscal.Xk.Issuing.CouponIssuer(new EfFiscalNumbering(c.Db), SignatureEncoding.Der)), new FixedClock(TillNow), HostedDisabled);
        var session = await OpenAsync(c, register.Id);
        var request = Sale(c, session.Id, 1m, new List<PosPaymentRequest> { new(c.Cash, 236m) });

        var controller = new Pako.Api.Controllers.PosController(c.Db, service, new Pako.Api.Services.PriceListService(c.Db, new Pako.Api.Services.StockService(c.Db, l), new Pako.Api.Services.NumberSeriesService(c.Db), l),
            l, Pako.Api.Authorization.CompanyAccessContext.Unrestricted(), new Pako.Api.Services.PosOperatorService(c.Db, Protection, l));

        var result = await As(controller, c.UserId).SubmitOrder(c.Id, request);

        Assert.Equal(Msg("FiscalHostedSigningDisabled"), Assert.IsType<BadRequestObjectResult>(result.Result).Value);
    }
}
