using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Pako.Api;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Middleware;
using Pako.Api.Services;
using Pako.Domain.Companies;
using Pako.Domain.Invoicing;
using Pako.Domain.Ledger;
using Pako.Domain.Tax;
using Pako.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;

namespace Pako.Tests;

public class PosQaTests : QaFixture
{
    [Fact]
    public async Task PosOrdersAndSalesReport_RefuseExtremeDates_With400()
    {
        var seed = await SeedAsync();
        var pos = WithUser(new PosController(seed.Db, null!, null!, L, CompanyAccessContext.Unrestricted(), null!));
        var reports = WithUser(new PosReportsController(seed.Db, null!, null!, L));
        var min = DateOnly.MinValue;
        var max = DateOnly.MaxValue;

        Assert.IsType<BadRequestObjectResult>((await pos.Orders(seed.CompanyId, from: min)).Result);
        Assert.IsType<BadRequestObjectResult>((await pos.Orders(seed.CompanyId, to: max)).Result);
        Assert.IsType<BadRequestObjectResult>((await pos.OrderTotals(seed.CompanyId, from: min, to: max)).Result);
        Assert.IsType<BadRequestObjectResult>((await reports.Sales(seed.CompanyId, min, min.AddDays(1))).Result);
        Assert.IsType<BadRequestObjectResult>((await reports.Sales(seed.CompanyId, max.AddDays(-1), max)).Result);
        Assert.IsType<OkObjectResult>((await pos.Orders(seed.CompanyId, from: new DateOnly(2026, 1, 1), to: new DateOnly(2026, 12, 31))).Result);
    }
}
