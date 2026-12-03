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

public class BillQaTests : QaFixture
{
    [Fact]
    public async Task GetBill_ReturnsLinesInSubmissionOrder()
    {
        var seed = await SeedAsync();
        var ctrl = WithUser(new BillsController(seed.Db, new TaxComputationService(), L, CompanyAccessContext.Unrestricted()));
        var lines = Enumerable.Range(1, 25).Select(i => new CreateBillLineRequest($"Line {i:00}", 1, 10m + i, null, null)).ToList();
        var created = (BillResponse)((ObjectResult)(await ctrl.Create(seed.CompanyId,
            new CreateBillRequest(seed.VendorId, "V-1", new DateOnly(2026, 9, 1), new DateOnly(2026, 10, 1), lines))).Result!).Value!;

        var read = (BillResponse)((OkObjectResult)(await ctrl.Get(seed.CompanyId, created.Id)).Result!).Value!;

        Assert.Equal(lines.Select(l => l.Description), read.Lines.Select(l => l.Description));
    }
}
