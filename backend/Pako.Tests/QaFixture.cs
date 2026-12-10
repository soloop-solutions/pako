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

public abstract class QaFixture : IAsyncLifetime
{
    protected static readonly Guid UserId = Guid.NewGuid();
    protected static readonly Microsoft.Extensions.Localization.IStringLocalizer<ErrorMessages> L = new NullStringLocalizer<ErrorMessages>();
    protected readonly List<PakoDbContext> _dbs = new();
    protected readonly ActionTokenService _tokens = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var db in _dbs) await PostgresTestDatabase.ReturnAsync(db);
    }

    protected static T WithUser<T>(T controller) where T : ControllerBase
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, UserId.ToString()) }, "TestAuth"));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } };
        return controller;
    }

    protected sealed record Seed(PakoDbContext Db, Guid CompanyId, Guid PartnerId, Guid VendorId, Guid CashId, Guid ReceivableId, Guid RevenueId,
        Guid ExpenseId, Guid AssetId, Guid JournalId, Guid EquityId);

    protected async Task<Seed> SeedAsync()
    {
        var db = await PostgresTestDatabase.CreateAsync();
        _dbs.Add(db);
        var company = new Company { Id = Guid.NewGuid(), Name = "Qa Co", IsVatRegistered = false };
        var partnerId = Guid.NewGuid();
        var vendorId = Guid.NewGuid();
        var cash = new Account { Id = Guid.NewGuid(), CompanyId = company.Id, Code = "1000", Name = "Cash", AccountType = AccountType.Cash, AccountSubType = AccountSubType.Cash, IsPostable = true };
        var receivable = new Account { Id = Guid.NewGuid(), CompanyId = company.Id, Code = "1200", Name = "AR", AccountType = AccountType.Receivable, AccountSubType = AccountSubType.Receivable };
        var revenue = new Account { Id = Guid.NewGuid(), CompanyId = company.Id, Code = "4000", Name = "Revenue", AccountType = AccountType.Income, IsPostable = true };
        var expense = new Account { Id = Guid.NewGuid(), CompanyId = company.Id, Code = "6000", Name = "Expense", AccountType = AccountType.Expense, IsPostable = true };
        var asset = new Account { Id = Guid.NewGuid(), CompanyId = company.Id, Code = "3000", Name = "Stock", AccountType = AccountType.CurrentAsset, IsPostable = true };
        var equity = new Account { Id = Guid.NewGuid(), CompanyId = company.Id, Code = "5000", Name = "Capital", AccountType = AccountType.Equity, IsPostable = true };
        var journal = new Journal { Id = Guid.NewGuid(), CompanyId = company.Id, Type = JournalType.General, Code = "GEN", Name = "General", SequencePrefix = "GEN", SequenceNextNumber = 1, SequencePadding = 4 };
        db.Companies.Add(company);
        db.Partners.Add(new Partner { Id = partnerId, CompanyId = company.Id, Name = "Acme", IsCustomer = true });
        db.Partners.Add(new Partner { Id = vendorId, CompanyId = company.Id, Name = "Supplier", IsVendor = true });
        db.Accounts.AddRange(cash, receivable, revenue, expense, asset, equity);
        db.Journals.AddRange(journal,
            new Journal { Id = Guid.NewGuid(), CompanyId = company.Id, Type = JournalType.Sale, Code = "SAL", Name = "Sales", SequencePrefix = "SAL", SequenceNextNumber = 1, SequencePadding = 4 },
            new Journal { Id = Guid.NewGuid(), CompanyId = company.Id, Type = JournalType.Cash, Code = "CSH", Name = "Cash", SequencePrefix = "CSH", SequenceNextNumber = 1, SequencePadding = 4 });
        db.CompanyAccountDefaults.Add(new CompanyAccountDefaults
        {
            Id = Guid.NewGuid(), CompanyId = company.Id, ReceivableAccountId = receivable.Id, PayableAccountId = Guid.NewGuid(),
            RevenueAccountId = revenue.Id, ExpenseAccountId = expense.Id, CustomerDepositsAccountId = Guid.NewGuid()
        });
        await db.SaveChangesAsync();
        return new Seed(db, company.Id, partnerId, vendorId, cash.Id, receivable.Id, revenue.Id, expense.Id, asset.Id, journal.Id, equity.Id);
    }

    protected static InvoicesController Invoices(PakoDbContext db) =>
        WithUser(new InvoicesController(db, new TaxComputationService(), new DocumentNumberService(), new NumberSeriesService(db), L, CompanyAccessContext.Unrestricted()));

    protected static JournalEntriesController Entries(PakoDbContext db) =>
        WithUser(new JournalEntriesController(db, new NumberSeriesService(db), L, new ExportLabels(L)));

    protected static ItemsController Items(PakoDbContext db) => new(db, new NumberSeriesService(db), L);

    protected static PartnersController Partners(PakoDbContext db) => new(db, L, CompanyAccessContext.Unrestricted());

    protected static CreateInvoiceRequest InvoiceRequest(Guid partnerId, DateOnly issue, DateOnly? due, decimal unitPrice = 10m) =>
        new(partnerId, issue, due, new List<CreateInvoiceLineRequest> { new("Consulting", 3m, unitPrice, null, null) });
}
