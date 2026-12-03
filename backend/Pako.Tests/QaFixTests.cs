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

public class QaFixTests : IAsyncLifetime
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly NullStringLocalizer<ErrorMessages> L = new();
    private readonly List<PakoDbContext> _dbs = new();
    private readonly ActionTokenService _tokens = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var db in _dbs) await db.DisposeAsync();
    }

    private static T WithUser<T>(T controller) where T : ControllerBase
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, UserId.ToString()) }, "TestAuth"));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } };
        return controller;
    }

    private sealed record Seed(PakoDbContext Db, Guid CompanyId, Guid PartnerId, Guid VendorId, Guid CashId, Guid ReceivableId, Guid RevenueId,
        Guid ExpenseId, Guid AssetId, Guid JournalId, Guid EquityId);

    private async Task<Seed> SeedAsync()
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

    private static InvoicesController Invoices(PakoDbContext db) =>
        WithUser(new InvoicesController(db, new TaxComputationService(), new DocumentNumberService(), new NumberSeriesService(db), L, CompanyAccessContext.Unrestricted()));

    private static JournalEntriesController Entries(PakoDbContext db) =>
        WithUser(new JournalEntriesController(db, new NumberSeriesService(db), L, new ExportLabels(L)));

    private static ItemsController Items(PakoDbContext db) => new(db, new NumberSeriesService(db), L);

    private static PartnersController Partners(PakoDbContext db) => new(db, L, CompanyAccessContext.Unrestricted());

    private static CreateInvoiceRequest InvoiceRequest(Guid partnerId, DateOnly issue, DateOnly? due, decimal unitPrice = 10m) =>
        new(partnerId, issue, due, new List<CreateInvoiceLineRequest> { new("Consulting", 3m, unitPrice, null, null) });

    [Fact]
    public async Task Reverse_OriginalAndMirrorNetToZeroInTrialBalance_R16()
    {
        var s = await SeedAsync();
        var entries = Entries(s.Db);
        var created = Assert.IsType<JournalEntryResponse>(Assert.IsType<ObjectResult>((await entries.Create(s.CompanyId,
            new CreateJournalEntryRequest(s.JournalId, new DateOnly(2026, 8, 26), "Rent", new List<CreateJournalEntryLineRequest>
            {
                new(s.ExpenseId, null, 1234.56m, 0m, null),
                new(s.CashId, null, 0m, 1234.56m, null)
            }), _tokens, _tokens.GenerateToken(UserId, s.CompanyId, "create-journal-entry").Token)).Result).Value);
        await entries.Post(s.CompanyId, created.Id);
        await entries.Reverse(s.CompanyId, created.Id, new ReverseJournalEntryRequest(new DateOnly(2026, 8, 27)));

        var ledger = new LedgerController(s.Db, L, new ExportLabels(L));
        var lines = Assert.IsType<List<TrialBalanceLine>>(Assert.IsType<OkObjectResult>((await ledger.TrialBalance(s.CompanyId)).Result).Value);

        Assert.Equal(0m, lines.Single(l => l.AccountId == s.ExpenseId).Balance);
        Assert.Equal(0m, lines.Single(l => l.AccountId == s.CashId).Balance);
        Assert.Equal(1234.56m, lines.Single(l => l.AccountId == s.ExpenseId).Debit);
        Assert.Equal(JournalEntryState.Cancelled, (await s.Db.JournalEntries.AsNoTracking().FirstAsync(e => e.Id == created.Id)).State);
    }

    [Fact]
    public async Task Reverse_AggregatorIncludesReversedOriginal_R16()
    {
        var s = await SeedAsync();
        var entries = Entries(s.Db);
        var created = Assert.IsType<JournalEntryResponse>(Assert.IsType<ObjectResult>((await entries.Create(s.CompanyId,
            new CreateJournalEntryRequest(s.JournalId, new DateOnly(2026, 8, 26), "Rent", new List<CreateJournalEntryLineRequest>
            {
                new(s.ExpenseId, null, 50m, 0m, null),
                new(s.CashId, null, 0m, 50m, null)
            }), _tokens, _tokens.GenerateToken(UserId, s.CompanyId, "create-journal-entry").Token)).Result).Value);
        await entries.Post(s.CompanyId, created.Id);
        await entries.Reverse(s.CompanyId, created.Id, new ReverseJournalEntryRequest(new DateOnly(2026, 8, 27)));

        var posted = await s.Db.JournalEntryLines.AsNoTracking().Where(l => l.JournalEntry!.CompanyId == s.CompanyId && l.JournalEntry.State != JournalEntryState.Draft).ToListAsync();
        Assert.Equal(4, posted.Count);
        Assert.Equal(0m, posted.Sum(l => l.Debit - l.Credit));
    }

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
    public async Task Partner_NeitherCustomerNorVendor_Rejected_R37()
    {
        var s = await SeedAsync();
        var result = await Partners(s.Db).Create(s.CompanyId, new CreatePartnerRequest("Nobody", null, false, false));
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Partner_NameOf5000Characters_Is400NotException_R38()
    {
        var s = await SeedAsync();
        var result = await Partners(s.Db).Create(s.CompanyId, new CreatePartnerRequest(new string('x', 5000), null, true, false));
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task SaveChanges_StringLongerThanColumn_RaisesFieldTooLong_R38()
    {
        var s = await SeedAsync();
        s.Db.Partners.Add(new Partner { Id = Guid.NewGuid(), CompanyId = s.CompanyId, Name = new string('x', 300), IsCustomer = true });
        var ex = await Assert.ThrowsAsync<FieldTooLongException>(() => s.Db.SaveChangesAsync());
        Assert.Equal(256, ex.MaxLength);
    }

    [Fact]
    public async Task Partner_StaleRowVersion_RaisesConcurrencyConflict_R36()
    {
        var s = await SeedAsync();
        var partners = Partners(s.Db);
        var created = Assert.IsType<PartnerResponse>(Assert.IsType<ObjectResult>((await partners.Create(s.CompanyId,
            new CreatePartnerRequest("Versioned", null, true, false))).Result).Value);

        await partners.Update(s.CompanyId, created.Id, new UpdatePartnerRequest("Versioned A", null, true, false, RowVersion: created.RowVersion));
        s.Db.ChangeTracker.Clear();

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            partners.Update(s.CompanyId, created.Id, new UpdatePartnerRequest("Versioned B", null, true, false, RowVersion: created.RowVersion)));
    }

    [Fact]
    public async Task Partner_UpdateWithoutRowVersion_StillSaves_R36()
    {
        var s = await SeedAsync();
        var partners = Partners(s.Db);
        var created = Assert.IsType<PartnerResponse>(Assert.IsType<ObjectResult>((await partners.Create(s.CompanyId,
            new CreatePartnerRequest("Legacy client", null, true, false))).Result).Value);

        var result = await partners.Update(s.CompanyId, created.Id, new UpdatePartnerRequest("Legacy client 2", null, true, false));

        Assert.IsType<OkObjectResult>(result.Result);
    }

    private CreateItemRequest ItemRequest(Seed s, string name = "Widget", decimal? price = 5m, Guid? revenue = null, Guid? expense = null, Guid? inventory = null) =>
        new(name, "pcs", ItemType.Goods, null, revenue ?? s.RevenueId, expense ?? s.ExpenseId, inventory ?? s.AssetId, price);

    [Fact]
    public async Task Item_NegativeDefaultUnitPrice_Rejected_R39()
    {
        var s = await SeedAsync();
        Assert.IsType<BadRequestObjectResult>((await Items(s.Db).Create(s.CompanyId, ItemRequest(s, price: -5m))).Result);
    }

    [Fact]
    public async Task Item_RevenueAccountMustBeIncome_R40()
    {
        var s = await SeedAsync();
        Assert.IsType<BadRequestObjectResult>((await Items(s.Db).Create(s.CompanyId, ItemRequest(s, revenue: s.AssetId))).Result);
    }

    [Fact]
    public async Task Item_ExpenseAccountMustBeExpense_R40()
    {
        var s = await SeedAsync();
        Assert.IsType<BadRequestObjectResult>((await Items(s.Db).Create(s.CompanyId, ItemRequest(s, expense: s.RevenueId))).Result);
    }

    [Fact]
    public async Task Item_InventoryAccountMustBeAsset_R40()
    {
        var s = await SeedAsync();
        Assert.IsType<BadRequestObjectResult>((await Items(s.Db).Create(s.CompanyId, ItemRequest(s, inventory: s.EquityId))).Result);
    }

    [Fact]
    public async Task Item_NameOf5000Characters_Is400_R38()
    {
        var s = await SeedAsync();
        Assert.IsType<BadRequestObjectResult>((await Items(s.Db).Create(s.CompanyId, ItemRequest(s, name: new string('n', 5000)))).Result);
    }

    [Fact]
    public async Task Item_DeleteWithBarcode_Succeeds_R41()
    {
        var s = await SeedAsync();
        var items = Items(s.Db);
        var created = Assert.IsType<ItemResponse>(Assert.IsType<ObjectResult>((await items.Create(s.CompanyId, ItemRequest(s))).Result).Value);
        await items.AddBarcode(s.CompanyId, created.Id, new AddBarcodeRequest("5901234123457"));

        var result = await items.Delete(s.CompanyId, created.Id);

        Assert.IsType<NoContentResult>(result);
        Assert.False(await s.Db.Items.AnyAsync(i => i.Id == created.Id));
        Assert.False(await s.Db.ItemBarcodes.AnyAsync(b => b.ItemId == created.Id));
    }

    [Fact]
    public async Task Account_CodeNotMatchingClassAndGroup_Is400_R42()
    {
        var s = await SeedAsync();
        var controller = new AccountsController(s.Db, L);
        var request = new CreateAccountRequest("7000", "Mismatch", AccountType.Expense, AccountSubType.None, null, false, null, 6, 60,
            AccountStatement.IncomeStatement, NormalBalance.Debit, SubledgerType.None, false, true, null, CitDeductibility.Full, null, CompanyProfile.Core, null, null);

        Assert.IsType<BadRequestObjectResult>((await controller.Create(s.CompanyId, request)).Result);
    }

    [Fact]
    public async Task JournalEntry_DefaultDate_Rejected_R43()
    {
        var s = await SeedAsync();
        var result = await Entries(s.Db).Create(s.CompanyId, new CreateJournalEntryRequest(s.JournalId, default, "x", new List<CreateJournalEntryLineRequest>
        {
            new(s.ExpenseId, null, 1m, 0m, null), new(s.CashId, null, 0m, 1m, null)
        }), _tokens, _tokens.GenerateToken(UserId, s.CompanyId, "create-journal-entry").Token);
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task SaveChanges_LedgerEntryWithDefaultDate_RaisesDateOutOfRange_R43()
    {
        var s = await SeedAsync();
        s.Db.JournalEntries.Add(new JournalEntry { Id = Guid.NewGuid(), CompanyId = s.CompanyId, JournalId = s.JournalId, Date = default });
        await Assert.ThrowsAsync<DateOutOfRangeException>(() => s.Db.SaveChangesAsync());
    }

    [Fact]
    public async Task Payment_DefaultDate_Rejected_R43()
    {
        var s = await SeedAsync();
        var controller = WithUser(new PaymentsController(s.Db, L, CompanyAccessContext.Unrestricted(s.CompanyId)));
        var result = await controller.Create(s.CompanyId, new CreatePaymentRequest("Inbound", s.PartnerId, 10m, s.CashId, default));
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Theory]
    [InlineData(typeof(FieldTooLongException), 400)]
    [InlineData(typeof(DateOutOfRangeException), 400)]
    [InlineData(typeof(InvalidOperationException), 500)]
    public async Task ExceptionHandler_MapsClientErrorsTo4xx_R38(Type type, int expected)
    {
        var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance, new TestEnv(), L);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        Exception exception = type == typeof(FieldTooLongException) ? new FieldTooLongException("Name", 256)
            : type == typeof(DateOutOfRangeException) ? new DateOutOfRangeException("Date") : new InvalidOperationException("boom");

        await handler.TryHandleAsync(context, exception, CancellationToken.None);

        Assert.Equal(expected, context.Response.StatusCode);
    }

    private static PostgresException Pg(string sqlState) => new("x", "ERROR", "ERROR", sqlState);

    private async Task<(int Status, string? Code)> HandleAsync(Exception exception)
    {
        var handler = new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance, new TestEnv(), L);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await handler.TryHandleAsync(context, exception, CancellationToken.None);
        context.Response.Body.Position = 0;
        using var doc = await System.Text.Json.JsonDocument.ParseAsync(context.Response.Body);
        var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
        return (context.Response.StatusCode, code);
    }

    [Fact]
    public async Task ExceptionHandler_UniqueViolation_409WithDuplicateValueCode_R38()
    {
        var (status, code) = await HandleAsync(new DbUpdateException("x", Pg("23505")));
        Assert.Equal(409, status);
        Assert.Equal("DuplicateValue", code);
    }

    [Fact]
    public async Task ExceptionHandler_Concurrency_409WithConcurrencyConflictCode_R38()
    {
        var (status, code) = await HandleAsync(new DbUpdateConcurrencyException("x"));
        Assert.Equal(409, status);
        Assert.Equal("ConcurrencyConflict", code);
    }

    [Fact]
    public async Task ExceptionHandler_DeleteTimeForeignKey_409WithRecordInUseCode_R38()
    {
        var (status, code) = await HandleAsync(new DbUpdateException("x", Pg("23503")));
        Assert.Equal(409, status);
        Assert.Equal("RecordInUse", code);
    }

    [Fact]
    public async Task ExceptionHandler_InsertTimeForeignKey_Is500_R38()
    {
        var s = await SeedAsync();
        var entry = s.Db.Entry(new Partner { Id = Guid.NewGuid(), CompanyId = s.CompanyId, Name = "p" });
        entry.State = EntityState.Added;
        var (status, code) = await HandleAsync(new DbUpdateException("x", Pg("23503"), new[] { entry.GetInfrastructure() }));
        Assert.Equal(500, status);
        Assert.Null(code);
    }

    [Theory]
    [InlineData("23502")]
    [InlineData("23514")]
    public async Task ExceptionHandler_NotNullAndCheckViolations_Are500_R38(string sqlState)
    {
        var (status, _) = await HandleAsync(new DbUpdateException("x", Pg(sqlState)));
        Assert.Equal(500, status);
    }

    [Theory]
    [InlineData("22001")]
    [InlineData("22003")]
    [InlineData("22007")]
    [InlineData("22008")]
    public async Task ExceptionHandler_OverflowAndTooLong_Are400_R38(string sqlState)
    {
        var (status, _) = await HandleAsync(new DbUpdateException("x", Pg(sqlState)));
        Assert.Equal(400, status);
    }

    [Fact]
    public async Task SaveChanges_ReversingLegacyEntryOutsideDateRange_IsNotBlocked_R43()
    {
        var s = await SeedAsync();
        var entry = new JournalEntry { Id = Guid.NewGuid(), CompanyId = s.CompanyId, JournalId = s.JournalId, Date = new DateOnly(2026, 8, 1), State = JournalEntryState.Posted };
        s.Db.JournalEntries.Add(entry);
        await s.Db.SaveChangesAsync();
        await s.Db.JournalEntries.Where(e => e.Id == entry.Id).ExecuteUpdateAsync(u => u.SetProperty(e => e.Date, new DateOnly(1985, 1, 1)));
        s.Db.ChangeTracker.Clear();
        var loaded = await s.Db.JournalEntries.SingleAsync(e => e.Id == entry.Id);
        loaded.State = JournalEntryState.Cancelled;
        await s.Db.SaveChangesAsync();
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

    [Fact]
    public async Task VendorTotalCheck_FailsOnlyWhenPayableLineHasNoPartner()
    {
        var seed = await SeedAsync();
        var payable = new Account { Id = Guid.NewGuid(), CompanyId = seed.CompanyId, Code = "2100", Name = "AP", AccountType = AccountType.Payable, AccountSubType = AccountSubType.Payable, IsPostable = true };
        seed.Db.Accounts.Add(payable);
        var entry = new JournalEntry
        {
            Id = Guid.NewGuid(), CompanyId = seed.CompanyId, JournalId = seed.JournalId, Date = new DateOnly(2026, 9, 5), State = JournalEntryState.Cancelled,
            Lines = new List<JournalEntryLine>
            {
                new() { Id = Guid.NewGuid(), AccountId = seed.ExpenseId, Debit = 50m },
                new() { Id = Guid.NewGuid(), AccountId = payable.Id, PartnerId = seed.VendorId, Credit = 50m },
            }
        };
        seed.Db.JournalEntries.Add(entry);
        await seed.Db.SaveChangesAsync();
        var vendors = new VendorLedgerService(seed.Db, CompanyAccessContext.Unrestricted());
        var to = new DateOnly(2026, 12, 31);

        Assert.Equal(50m, await vendors.PayablesControlBalanceAsync(seed.CompanyId, to));
        Assert.Equal(50m, (await vendors.BalancesAsync(seed.CompanyId, DateOnly.MinValue, to, false)).Sum(l => l.Closing));

        entry.Lines.Add(new JournalEntryLine { Id = Guid.NewGuid(), JournalEntryId = entry.Id, AccountId = payable.Id, Credit = 7m });
        seed.Db.JournalEntryLines.Add(entry.Lines.Last());
        await seed.Db.SaveChangesAsync();

        Assert.Equal(57m, await vendors.PayablesControlBalanceAsync(seed.CompanyId, to));
        Assert.Equal(50m, (await vendors.BalancesAsync(seed.CompanyId, DateOnly.MinValue, to, false)).Sum(l => l.Closing));
    }

    private sealed class TestEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
