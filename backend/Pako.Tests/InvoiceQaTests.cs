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

public class InvoiceQaTests : QaFixture
{
    [Fact]
    public async Task Invoice_UnitPriceRoundedHalfUpAndEchoMatchesGet_R34()
    {
        var s = await SeedAsync();
        var invoices = Invoices(s.Db);
        var created = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>((await invoices.Create(s.CompanyId,
            InvoiceRequest(s.PartnerId, new DateOnly(2026, 8, 26), null, 10.335m))).Result).Value);

        Assert.Equal(10.34m, created.Lines[0].UnitPrice);
        var fetched = Assert.IsType<InvoiceResponse>(Assert.IsType<OkObjectResult>((await invoices.Get(s.CompanyId, created.Id)).Result).Value);
        Assert.Equal(created.Lines[0].UnitPrice, fetched.Lines[0].UnitPrice);
        Assert.Equal(31.02m, fetched.Totals!.GrossAmount);
    }

    [Fact]
    public void Prices_RoundHalfUpToTwoDecimals_R34()
    {
        Assert.Equal(0.13m, new Item { DefaultUnitPrice = 0.125m }.DefaultUnitPrice);
        Assert.Equal(10.33m, new InvoiceLine { UnitPrice = 10.333m }.UnitPrice);
        Assert.Equal(10.34m, new Pako.Domain.Bills.BillLine { UnitPrice = 10.335m }.UnitPrice);
        Assert.Equal(0.0125m, new Pako.Domain.Inventory.PriceListPrice { Price = 0.0125m }.Price);
        Assert.Equal(12.5m, Math.Round(1000m * new Pako.Domain.Inventory.PriceListPrice { Price = 0.0125m }.Price, 2, MidpointRounding.AwayFromZero));
        Assert.Equal(1.01m, new JournalEntryLine { Debit = 1.005m }.Debit);
        Assert.Null(new Item { DefaultUnitPrice = null }.DefaultUnitPrice);
    }

    [Fact]
    public async Task Invoice_DueDateBeforeIssueDate_Rejected_R35()
    {
        var s = await SeedAsync();
        var result = await Invoices(s.Db).Create(s.CompanyId, InvoiceRequest(s.PartnerId, new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 10)));
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Invoice_DefaultIssueDate_Rejected_R35()
    {
        var s = await SeedAsync();
        var result = await Invoices(s.Db).Create(s.CompanyId, InvoiceRequest(s.PartnerId, default, null));
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Invoice_DueDateBeforeIssueDateOnUpdate_Rejected_R35()
    {
        var s = await SeedAsync();
        var invoices = Invoices(s.Db);
        var created = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>((await invoices.Create(s.CompanyId,
            InvoiceRequest(s.PartnerId, new DateOnly(2026, 11, 20), null))).Result).Value);
        var result = await invoices.Update(s.CompanyId, created.Id, new UpdateInvoiceRequest(s.PartnerId, new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 1),
            new List<CreateInvoiceLineRequest> { new("Consulting", 1m, 5m, null, null) }, DocumentType.Invoice, null, null));
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Invoice_StaleRowVersion_RaisesConcurrencyConflict_R36()
    {
        var s = await SeedAsync();
        var invoices = Invoices(s.Db);
        var created = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>((await invoices.Create(s.CompanyId,
            InvoiceRequest(s.PartnerId, new DateOnly(2026, 11, 20), null))).Result).Value);
        UpdateInvoiceRequest Save(uint? version, decimal price) => new(s.PartnerId, new DateOnly(2026, 11, 20), null,
            new List<CreateInvoiceLineRequest> { new("Consulting", 1m, price, null, null) }, DocumentType.Invoice, null, null, RowVersion: version);

        await invoices.Update(s.CompanyId, created.Id, Save(created.RowVersion, 7m));
        s.Db.ChangeTracker.Clear();

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => invoices.Update(s.CompanyId, created.Id, Save(created.RowVersion, 9m)));
    }


    [Fact]
    public async Task GetInvoice_ReturnsLinesInSubmissionOrder()
    {
        var seed = await SeedAsync();
        var lines = Enumerable.Range(1, 25).Select(i => new CreateInvoiceLineRequest($"Line {i:00}", 1, 10m + i, null, null)).ToList();
        var created = (InvoiceResponse)((ObjectResult)(await Invoices(seed.Db).Create(seed.CompanyId,
            new CreateInvoiceRequest(seed.PartnerId, new DateOnly(2026, 9, 1), new DateOnly(2026, 10, 1), lines))).Result!).Value!;

        var read = (InvoiceResponse)((OkObjectResult)(await Invoices(seed.Db).Get(seed.CompanyId, created.Id)).Result!).Value!;

        Assert.Equal(lines.Select(l => l.Description), read.Lines.Select(l => l.Description));
    }
}
