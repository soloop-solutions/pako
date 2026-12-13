using Google.Protobuf;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pako.Api;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Services.Fiscal;
using Pako.Api.Services.Sef;
using Pako.Domain.Pos;
using Pako.Infrastructure;
using Sef.Fiscal.Xk.Atk;

namespace Pako.Tests;

public partial class PosTests
{
    private static IServiceScopeFactory ShadowScopes(Co c, HttpMessageHandler fake)
    {
        var services = new ServiceCollection();
        services.AddDbContext<PakoDbContext>(o => o.UseNpgsql(c.Db.Database.GetConnectionString()));
        services.AddSingleton<IFiscalKeyProtector>(Keys);
        services.AddScoped<SefCredentialStore>();
        services.AddSingleton<IHttpClientFactory>(new SefHttp(fake));
        services.AddScoped<SefClientFactory>();
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static ShadowSefGateway Shadow(Co c, HttpMessageHandler fake, ILogger<ShadowSefGateway>? logger = null, bool credential = true)
    {
        if (credential && !c.Db.SefCredentials.AsNoTracking().Any(x => x.CompanyId == c.Id)) StoreCredential(c, c.Id, NewSefToken());
        return new ShadowSefGateway(InProcess(c), ShadowScopes(c, fake), logger ?? NullLogger<ShadowSefGateway>.Instance);
    }

    private static async Task<SefShadowResult> SingleShadowResultAsync(Co c) => await c.Db.SefShadowResults.AsNoTracking().SingleAsync();

    [Fact]
    public async Task Shadow_Match_WritesMatchedRow()
    {
        var (c, _, session) = await SignedRegisterAsync();
        var gateway = Shadow(c, new FakeSef());

        await PosWith(c, gateway, Keys).SubmitOrder(c.Id, OneLaptop(c, session.Id));
        await gateway.LastShadow;

        var order = await c.Db.PosOrders.AsNoTracking().SingleAsync();
        var row = await SingleShadowResultAsync(c);
        Assert.Equal((c.Id, order.Id, SefShadowOutcome.Matched, (string?)null), (row.CompanyId, row.OrderId, row.Outcome, row.Fields));
        Assert.Equal(DateTimeKind.Utc, row.At.Kind);
    }

    [Fact]
    public async Task Shadow_Mismatch_WritesFieldNamesOnly()
    {
        var (c, _, session) = await SignedRegisterAsync();
        var fake = new FakeSef { Details = Convert.ToBase64String(new PosCoupon { Total = 1 }.ToByteArray()) };
        var gateway = Shadow(c, fake);

        await PosWith(c, gateway, Keys).SubmitOrder(c.Id, OneLaptop(c, session.Id));
        await gateway.LastShadow;

        var row = await SingleShadowResultAsync(c);
        Assert.Equal(SefShadowOutcome.Mismatch, row.Outcome);
        var fields = row.Fields!.Split(',');
        Assert.Contains("Items", fields);
        Assert.Contains("Total", fields);
        Assert.All(fields, f => Assert.Contains(f, new[] { "Items", "Payments", "Total", "TaxGroups", "TotalTax", "TotalNoTax", "TotalDiscount" }));
        var doc = await c.Db.FiscalDocuments.AsNoTracking().SingleAsync();
        foreach (var secret in new[] { doc.Signature, doc.PosCouponDetails, doc.QrCode, fake.Details!, "c2lnbmF0dXJl" })
        {
            Assert.DoesNotContain(secret, row.Fields);
        }
    }

    [Fact]
    public async Task Shadow_SefDown_WritesFailed_SaleStillSaved()
    {
        var (c, _, session) = await SignedRegisterAsync();
        var gateway = Shadow(c, new FakeSef { Down = true });

        var result = await PosWith(c, gateway, Keys).SubmitOrder(c.Id, OneLaptop(c, session.Id));
        await gateway.LastShadow;

        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
        Assert.Single(await c.Db.PosOrders.AsNoTracking().ToListAsync());
        Assert.Equal(AtkStatus.Pending, (await c.Db.FiscalDocuments.AsNoTracking().SingleAsync()).AtkStatus);
        Assert.Equal(SefShadowOutcome.Failed, (await SingleShadowResultAsync(c)).Outcome);
    }

    [Fact]
    public async Task Shadow_MissingCredential_SaleStillSucceeds()
    {
        var (c, _, session) = await SignedRegisterAsync();
        var fake = new FakeSef();
        var logger = new ListLogger<ShadowSefGateway>();
        var gateway = Shadow(c, fake, logger, credential: false);

        var result = await PosWith(c, gateway, Keys).SubmitOrder(c.Id, OneLaptop(c, session.Id));
        await gateway.LastShadow;

        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
        Assert.Empty(fake.Paths);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("SefShadowSkipped"));
        var row = await SingleShadowResultAsync(c);
        Assert.Equal((SefShadowOutcome.Failed, nameof(SefCredentialMissingException)), (row.Outcome, row.Fields));
    }

    [Fact]
    public async Task Shadow_CompareThrows_SaleStillSucceeds()
    {
        var (c, _, session) = await SignedRegisterAsync();
        var logger = new ListLogger<ShadowSefGateway>();
        var gateway = Shadow(c, new FakeSef { Details = "not base64 !" }, logger);

        var result = await PosWith(c, gateway, Keys).SubmitOrder(c.Id, OneLaptop(c, session.Id));
        await gateway.LastShadow;

        Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("SefShadowFailed"));
        var row = await SingleShadowResultAsync(c);
        Assert.Equal((SefShadowOutcome.Failed, nameof(FormatException)), (row.Outcome, row.Fields));
    }

    [Fact]
    public async Task Shadow_RecordFails_SaleStillSucceeds()
    {
        var (c, _, session) = await SignedRegisterAsync();
        await c.Db.Database.ExecuteSqlRawAsync("ALTER TABLE sef_shadow_results RENAME TO sef_shadow_results_hidden");
        try
        {
            var logger = new ListLogger<ShadowSefGateway>();
            var gateway = Shadow(c, new FakeSef(), logger);

            var result = await PosWith(c, gateway, Keys).SubmitOrder(c.Id, OneLaptop(c, session.Id));
            await gateway.LastShadow;

            Assert.Equal(201, Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode);
            Assert.Single(await c.Db.PosOrders.AsNoTracking().ToListAsync());
            Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("SefShadowNotRecorded"));
        }
        finally
        {
            await c.Db.Database.ExecuteSqlRawAsync("ALTER TABLE sef_shadow_results_hidden RENAME TO sef_shadow_results");
        }
    }

    private static void AddShadowResult(Co c, Guid companyId, string outcome, DateTime at) =>
        c.Db.SefShadowResults.Add(new SefShadowResult { Id = Guid.NewGuid(), CompanyId = companyId, OrderId = Guid.NewGuid(), Outcome = outcome, At = at });

    [Fact]
    public async Task ShadowSummary_GroupsByKosovoDay()
    {
        var c = await SeedAsync();
        var other = await SecondCompanyAsync(c);
        var now = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);
        AddShadowResult(c, c.Id, SefShadowOutcome.Matched, new DateTime(2026, 12, 7, 23, 30, 0, DateTimeKind.Utc));
        AddShadowResult(c, c.Id, SefShadowOutcome.Mismatch, new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc));
        AddShadowResult(c, c.Id, SefShadowOutcome.Matched, new DateTime(2026, 12, 7, 22, 30, 0, DateTimeKind.Utc));
        AddShadowResult(c, c.Id, SefShadowOutcome.Failed, new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc));
        AddShadowResult(c, other, SefShadowOutcome.Failed, new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc));
        await c.Db.SaveChangesAsync();

        var days = await new SefShadowSummary(c.Db).DailyAsync(c.Id, 2, now, CancellationToken.None);

        Assert.Equal(
            [new SefShadowDay(new DateOnly(2026, 12, 7), 1, 0, 1), new SefShadowDay(new DateOnly(2026, 12, 8), 1, 1, 0)],
            days);
    }

    private static SefShadowController ShadowApi(Co c, DateTime now) =>
        As(new SefShadowController(new SefShadowSummary(c.Db), new NullStringLocalizer<ErrorMessages>(), new FixedClock(now)), c.UserId);

    [Fact]
    public async Task ShadowSummary_CountsByOutcome()
    {
        var c = await SeedAsync();
        var now = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);
        AddShadowResult(c, c.Id, SefShadowOutcome.Matched, now.AddHours(-1));
        AddShadowResult(c, c.Id, SefShadowOutcome.Matched, now.AddHours(-2));
        AddShadowResult(c, c.Id, SefShadowOutcome.Mismatch, now.AddDays(-1));
        AddShadowResult(c, c.Id, SefShadowOutcome.Failed, now.AddDays(-3));
        await c.Db.SaveChangesAsync();

        var days = Assert.IsType<List<SefShadowDayResponse>>(Assert.IsType<OkObjectResult>((await ShadowApi(c, now).Summary(c.Id)).Result).Value);

        Assert.Equal(7, days.Count);
        Assert.Equal(new SefShadowDayResponse(new DateOnly(2026, 12, 8), 2, 0, 0), days[^1]);
        Assert.Equal(new SefShadowDayResponse(new DateOnly(2026, 12, 7), 0, 1, 0), days[^2]);
        Assert.Equal(new SefShadowDayResponse(new DateOnly(2026, 12, 5), 0, 0, 1), days[^4]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(91)]
    public async Task ShadowSummary_DaysOutOfRange_400(int days)
    {
        var c = await SeedAsync();

        var result = await ShadowApi(c, TillNow).Summary(c.Id, days);

        Assert.Equal(Text("PosSefShadowSummaryDays"), Assert.IsType<BadRequestObjectResult>(result.Result).Value);
    }

    [Fact]
    public async Task ShadowSummary_WindowRespected()
    {
        var c = await SeedAsync();
        var now = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);
        AddShadowResult(c, c.Id, SefShadowOutcome.Matched, new DateTime(2026, 12, 1, 22, 59, 0, DateTimeKind.Utc));
        AddShadowResult(c, c.Id, SefShadowOutcome.Mismatch, new DateTime(2026, 12, 1, 23, 0, 0, DateTimeKind.Utc));
        AddShadowResult(c, c.Id, SefShadowOutcome.Failed, new DateTime(2026, 12, 8, 10, 0, 1, DateTimeKind.Utc));
        await c.Db.SaveChangesAsync();

        var days = await new SefShadowSummary(c.Db).DailyAsync(c.Id, 7, now, CancellationToken.None);

        Assert.Equal(7, days.Count);
        Assert.Equal((new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 8)), (days[0].Date, days[^1].Date));
        Assert.Equal((0, 1, 0), (days.Sum(d => d.Matched), days.Sum(d => d.Mismatch), days.Sum(d => d.Failed)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new SefShadowSummary(c.Db).DailyAsync(c.Id, 0, now, CancellationToken.None));
    }
}
