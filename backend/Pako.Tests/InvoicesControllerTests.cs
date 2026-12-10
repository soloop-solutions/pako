using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Pako.Api;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Services;
using Pako.Domain.Companies;
using Pako.Domain.Invoicing;
using Pako.Domain.Ledger;
using Pako.Domain.Tax;
using Pako.Infrastructure;

namespace Pako.Tests;

// IAsyncLifetime: xUnit creates a fresh instance of this class per [Fact] and calls DisposeAsync
// after it finishes, which is what actually closes each test's dedicated Postgres connection —
// without it, connections pile up across the run and Postgres refuses new ones past max_connections.
public class InvoicesControllerTests : IAsyncLifetime
{
    private static readonly TaxComputationService TaxService = new();
    private readonly List<PakoDbContext> _dbContexts = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var db in _dbContexts) await PostgresTestDatabase.ReturnAsync(db);
    }

    private static InvoicesController NewController(PakoDbContext db)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()) }, "TestAuth"));

        return new InvoicesController(db, TaxService, new DocumentNumberService(), new NumberSeriesService(db), new NullStringLocalizer<ErrorMessages>(), CompanyAccessContext.Unrestricted())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
        };
    }

    private async Task<(PakoDbContext Db, Guid CompanyId, Guid PartnerId, Guid CashAccountId)> SeedAsync()
    {
        var db = await PostgresTestDatabase.CreateAsync();
        _dbContexts.Add(db);
        // IsVatRegistered = false: this fixture's own RequestWithLine helper builds lines with no
        // TaxDefinitionId, and most tests here are about other invariants (quantity/price/total),
        // not C2's "VAT-registered companies require a tax code per line" rule — that rule gets
        // its own dedicated tests below against an explicitly VAT-registered company.
        var company = new Company { Id = Guid.NewGuid(), Name = "Test Co", IsVatRegistered = false };
        var partnerId = Guid.NewGuid();
        var cashAccountId = Guid.NewGuid();

        var receivableAccountId = Guid.NewGuid();
        var revenueAccountId = Guid.NewGuid();
        var depositsAccountId = Guid.NewGuid();

        db.Companies.Add(company);
        db.Partners.Add(new Partner { Id = partnerId, CompanyId = company.Id, Name = "Acme", IsCustomer = true });
        db.Accounts.Add(new Account { Id = cashAccountId, CompanyId = company.Id, Code = "1000", Name = "Cash", AccountType = AccountType.Cash, AccountSubType = AccountSubType.Cash });
        db.Accounts.Add(new Account { Id = receivableAccountId, CompanyId = company.Id, Code = "1200", Name = "Accounts Receivable", AccountType = AccountType.Receivable, AccountSubType = AccountSubType.Receivable });
        db.Accounts.Add(new Account { Id = revenueAccountId, CompanyId = company.Id, Code = "4000", Name = "Revenue", AccountType = AccountType.Income });
        db.Accounts.Add(new Account { Id = Guid.NewGuid(), CompanyId = company.Id, Code = "4001", Name = "Other Revenue", AccountType = AccountType.Income });
        db.Accounts.Add(new Account { Id = Guid.NewGuid(), CompanyId = company.Id, Code = "2100", Name = "VAT Payable", AccountType = AccountType.CurrentLiability });
        db.Accounts.Add(new Account { Id = depositsAccountId, CompanyId = company.Id, Code = "2500", Name = "Customer Deposits", AccountType = AccountType.CurrentLiability });
        // B9: PostDraftInvoiceAsync/TryRecordPaymentAsync now ask for the Sale/Cash journal
        // specifically, not "the first journal for this company" — seed all four the same way
        // CompaniesController.Create does now.
        db.Journals.AddRange(
            new Journal { Id = Guid.NewGuid(), CompanyId = company.Id, Type = JournalType.General, Code = "GEN", Name = "General", SequencePrefix = "GEN", SequenceNextNumber = 1, SequencePadding = 4 },
            new Journal { Id = Guid.NewGuid(), CompanyId = company.Id, Type = JournalType.Sale, Code = "SAL", Name = "Sales", SequencePrefix = "SAL", SequenceNextNumber = 1, SequencePadding = 4 },
            new Journal { Id = Guid.NewGuid(), CompanyId = company.Id, Type = JournalType.Cash, Code = "CSH", Name = "Cash", SequencePrefix = "CSH", SequenceNextNumber = 1, SequencePadding = 4 },
            new Journal { Id = Guid.NewGuid(), CompanyId = company.Id, Type = JournalType.Bank, Code = "BNK", Name = "Bank", SequencePrefix = "BNK", SequenceNextNumber = 1, SequencePadding = 4 });
        db.CompanyAccountDefaults.Add(new CompanyAccountDefaults
        {
            Id = Guid.NewGuid(),
            CompanyId = company.Id,
            ReceivableAccountId = receivableAccountId,
            PayableAccountId = Guid.NewGuid(),
            RevenueAccountId = revenueAccountId,
            ExpenseAccountId = Guid.NewGuid(),
            CustomerDepositsAccountId = depositsAccountId
        });
        await db.SaveChangesAsync();

        return (db, company.Id, partnerId, cashAccountId);
    }

    private static CreateInvoiceRequest RequestWithLine(Guid partnerId, decimal quantity, decimal unitPrice) =>
        new(partnerId, new DateOnly(2026, 8, 26), new DateOnly(2026, 9, 25),
            new List<CreateInvoiceLineRequest> { new("Consulting", quantity, unitPrice, null, null) });

    private static CreateInvoiceRequest CreditNoteRequestWithLine(Guid partnerId, decimal quantity, decimal unitPrice) =>
        new(partnerId, new DateOnly(2026, 8, 26), new DateOnly(2026, 9, 25),
            new List<CreateInvoiceLineRequest> { new("Credit", quantity, unitPrice, null, null) },
            DocumentType.CreditNote);

    private static CreateInvoiceRequest DownPaymentRequestWithLine(Guid partnerId, decimal quantity, decimal unitPrice) =>
        new(partnerId, new DateOnly(2026, 8, 26), new DateOnly(2026, 9, 25),
            new List<CreateInvoiceLineRequest> { new("Deposit", quantity, unitPrice, null, null) },
            DocumentType.DownPayment);

    private static CreateInvoiceRequest SalesReturnRequestWithLine(Guid partnerId, decimal quantity, decimal unitPrice, Guid? originalInvoiceId) =>
        new(partnerId, new DateOnly(2026, 8, 26), new DateOnly(2026, 9, 25),
            new List<CreateInvoiceLineRequest> { new("Returned goods", quantity, unitPrice, null, null) },
            DocumentType.SalesReturn, originalInvoiceId);

    private static CreateInvoiceRequest ProformaRequestWithLine(Guid partnerId, decimal quantity, decimal unitPrice) =>
        new(partnerId, new DateOnly(2026, 8, 26), new DateOnly(2026, 9, 25),
            new List<CreateInvoiceLineRequest> { new("Consulting (proforma)", quantity, unitPrice, null, null) },
            DocumentType.Proforma);

    // The single-invoice GET carries server-computed line amounts so the printed invoice shows the
    // rabat without computing money in the browser.
    [Fact]
    public async Task Get_ReturnsLineAmountsWithDiscount()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);
        var request = new CreateInvoiceRequest(partnerId, new DateOnly(2026, 8, 26), new DateOnly(2026, 9, 25),
            new List<CreateInvoiceLineRequest> { new("Goods", 4m, 25m, null, null, DiscountPercent: 10m) });
        var created = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>((await controller.Create(companyId, request)).Result).Value);

        var fetched = Assert.IsType<InvoiceResponse>(Assert.IsType<OkObjectResult>((await controller.Get(companyId, created.Id)).Result).Value);

        var line = Assert.Single(fetched.Lines);
        Assert.Equal((100m, 10m, 90m, 0m, 90m), (line.AmountBeforeDiscount, line.DiscountAmount, line.NetAmount, line.TaxAmount, line.GrossAmount));
        Assert.Null(created.Lines.Single().GrossAmount);
        Assert.Equal(new InvoiceAmountTotals(100m, 10m, 90m, 0m, 90m), fetched.Totals);
        Assert.Empty(fetched.TaxBreakdown!);
    }

    [Fact]
    public async Task Create_ZeroQuantity_Rejected()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var result = await controller.Create(companyId, RequestWithLine(partnerId, 0m, 100m));

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Create_NegativeUnitPrice_Rejected()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var result = await controller.Create(companyId, RequestWithLine(partnerId, 1m, -50m));

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Create_ZeroTotal_RejectedWithCreditNoteGuidance()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var result = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 0m));

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        var message = badRequest.Value!.ToString()!;
        Assert.Contains("positive total", message);
    }

    // C2: a VAT-registered company must tag every line with a real tax code.
    [Fact]
    public async Task Create_NoTaxCodeOnVatRegisteredCompany_Rejected()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        (await db.Companies.FindAsync(companyId))!.IsVatRegistered = true;
        await db.SaveChangesAsync();
        var controller = NewController(db);

        var result = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal("A tax code is required for every line.", badRequest.Value);
    }

    [Fact]
    public async Task Create_NoTaxCodeOnNonVatRegisteredCompany_Allowed()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var result = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));

        Assert.IsType<ObjectResult>(result.Result);
    }

    // S0.1: since numbering moved out of Invoice.Post() into IDocumentNumberService, called by
    // this controller only after Post() succeeds, the "a failed post never burns a number"
    // guarantee now lives here rather than in Invoice.Post() itself — see
    // InvoicePostingTests.Post_FailedPost_DoesNotBurnAnInvoiceNumber's updated comment.
    [Fact]
    public async Task Post_UnknownTaxDefinition_LeavesInvoiceNumberCounterUntouched()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, new CreateInvoiceRequest(
            partnerId, new DateOnly(2026, 8, 26), new DateOnly(2026, 9, 25),
            new List<CreateInvoiceLineRequest> { new("Consulting", 1m, 100m, Guid.NewGuid(), null) }));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);

        var result = await controller.Post(companyId, invoice.Id);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        var company = await db.Companies.FindAsync(companyId);
        Assert.Equal(1, company!.NextInvoiceNumber);
    }

    // B9: an invoice posts to the Sale journal, not "the first journal for this company" —
    // SeedAsync now seeds General/Sale/Cash/Bank together, so this only passes if the routing is
    // actually explicit.
    [Fact]
    public async Task Post_Invoice_RoutesJournalEntryToSaleJournal()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var saleJournalId = await db.Journals.Where(j => j.CompanyId == companyId && j.Type == JournalType.Sale).Select(j => j.Id).SingleAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        await controller.Post(companyId, invoice.Id);

        var posted = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        var journalEntry = await db.JournalEntries.AsNoTracking().SingleAsync(je => je.Id == posted.JournalEntryId);
        Assert.Equal(saleJournalId, journalEntry.JournalId);
    }

    // B9: a payment settled through a Cash-subtype account routes its settlement entry to the
    // Cash journal, not the Sale journal the invoice itself posted to.
    [Fact]
    public async Task RecordPayment_ViaCashAccount_RoutesSettlementToCashJournal()
    {
        var (db, companyId, partnerId, cashAccountId) = await SeedAsync();
        var cashJournalId = await db.Journals.Where(j => j.CompanyId == companyId && j.Type == JournalType.Cash).Select(j => j.Id).SingleAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        await controller.Post(companyId, invoice.Id);
        var posted = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);

        await controller.RecordPayment(companyId, invoice.Id, new RecordPaymentRequest(100m, cashAccountId, new DateOnly(2026, 8, 27)));

        var settlementEntry = await db.JournalEntries.AsNoTracking()
            .Where(je => je.CompanyId == companyId && je.Id != posted.JournalEntryId)
            .SingleAsync();
        Assert.Equal(cashJournalId, settlementEntry.JournalId);
    }

    // B8: a partner's own ReceivableAccountId, when set, wins over the company's default — proves
    // the override actually reaches the posted journal entry, not just the resolution helper.
    [Fact]
    public async Task Post_PartnerWithReceivableOverride_PostsToPartnerAccountNotCompanyDefault()
    {
        var (db, companyId, partnerId, cashAccountId) = await SeedAsync();
        var overrideAccountId = Guid.NewGuid();
        db.Accounts.Add(new Account { Id = overrideAccountId, CompanyId = companyId, Code = "1201", Name = "Receivables - Related Parties", AccountType = AccountType.Receivable, AccountSubType = AccountSubType.Receivable });
        var trackedPartner = await db.Partners.SingleAsync(p => p.Id == partnerId);
        trackedPartner.ReceivableAccountId = overrideAccountId;
        await db.SaveChangesAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        await controller.Post(companyId, invoice.Id);

        var posted = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        var arLine = await db.JournalEntryLines.AsNoTracking()
            .SingleAsync(l => l.JournalEntryId == posted.JournalEntryId && l.Debit == 100m);
        Assert.Equal(overrideAccountId, arLine.AccountId);

        var companyDefaultReceivableId = (await db.CompanyAccountDefaults.AsNoTracking().SingleAsync(d => d.CompanyId == companyId)).ReceivableAccountId;
        Assert.NotEqual(companyDefaultReceivableId, arLine.AccountId);

        // The whole downstream chain (balance, record-payment) must resolve against the same
        // overridden account, not silently fall back to the company default and find nothing.
        var paymentResult = await controller.RecordPayment(companyId, invoice.Id, new RecordPaymentRequest(100m, cashAccountId, new DateOnly(2026, 8, 27)));
        var paymentResponse = Assert.IsType<RecordPaymentResponse>(Assert.IsType<ObjectResult>(paymentResult.Result).Value);
        Assert.Equal(0m, paymentResponse.Balance.Outstanding);
    }

    [Fact]
    public async Task ListPaged_FiltersByIssueDateRange()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);
        foreach (var date in new[] { new DateOnly(2026, 9, 5), new DateOnly(2026, 10, 5), new DateOnly(2026, 11, 5) })
        {
            db.Invoices.Add(new Invoice { Id = Guid.NewGuid(), CompanyId = companyId, PartnerId = partnerId, IssueDate = date, DueDate = date.AddDays(30) });
        }

        await db.SaveChangesAsync();

        var october = (PaginatedResponse<InvoiceResponse>)Assert.IsType<OkObjectResult>(
            (await controller.ListPaged(companyId, issuedFrom: new DateOnly(2026, 10, 1), issuedTo: new DateOnly(2026, 10, 31))).Result).Value!;
        Assert.Equal(new[] { new DateOnly(2026, 10, 5) }, october.Items.Select(i => i.IssueDate));

        var fromOctober = (PaginatedResponse<InvoiceResponse>)Assert.IsType<OkObjectResult>(
            (await controller.ListPaged(companyId, issuedFrom: new DateOnly(2026, 10, 1))).Result).Value!;
        Assert.Equal(2, fromOctober.Total);
    }

    [Fact]
    public async Task Export_UsesTheSameFiltersAsTheGrid_AllPagesNotJustOne()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);
        for (var n = 0; n < 5; n++)
        {
            db.Invoices.Add(new Invoice { Id = Guid.NewGuid(), CompanyId = companyId, PartnerId = partnerId, IssueDate = new DateOnly(2026, 10, 1 + n), DueDate = new DateOnly(2026, 11, 1) });
        }

        db.Invoices.Add(new Invoice { Id = Guid.NewGuid(), CompanyId = companyId, PartnerId = partnerId, IssueDate = new DateOnly(2026, 9, 1), DueDate = new DateOnly(2026, 10, 1) });
        await db.SaveChangesAsync();

        var page = (PaginatedResponse<InvoiceResponse>)Assert.IsType<OkObjectResult>(
            (await controller.ListPaged(companyId, pageSize: 2, issuedFrom: new DateOnly(2026, 10, 1), issuedTo: new DateOnly(2026, 10, 31))).Result).Value!;
        Assert.Equal(2, page.Items.Count);
        Assert.Equal(5, page.Total);

        var file = Assert.IsType<FileContentResult>(await controller.Export(companyId, issuedFrom: new DateOnly(2026, 10, 1), issuedTo: new DateOnly(2026, 10, 31)));
        using var workbook = new ClosedXML.Excel.XLWorkbook(new MemoryStream(file.FileContents));
        Assert.Equal(1 + page.Total, workbook.Worksheet(1).LastRowUsed()!.RowNumber());
    }

    [Fact]
    public async Task Export_RejectsAnUnknownPaymentStatus()
    {
        var (db, companyId, _, _) = await SeedAsync();
        var result = await NewController(db).Export(companyId, paymentStatus: "nonsense");
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task ListPaged_FiltersByPaymentStatus()
    {
        var (db, companyId, partnerId, cashAccountId) = await SeedAsync();
        var controller = NewController(db);

        async Task<Guid> PostedAsync(DateOnly dueDate)
        {
            var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m) with { IssueDate = dueDate < new DateOnly(2026, 8, 26) ? dueDate : new DateOnly(2026, 8, 26), DueDate = dueDate });
            var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
            await controller.Post(companyId, invoice.Id);
            return invoice.Id;
        }

        var paid = await PostedAsync(new DateOnly(2030, 1, 1));
        await controller.RecordPayment(companyId, paid, new RecordPaymentRequest(100m, cashAccountId, new DateOnly(2026, 8, 27)));
        var partial = await PostedAsync(new DateOnly(2030, 1, 1));
        await controller.RecordPayment(companyId, partial, new RecordPaymentRequest(40m, cashAccountId, new DateOnly(2026, 8, 27)));
        var unpaid = await PostedAsync(new DateOnly(2030, 1, 1));
        var overdue = await PostedAsync(new DateOnly(2020, 1, 1));

        async Task<List<Guid>> IdsFor(string status) =>
            ((PaginatedResponse<InvoiceResponse>)Assert.IsType<OkObjectResult>((await controller.ListPaged(companyId, paymentStatus: status)).Result).Value!)
            .Items.Select(i => i.Id).ToList();

        Assert.Equal(new[] { paid }, await IdsFor("paid"));
        Assert.Equal(new[] { partial }, await IdsFor("partial"));
        Assert.Equal(new[] { unpaid }, await IdsFor("unpaid"));
        Assert.Equal(new[] { overdue }, await IdsFor("overdue"));
        Assert.IsType<BadRequestObjectResult>((await controller.ListPaged(companyId, paymentStatus: "nonsense")).Result);
    }

    // Client request 2026-11-24: the totals under the list cover every filtered document (all pages)
    // and equal the sum of each document's own GET totals; credit notes count negative.
    [Fact]
    public async Task ListTotals_SumTheFilteredDocumentsLikeTheirOwnTotals_CreditNotesNegative()
    {
        var (db, companyId, partnerId, cashAccountId) = await SeedAsync();
        var controller = NewController(db);

        async Task<InvoiceResponse> CreateAsync(CreateInvoiceRequest request, bool post)
        {
            var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>((await controller.Create(companyId, request)).Result).Value);
            if (post) await controller.Post(companyId, invoice.Id);
            return invoice;
        }

        var paidPart = await CreateAsync(RequestWithLine(partnerId, 3m, 100m), post: true);
        await controller.RecordPayment(companyId, paidPart.Id, new RecordPaymentRequest(120m, cashAccountId, new DateOnly(2026, 8, 27)));
        var draft = await CreateAsync(RequestWithLine(partnerId, 2m, 45.5m) with { Lines = new List<CreateInvoiceLineRequest>
        {
            RequestWithLine(partnerId, 2m, 45.5m).Lines[0] with { DiscountPercent = 10m },
        } }, post: false);
        var credit = await CreateAsync(CreditNoteRequestWithLine(partnerId, 1m, 50m), post: false);

        var result = (ListTotalsResponse)Assert.IsType<OkObjectResult>((await controller.ListTotals(companyId)).Result).Value!;

        async Task<InvoiceAmountTotals> TotalsOf(Guid id) =>
            ((InvoiceResponse)Assert.IsType<OkObjectResult>((await controller.Get(companyId, id)).Result).Value!).Totals!;
        var (a, b, cn) = (await TotalsOf(paidPart.Id), await TotalsOf(draft.Id), await TotalsOf(credit.Id));

        Assert.Equal(3, result.Count);
        Assert.Equal(a.GrossAmount + b.GrossAmount - cn.GrossAmount, result.GrossAmount);
        Assert.Equal(a.NetAmount + b.NetAmount - cn.NetAmount, result.NetAmount);
        Assert.Equal(a.DiscountAmount + b.DiscountAmount - cn.DiscountAmount, result.DiscountAmount);
        Assert.True(b.DiscountAmount > 0);
        // Only the posted invoice is open: 300 billed, 120 paid.
        Assert.Equal(180m, result.Outstanding);

        // Same filters as the grid: drafts only.
        var drafts = (ListTotalsResponse)Assert.IsType<OkObjectResult>((await controller.ListTotals(companyId, state: "Draft")).Result).Value!;
        Assert.Equal((2, b.GrossAmount - cn.GrossAmount, 0m), (drafts.Count, drafts.GrossAmount, drafts.Outstanding!.Value));
    }

    [Fact]
    public async Task ListPaged_FiltersByWarehouseAndCreator()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);
        var warehouse = new Pako.Domain.Inventory.Warehouse { Id = Guid.NewGuid(), CompanyId = companyId, Code = "W1", Name = "Main" };
        db.Warehouses.Add(warehouse);
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var date = new DateOnly(2026, 10, 5);
        Invoice Make(Guid? warehouseId, Guid creator) => new()
        {
            Id = Guid.NewGuid(), CompanyId = companyId, PartnerId = partnerId, IssueDate = date, DueDate = date, WarehouseId = warehouseId, CreatedByUserId = creator,
        };
        var inWarehouse = Make(warehouse.Id, alice);
        db.Invoices.AddRange(inWarehouse, Make(null, alice), Make(null, bob));
        await db.SaveChangesAsync();

        List<Guid> Ids(ActionResult<PaginatedResponse<InvoiceResponse>> r) =>
            ((PaginatedResponse<InvoiceResponse>)Assert.IsType<OkObjectResult>(r.Result).Value!).Items.Select(i => i.Id).ToList();

        Assert.Equal(new[] { inWarehouse.Id }, Ids(await controller.ListPaged(companyId, warehouseId: warehouse.Id)));
        Assert.Equal(2, Ids(await controller.ListPaged(companyId, createdById: alice)).Count);
        Assert.Equal(new[] { inWarehouse.Id }, Ids(await controller.ListPaged(companyId, warehouseId: warehouse.Id, createdById: alice)));
        Assert.Empty(Ids(await controller.ListPaged(companyId, warehouseId: warehouse.Id, createdById: bob)));
        var totals = (ListTotalsResponse)Assert.IsType<OkObjectResult>((await controller.ListTotals(companyId, createdById: bob)).Result).Value!;
        Assert.Equal(1, totals.Count);
    }

    [Fact]
    public async Task ViewCounts_CountDraftsPostedAndOverdue()
    {
        var (db, companyId, partnerId, cashAccountId) = await SeedAsync();
        var controller = NewController(db);
        async Task<Guid> CreateAsync(DateOnly due, bool post)
        {
            var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>((await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m) with { IssueDate = due < new DateOnly(2026, 8, 26) ? due : new DateOnly(2026, 8, 26), DueDate = due })).Result).Value);
            if (post) await controller.Post(companyId, invoice.Id);
            return invoice.Id;
        }

        await CreateAsync(new DateOnly(2030, 1, 1), post: false);
        await CreateAsync(new DateOnly(2030, 1, 1), post: true);
        await CreateAsync(new DateOnly(2020, 1, 1), post: true);
        var settledLate = await CreateAsync(new DateOnly(2020, 1, 1), post: true);
        await controller.RecordPayment(companyId, settledLate, new RecordPaymentRequest(100m, cashAccountId, new DateOnly(2026, 8, 27)));

        var counts = (ViewCountsResponse)Assert.IsType<OkObjectResult>((await controller.ViewCounts(companyId)).Result).Value!;
        Assert.Equal(new ViewCountsResponse(4, 1, 3, 1), counts);
    }

    [Fact]
    public async Task RecordPayment_FullAmount_CreatesReconciliationAndZeroesOutstandingBalance()
    {
        var (db, companyId, partnerId, cashAccountId) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        await controller.Post(companyId, invoice.Id);

        var result = await controller.RecordPayment(companyId, invoice.Id, new RecordPaymentRequest(100m, cashAccountId, new DateOnly(2026, 8, 27)));

        var response = Assert.IsType<RecordPaymentResponse>(Assert.IsType<ObjectResult>(result.Result).Value);
        Assert.Equal(100m, response.Reconciliation.Amount);
        Assert.Equal(0m, response.Balance.Outstanding);
    }

    [Fact]
    public async Task RecordPayment_InvalidCashAccount_LeavesNoJournalEntryOrphaned()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        await controller.Post(companyId, invoice.Id);

        var journalEntryCountBefore = await db.JournalEntries.CountAsync();

        var result = await controller.RecordPayment(companyId, invoice.Id, new RecordPaymentRequest(100m, Guid.NewGuid(), new DateOnly(2026, 8, 27)));

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal(journalEntryCountBefore, await db.JournalEntries.CountAsync());
        Assert.Equal(0, await db.Reconciliations.CountAsync());
    }

    [Fact]
    public async Task RecordPayment_OnAlreadyFullyPaidInvoice_RejectedByReconciliationValidator()
    {
        // This is the mid-sequence failure the atomic endpoint exists to make impossible to
        // corrupt: the settlement JournalEntry.Post succeeds (it's internally balanced and valid
        // on its own), but the reconciliation step fails because the invoice has no outstanding
        // balance left. On Postgres this whole call is one transaction, so the settlement entry
        // this second attempt built is rolled back, not left as a Posted orphan — the InMemory
        // provider used here doesn't model real transactions (Pako.Api.Services.DatabaseFacadeExtensions
        // only takes a row lock/transaction for Npgsql), so this asserts the request is rejected;
        // the no-orphan guarantee itself was additionally verified against the real Postgres
        // container (see CLAUDE.md).
        var (db, companyId, partnerId, cashAccountId) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        await controller.Post(companyId, invoice.Id);
        await controller.RecordPayment(companyId, invoice.Id, new RecordPaymentRequest(100m, cashAccountId, new DateOnly(2026, 8, 27)));

        var second = await controller.RecordPayment(companyId, invoice.Id, new RecordPaymentRequest(50m, cashAccountId, new DateOnly(2026, 8, 28)));

        var badRequest = Assert.IsType<BadRequestObjectResult>(second.Result);
        Assert.Contains("exceeds the outstanding balance", badRequest.Value!.ToString());
    }

    [Fact]
    public async Task ApplyCreditNote_FullAmount_ReducesOutstandingBalance()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var invoiceCreated = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 500m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(invoiceCreated.Result).Value);
        await controller.Post(companyId, invoice.Id);

        var creditNoteCreated = await controller.Create(companyId, CreditNoteRequestWithLine(partnerId, 1m, 200m));
        var creditNote = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(creditNoteCreated.Result).Value);
        await controller.Post(companyId, creditNote.Id);

        var result = await controller.ApplyCreditNote(companyId, invoice.Id, new ApplyCreditNoteRequest(creditNote.Id, 200m));

        var response = Assert.IsType<ApplyCreditNoteResponse>(Assert.IsType<ObjectResult>(result.Result).Value);
        Assert.Equal(200m, response.Reconciliation.Amount);
        Assert.Equal(300m, response.Balance.Outstanding);
    }

    [Fact]
    public async Task ApplyCreditNote_BeyondCreditNoteOwnAmount_RejectedBySettlementLineOverConsumptionCheck()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var invoiceACreated = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 500m));
        var invoiceA = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(invoiceACreated.Result).Value);
        await controller.Post(companyId, invoiceA.Id);

        var invoiceBCreated = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 500m));
        var invoiceB = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(invoiceBCreated.Result).Value);
        await controller.Post(companyId, invoiceB.Id);

        var creditNoteCreated = await controller.Create(companyId, CreditNoteRequestWithLine(partnerId, 1m, 100m));
        var creditNote = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(creditNoteCreated.Result).Value);
        await controller.Post(companyId, creditNote.Id);

        var first = await controller.ApplyCreditNote(companyId, invoiceA.Id, new ApplyCreditNoteRequest(creditNote.Id, 100m));
        Assert.Equal(201, ((ObjectResult)first.Result!).StatusCode);

        var second = await controller.ApplyCreditNote(companyId, invoiceB.Id, new ApplyCreditNoteRequest(creditNote.Id, 1m));

        var badRequest = Assert.IsType<BadRequestObjectResult>(second.Result);
        Assert.Contains("would be reconciled against it in total", badRequest.Value!.ToString());
    }

    [Fact]
    public async Task Balance_OnCreditNoteOwnDocument_DropsAsItIsAppliedAgainstAnInvoice()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var invoiceCreated = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 500m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(invoiceCreated.Result).Value);
        await controller.Post(companyId, invoice.Id);

        var creditNoteCreated = await controller.Create(companyId, CreditNoteRequestWithLine(partnerId, 1m, 200m));
        var creditNote = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(creditNoteCreated.Result).Value);
        await controller.Post(companyId, creditNote.Id);

        var before = await controller.Balance(companyId, creditNote.Id);
        var beforeBalance = Assert.IsType<DocumentBalanceResponse>(Assert.IsType<OkObjectResult>(before.Result).Value);
        Assert.Equal(200m, beforeBalance.Total);
        Assert.Equal(0m, beforeBalance.Reconciled);
        Assert.Equal(200m, beforeBalance.Outstanding);

        await controller.ApplyCreditNote(companyId, invoice.Id, new ApplyCreditNoteRequest(creditNote.Id, 100m));

        var after = await controller.Balance(companyId, creditNote.Id);
        var afterBalance = Assert.IsType<DocumentBalanceResponse>(Assert.IsType<OkObjectResult>(after.Result).Value);
        Assert.Equal(200m, afterBalance.Total);
        Assert.Equal(100m, afterBalance.Reconciled);
        Assert.Equal(100m, afterBalance.Outstanding);
    }

    [Fact]
    public async Task Balance_OnDownPaymentOwnDocument_ReflectsPartialThenFullApplication()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var invoiceCreated = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 500m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(invoiceCreated.Result).Value);
        await controller.Post(companyId, invoice.Id);

        var downPaymentCreated = await controller.Create(companyId, DownPaymentRequestWithLine(partnerId, 1m, 300m));
        var downPayment = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(downPaymentCreated.Result).Value);
        await controller.Post(companyId, downPayment.Id);

        var before = await controller.Balance(companyId, downPayment.Id);
        var beforeBalance = Assert.IsType<DocumentBalanceResponse>(Assert.IsType<OkObjectResult>(before.Result).Value);
        Assert.Equal(300m, beforeBalance.Total);
        Assert.Equal(0m, beforeBalance.Reconciled);
        Assert.Equal(300m, beforeBalance.Outstanding);

        await controller.ApplyDownPayment(companyId, invoice.Id, new ApplyDownPaymentRequest(downPayment.Id, 150m));

        var mid = await controller.Balance(companyId, downPayment.Id);
        var midBalance = Assert.IsType<DocumentBalanceResponse>(Assert.IsType<OkObjectResult>(mid.Result).Value);
        Assert.Equal(300m, midBalance.Total);
        Assert.Equal(150m, midBalance.Reconciled);
        Assert.Equal(150m, midBalance.Outstanding);

        await controller.ApplyDownPayment(companyId, invoice.Id, new ApplyDownPaymentRequest(downPayment.Id, 150m));

        var after = await controller.Balance(companyId, downPayment.Id);
        var afterBalance = Assert.IsType<DocumentBalanceResponse>(Assert.IsType<OkObjectResult>(after.Result).Value);
        Assert.Equal(300m, afterBalance.Total);
        Assert.Equal(300m, afterBalance.Reconciled);
        Assert.Equal(0m, afterBalance.Outstanding);
    }

    [Fact]
    public async Task Balance_OnNormalInvoice_UnaffectedByDocumentTypeBranching()
    {
        var (db, companyId, partnerId, cashAccountId) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 500m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        await controller.Post(companyId, invoice.Id);

        await controller.RecordPayment(companyId, invoice.Id, new RecordPaymentRequest(200m, cashAccountId, new DateOnly(2026, 8, 27)));

        var result = await controller.Balance(companyId, invoice.Id);
        var balance = Assert.IsType<DocumentBalanceResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(500m, balance.Total);
        Assert.Equal(200m, balance.Reconciled);
        Assert.Equal(300m, balance.Outstanding);
    }

    // A1 (v2 release): the meeting's business case — a customer is invoiced 1000 EUR, refuses the
    // goods, seller issues a 1000 EUR return. Two documents exist afterwards, original untouched.
    // Client request 2026-11-23: a customer's default revenue account fills a line that names none
    // (and has no item), ahead of the company default.
    [Fact]
    public async Task Create_LineWithoutAccount_TakesTheCustomersDefaultRevenueAccount()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var customerRevenueId = Guid.NewGuid();
        db.Accounts.Add(new Account { Id = customerRevenueId, CompanyId = companyId, Code = "4100", Name = "Service revenue", AccountType = AccountType.Income });
        var customer = await db.Partners.SingleAsync(p => p.Id == partnerId);
        customer.DefaultRevenueAccountId = customerRevenueId;
        await db.SaveChangesAsync();

        var created = await NewController(db).Create(companyId, RequestWithLine(partnerId, 1m, 100m));

        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        Assert.Equal(customerRevenueId, Assert.Single(invoice.Lines).RevenueAccountId);
    }

    // Client request 2026-11-23: the creation screen prices an unsaved invoice on the server, with the
    // same calculator the saved invoice's GET (and the PDF) use.
    private static async Task<Guid> SeedSalesVat18Async(PakoDbContext db, Guid companyId)
    {
        (await db.Companies.FindAsync(companyId))!.IsVatRegistered = true;
        var vatAccountId = await db.Accounts.Where(a => a.CompanyId == companyId && a.Code == "2100").Select(a => a.Id).SingleAsync();
        var taxId = Guid.NewGuid();
        db.TaxDefinitions.Add(new TaxDefinition
        {
            Id = taxId, CompanyId = companyId, Name = "TVSH 18%", Code = "S18", Rate = 0.18m, Direction = TaxDirection.Out, IsActive = true,
            RepartitionLines = { new TaxRepartitionLine { Id = Guid.NewGuid(), AccountId = vatAccountId, Percentage = 100m } }
        });
        await db.SaveChangesAsync();
        return taxId;
    }

    [Fact]
    public async Task Quote_MatchesTheSavedInvoicesAmounts()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var taxId = await SeedSalesVat18Async(db, companyId);
        var controller = NewController(db);
        var request = new CreateInvoiceRequest(partnerId, new DateOnly(2026, 8, 26), new DateOnly(2026, 9, 25),
            new List<CreateInvoiceLineRequest> { new("Consulting", 2m, 59m, taxId, null, 10m), new("Setup", 1m, 30m, taxId, null) });
        var created = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>((await controller.Create(companyId, request)).Result).Value);
        var saved = Assert.IsType<InvoiceResponse>(Assert.IsType<OkObjectResult>((await controller.Get(companyId, created.Id)).Result).Value);

        var quote = Assert.IsType<InvoiceQuoteResponse>(Assert.IsType<OkObjectResult>((await controller.Quote(companyId, new InvoiceQuoteRequest(
            PriceMode.GrossInclusive,
            new List<InvoiceQuoteLineRequest> { new(2m, 59m, 10m, taxId), new(1m, 30m, 0m, taxId) }))).Result).Value);

        Assert.Equal(saved.Lines.OrderBy(l => l.Description).Select(l => (l.NetAmount, l.TaxAmount, l.GrossAmount, l.DiscountAmount, l.UnitPriceNet, l.UnitPriceGross)),
            quote.Lines.Select(l => ((decimal?)l.NetAmount, (decimal?)l.TaxAmount, (decimal?)l.GrossAmount, (decimal?)l.DiscountAmount, (decimal?)l.UnitPriceNet, (decimal?)l.UnitPriceGross)));
        Assert.Equal(saved.Totals, quote.Totals);
        Assert.Equal((136.20m, 50m), (quote.Totals.GrossAmount, quote.Lines[0].UnitPriceNet));
        Assert.Equal(quote.TotalInWords, saved.TotalInWords);
        Assert.False(string.IsNullOrWhiteSpace(quote.TotalInWords));
        var vat = Assert.Single(quote.TaxBreakdown);
        Assert.Equal((taxId, quote.Totals.NetAmount, quote.Totals.TaxAmount), (vat.TaxDefinitionId, vat.NetAmount, vat.TaxAmount));
    }

    [Fact]
    public async Task Quote_TaxOfAnotherCompany_Rejected()
    {
        var (db, companyId, _, _) = await SeedAsync();

        var result = await NewController(db).Quote(companyId, new InvoiceQuoteRequest(
            PriceMode.GrossInclusive, new List<InvoiceQuoteLineRequest> { new(1m, 10m, 0m, Guid.NewGuid()) }));

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    // Client request 2026-11-23: a return need not be linked to an invoice. It posts with no cap,
    // as the mirror of an invoice on the receivable account.
    [Fact]
    public async Task SalesReturn_WithoutOriginalInvoice_CreatesAndPosts()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, SalesReturnRequestWithLine(partnerId, 1m, 1000m, null));
        var salesReturn = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        Assert.Null(salesReturn.OriginalInvoiceId);

        var result = await controller.Post(companyId, salesReturn.Id);
        Assert.Equal(200, ((ObjectResult)result.Result!).StatusCode);

        var receivableAccountId = (await db.CompanyAccountDefaults.AsNoTracking()
            .SingleAsync(d => d.CompanyId == companyId)).ReceivableAccountId;
        var receivableCredit = await db.JournalEntryLines.AsNoTracking()
            .Where(l => l.AccountId == receivableAccountId && l.JournalEntry!.CompanyId == companyId && l.JournalEntry.State == JournalEntryState.Posted)
            .SumAsync(l => l.Credit - l.Debit);
        Assert.Equal(1000m, receivableCredit);
    }

    [Fact]
    public async Task Post_SalesReturn_AgainstDraftOriginal_Rejected()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var invoiceCreated = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 1000m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(invoiceCreated.Result).Value);
        // Deliberately not posted — a return against a never-posted invoice has nothing to return.

        var returnCreated = await controller.Create(companyId, SalesReturnRequestWithLine(partnerId, 1m, 1000m, invoice.Id));
        var salesReturn = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(returnCreated.Result).Value);

        var result = await controller.Post(companyId, salesReturn.Id);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Contains("must be Posted", badRequest.Value!.ToString());
    }

    [Fact]
    public async Task Post_SalesReturn_FullAmount_NetsToZeroOnReceivableAccount()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var invoiceCreated = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 1000m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(invoiceCreated.Result).Value);
        await controller.Post(companyId, invoice.Id);

        var returnCreated = await controller.Create(companyId, SalesReturnRequestWithLine(partnerId, 1m, 1000m, invoice.Id));
        var salesReturn = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(returnCreated.Result).Value);

        var result = await controller.Post(companyId, salesReturn.Id);
        Assert.Equal(200, ((ObjectResult)result.Result!).StatusCode);

        // Original invoice is untouched — still Posted, its own balance unaffected by the return
        // (they're independent postings that net out on the shared AR control account only).
        var originalStillPosted = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(InvoiceState.Posted, originalStillPosted.State);

        var receivableAccountId = (await db.CompanyAccountDefaults.AsNoTracking()
            .SingleAsync(d => d.CompanyId == companyId)).ReceivableAccountId;
        var netReceivable = await db.JournalEntryLines.AsNoTracking()
            .Where(l => l.AccountId == receivableAccountId && l.JournalEntry!.CompanyId == companyId && l.JournalEntry.State == JournalEntryState.Posted)
            .SumAsync(l => l.Debit - l.Credit);
        Assert.Equal(0m, netReceivable);
    }

    [Fact]
    public async Task Post_SalesReturn_Partial_ThenSecondReturnExceedingRemainder_Rejected()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var invoiceCreated = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 1000m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(invoiceCreated.Result).Value);
        await controller.Post(companyId, invoice.Id);

        var firstReturnCreated = await controller.Create(companyId, SalesReturnRequestWithLine(partnerId, 1m, 600m, invoice.Id));
        var firstReturn = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(firstReturnCreated.Result).Value);
        var firstResult = await controller.Post(companyId, firstReturn.Id);
        Assert.Equal(200, ((ObjectResult)firstResult.Result!).StatusCode);

        // Remaining un-returned amount is now 1000 - 600 = 400; a second return of 500 exceeds it.
        var secondReturnCreated = await controller.Create(companyId, SalesReturnRequestWithLine(partnerId, 1m, 500m, invoice.Id));
        var secondReturn = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(secondReturnCreated.Result).Value);

        var secondResult = await controller.Post(companyId, secondReturn.Id);

        var badRequest = Assert.IsType<BadRequestObjectResult>(secondResult.Result);
        var message = badRequest.Value!.ToString()!;
        Assert.Contains("500", message);
        Assert.Contains("400", message);

        var secondReturnAfter = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == secondReturn.Id);
        Assert.Equal(InvoiceState.Draft, secondReturnAfter.State);
        Assert.Null(secondReturnAfter.JournalEntryId);

        // A return of exactly the 400 remainder succeeds.
        var thirdReturnCreated = await controller.Create(companyId, SalesReturnRequestWithLine(partnerId, 1m, 400m, invoice.Id));
        var thirdReturn = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(thirdReturnCreated.Result).Value);
        var thirdResult = await controller.Post(companyId, thirdReturn.Id);
        Assert.Equal(200, ((ObjectResult)thirdResult.Result!).StatusCode);
    }

    // A3 (v2 release): a proforma is an offer, not a legal invoice — most of the work here is
    // what it's forbidden to do, so that's what's tested, per the task's own framing.
    [Fact]
    public async Task Create_Proforma_ProducesZeroJournalEntriesAndLeavesInvoiceCounterUntouched()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var result = await controller.Create(companyId, ProformaRequestWithLine(partnerId, 1m, 500m));

        var proforma = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(result.Result).Value);
        Assert.Equal(InvoiceState.Draft.ToString(), proforma.State);
        Assert.Equal("PRO-0001", proforma.InvoiceNumber);
        Assert.Equal(0, await db.JournalEntries.CountAsync());

        var company = await db.Companies.AsNoTracking().SingleAsync(c => c.Id == companyId);
        Assert.Equal(1, company.NextInvoiceNumber);
    }

    [Fact]
    public async Task Post_Proforma_Rejected()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, ProformaRequestWithLine(partnerId, 1m, 500m));
        var proforma = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);

        var result = await controller.Post(companyId, proforma.Id);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Contains("cannot be posted", badRequest.Value!.ToString());
        Assert.Equal(0, await db.JournalEntries.CountAsync());
    }

    [Fact]
    public async Task ConvertToInvoice_CopiesLinesAndLinksBackToProforma()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, ProformaRequestWithLine(partnerId, 2m, 250m));
        var proforma = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);

        var result = await controller.ConvertToInvoice(companyId, proforma.Id);

        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(result.Result).Value);
        Assert.Equal(DocumentType.Invoice, invoice.DocumentType);
        Assert.Equal(InvoiceState.Draft.ToString(), invoice.State);
        Assert.Equal(proforma.Id, invoice.OriginalInvoiceId);
        Assert.Equal(partnerId, invoice.PartnerId);
        var line = Assert.Single(invoice.Lines);
        Assert.Equal(2m, line.Quantity);
        Assert.Equal(250m, line.UnitPrice);

        // Posting the converted invoice works normally and consumes a real invoice number — the
        // proforma's own PRO-#### number was never touched by this.
        var postResult = await controller.Post(companyId, invoice.Id);
        Assert.Equal(200, ((ObjectResult)postResult.Result!).StatusCode);

        // The proforma itself is untouched — still Draft, still has its own number, still exists.
        var proformaAfter = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == proforma.Id);
        Assert.Equal(InvoiceState.Draft, proformaAfter.State);
        Assert.Equal("PRO-0001", proformaAfter.InvoiceNumber);
    }

    [Fact]
    public async Task ConvertToInvoice_OnNonProformaDocument_Rejected()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 500m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);

        var result = await controller.ConvertToInvoice(companyId, invoice.Id);

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task VatReturn_OverPeriodContainingOnlyAProforma_ReturnsAllZeros()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        await controller.Create(companyId, ProformaRequestWithLine(partnerId, 1m, 500m));

        var reportsController = new ReportsController(db, new NullStringLocalizer<ErrorMessages>(), CompanyAccessContext.Unrestricted(), new LedgerAggregator(db), new ExportLabels(new NullStringLocalizer<ErrorMessages>()));
        var result = await reportsController.VatReturn(companyId, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31));

        var vatReturn = Assert.IsType<VatReturnResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(0m, vatReturn.TotalOutputVat);
        Assert.Equal(0m, vatReturn.TotalInputVat);
        Assert.Empty(vatReturn.OutputVat);
        Assert.Empty(vatReturn.InputVat);
    }

    // A4 (v2 release): a genuinely blank Draft (never posted, no number, no journal entry) may
    // be discarded — via this dedicated POST action, never a DELETE verb (see
    // NoDeletionGuaranteeTests for the "no delete route exists" half of this guarantee).
    [Fact]
    public async Task Discard_BlankDraft_RemovesIt()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);

        var result = await controller.Discard(companyId, invoice.Id);

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(0, await db.Invoices.CountAsync(i => i.Id == invoice.Id));
    }

    [Fact]
    public async Task Discard_PostedInvoice_Rejected()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        await controller.Post(companyId, invoice.Id);

        var result = await controller.Discard(companyId, invoice.Id);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(1, await db.Invoices.CountAsync(i => i.Id == invoice.Id));
    }

    // A5 (v2 release): Draft = fully editable — a full replace, same validation as Create().
    [Fact]
    public async Task Update_DraftInvoice_ReplacesLinesAndFields()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);

        var newDueDate = new DateOnly(2026, 12, 1);
        var result = await controller.Update(companyId, invoice.Id, new UpdateInvoiceRequest(
            partnerId, new DateOnly(2026, 8, 26), newDueDate,
            new List<CreateInvoiceLineRequest> { new("Updated consulting", 3m, 200m, null, null) },
            DocumentType.Invoice, null, "Draft note"));

        var updated = Assert.IsType<InvoiceResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(newDueDate, updated.DueDate);
        Assert.Equal("Draft note", updated.InternalNotes);
        var line = Assert.Single(updated.Lines);
        Assert.Equal("Updated consulting", line.Description);
        Assert.Equal(3m, line.Quantity);
        Assert.Equal(200m, line.UnitPrice);

        // The old line is actually gone, not just orphaned.
        Assert.Equal(1, await db.InvoiceLines.CountAsync(l => l.InvoiceId == invoice.Id));
    }

    [Fact]
    public async Task Update_DraftInvoice_ZeroTotal_RejectedSameAsCreate()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);

        var result = await controller.Update(companyId, invoice.Id, new UpdateInvoiceRequest(
            partnerId, new DateOnly(2026, 8, 26), new DateOnly(2026, 9, 25),
            new List<CreateInvoiceLineRequest> { new("Zero", 1m, 0m, null, null) },
            DocumentType.Invoice, null, null));

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Update_PostedInvoice_ReversesOldEntryAndRepostsWithNewData()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        await controller.Post(companyId, invoice.Id);
        var originalEntryId = (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).JournalEntryId;
        var entriesBefore = await db.JournalEntries.CountAsync();

        var result = await controller.Update(companyId, invoice.Id, new UpdateInvoiceRequest(
            partnerId, new DateOnly(2026, 8, 26), new DateOnly(2026, 12, 1),
            new List<CreateInvoiceLineRequest> { new("Consulting", 1m, 250m, null, null) },
            DocumentType.Invoice, null, null));

        var updated = Assert.IsType<InvoiceResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal("Posted", updated.State);
        Assert.Equal(new DateOnly(2026, 12, 1), updated.DueDate);
        Assert.NotNull(updated.JournalEntryId);
        Assert.NotEqual(originalEntryId, updated.JournalEntryId);
        Assert.Equal(entriesBefore + 2, await db.JournalEntries.CountAsync());
    }

    [Fact]
    public async Task Update_CancelledInvoice_Rejected()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        // No API path sets Cancelled today (JournalEntry.Reverse() doesn't sync Invoice.State —
        // a documented pre-existing gap), and PakoDbContext's immutability guard would itself
        // reject flipping an already-Posted invoice's State via a direct mutation (State isn't in
        // the DueDate/InternalNotes whitelist either) — so a Cancelled invoice is seeded directly
        // as a brand-new Added entity instead, which bypasses the guard entirely (it only fires
        // on Modified/Deleted, never Added).
        var cancelledId = Guid.NewGuid();
        db.Invoices.Add(new Invoice
        {
            Id = cancelledId,
            CompanyId = companyId,
            PartnerId = partnerId,
            InvoiceNumber = "INV-9998",
            IssueDate = new DateOnly(2026, 8, 26),
            DueDate = new DateOnly(2026, 9, 25),
            State = InvoiceState.Cancelled,
            Lines = { new InvoiceLine { Id = Guid.NewGuid(), Description = "Consulting", Quantity = 1m, UnitPrice = 100m, RevenueAccountId = Guid.NewGuid() } }
        });
        await db.SaveChangesAsync();

        var result = await controller.Update(companyId, cancelledId, new UpdateInvoiceRequest(
            partnerId, new DateOnly(2026, 8, 26), new DateOnly(2026, 12, 1),
            new List<CreateInvoiceLineRequest> { new("Consulting", 1m, 100m, null, null) },
            DocumentType.Invoice, null, null));

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task EditPosted_DueDateOnly_SucceedsAndWritesOneAuditRowWithOnlyDueDateSet()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        await controller.Post(companyId, invoice.Id);

        var newDueDate = new DateOnly(2026, 12, 1);
        var result = await controller.EditPosted(companyId, invoice.Id, new EditPostedInvoiceRequest(newDueDate, null));

        var updated = Assert.IsType<InvoiceResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(newDueDate, updated.DueDate);

        var audit = Assert.Single(await db.DocumentEditAudits.Where(a => a.DocumentId == invoice.Id).ToListAsync());
        Assert.Equal(newDueDate, audit.NewDueDate);
        Assert.Null(audit.NewInternalNotes);
        Assert.Null(audit.OldInternalNotes);
    }

    [Fact]
    public async Task EditPosted_BothFields_WritesOneAuditRowWithBothSet()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        await controller.Post(companyId, invoice.Id);

        var newDueDate = new DateOnly(2026, 12, 1);
        await controller.EditPosted(companyId, invoice.Id, new EditPostedInvoiceRequest(newDueDate, "Called customer"));

        var audit = Assert.Single(await db.DocumentEditAudits.Where(a => a.DocumentId == invoice.Id).ToListAsync());
        Assert.Equal(newDueDate, audit.NewDueDate);
        Assert.Equal("Called customer", audit.NewInternalNotes);
        Assert.Equal(1, await db.DocumentEditAudits.CountAsync(a => a.DocumentId == invoice.Id));
    }

    [Fact]
    public async Task EditPosted_OnDraftInvoice_Rejected()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var invoice = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(created.Result).Value);

        var result = await controller.EditPosted(companyId, invoice.Id, new EditPostedInvoiceRequest(new DateOnly(2026, 12, 1), null));

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal(0, await db.DocumentEditAudits.CountAsync());
    }

    // C3: take the payment while writing the invoice.
    [Fact]
    public async Task Create_WithInlinePayment_PostsInvoiceAndRecordsPaymentAtomically()
    {
        var (db, companyId, partnerId, cashAccountId) = await SeedAsync();
        var paymentMethod = new PaymentMethod { Id = Guid.NewGuid(), CompanyId = companyId, Name = "Cash", Kind = PaymentMethodKind.Cash, LedgerAccountId = cashAccountId };
        db.PaymentMethods.Add(paymentMethod);
        await db.SaveChangesAsync();
        var controller = NewController(db);

        var request = RequestWithLine(partnerId, 1m, 300m) with
        {
            Payment = new CreateInvoicePaymentRequest(200m, paymentMethod.Id, new DateOnly(2026, 8, 26))
        };

        var result = await controller.Create(companyId, request);

        var created = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(result.Result).Value);
        Assert.Equal("Posted", created.State);
        Assert.NotNull(created.InvoiceNumber);

        var balanceResult = await controller.Balance(companyId, created.Id);
        var balance = Assert.IsType<DocumentBalanceResponse>(Assert.IsType<OkObjectResult>(balanceResult.Result).Value);
        Assert.Equal(300m, balance.Total);
        Assert.Equal(200m, balance.Reconciled);
        Assert.Equal(100m, balance.Outstanding);
    }

    [Fact]
    public async Task Create_WithInlinePayment_InvalidPaymentMethod_RejectedAndNothingPersisted()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var request = RequestWithLine(partnerId, 1m, 300m) with
        {
            Payment = new CreateInvoicePaymentRequest(200m, Guid.NewGuid(), null)
        };

        var result = await controller.Create(companyId, request);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Empty(db.Invoices);
        Assert.Empty(db.JournalEntries);
    }

    // Note: the InMemory provider used by this fixture has no real transactions (see
    // SupportsRowLocking), so this can only prove the over-reconciliation check itself fires
    // correctly — it cannot prove the rollback leaves nothing persisted (that guarantee is only
    // provable against a real Postgres container, same as every other atomic endpoint in this
    // codebase — see CLAUDE.md's RecordPayment/ApplyCreditNote verification history).
    [Fact]
    public async Task Create_WithInlinePayment_ExceedingTotal_Rejected()
    {
        var (db, companyId, partnerId, cashAccountId) = await SeedAsync();
        var paymentMethod = new PaymentMethod { Id = Guid.NewGuid(), CompanyId = companyId, Name = "Cash", Kind = PaymentMethodKind.Cash, LedgerAccountId = cashAccountId };
        db.PaymentMethods.Add(paymentMethod);
        await db.SaveChangesAsync();
        var controller = NewController(db);

        var request = RequestWithLine(partnerId, 1m, 300m) with
        {
            Payment = new CreateInvoicePaymentRequest(301m, paymentMethod.Id, null)
        };

        var result = await controller.Create(companyId, request);

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    private static InvoicesController NewControllerAs(PakoDbContext db, Guid userId)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) }, "TestAuth"));

        return new InvoicesController(db, TaxService, new DocumentNumberService(), new NumberSeriesService(db), new NullStringLocalizer<ErrorMessages>(), CompanyAccessContext.Unrestricted())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
        };
    }

    // B4: posting into a locked period is refused with a message naming the lock.
    [Fact]
    public async Task Post_WithAccountingLockDateOnOrBeforeIssueDate_Rejected()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var company = await db.Companies.SingleAsync(c => c.Id == companyId);
        company.AccountingLockDate = new DateOnly(2026, 8, 26);
        await db.SaveChangesAsync();
        var controller = NewController(db);
        var createResult = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var created = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(createResult.Result).Value);

        var result = await controller.Post(companyId, created.Id);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Contains("accounting lock date", badRequest.Value!.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    // B4: SaleLockDate freezes new sales-document posting specifically.
    [Fact]
    public async Task Post_WithSaleLockDateOnOrBeforeIssueDate_Rejected()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var company = await db.Companies.SingleAsync(c => c.Id == companyId);
        company.SaleLockDate = new DateOnly(2026, 8, 26);
        await db.SaveChangesAsync();
        var controller = NewController(db);
        var createResult = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var created = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(createResult.Result).Value);

        var result = await controller.Post(companyId, created.Id);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Contains("sales lock date", badRequest.Value!.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    // B4: a user with a live exception can post despite the company-wide lock.
    [Fact]
    public async Task Post_WithLiveExceptionForAccountingLockDate_Succeeds()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var company = await db.Companies.SingleAsync(c => c.Id == companyId);
        company.AccountingLockDate = new DateOnly(2026, 8, 26);
        await db.SaveChangesAsync();
        var userId = Guid.NewGuid();
        db.AccountLockExceptions.Add(new AccountLockException
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            UserId = userId,
            LockDateField = LockDateField.AccountingLockDate,
            LockDate = new DateOnly(2026, 8, 1),
            Reason = "Fixing August close",
            EndsAt = DateTime.UtcNow.AddDays(1)
        });
        await db.SaveChangesAsync();
        var controller = NewControllerAs(db, userId);
        var createResult = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var created = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(createResult.Result).Value);

        var result = await controller.Post(companyId, created.Id);

        Assert.IsType<OkObjectResult>(result.Result);
    }

    // B4: an expired exception cannot let a user post into a locked period.
    [Fact]
    public async Task Post_WithExpiredExceptionForAccountingLockDate_StillRejected()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var company = await db.Companies.SingleAsync(c => c.Id == companyId);
        company.AccountingLockDate = new DateOnly(2026, 8, 26);
        await db.SaveChangesAsync();
        var userId = Guid.NewGuid();
        db.AccountLockExceptions.Add(new AccountLockException
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            UserId = userId,
            LockDateField = LockDateField.AccountingLockDate,
            LockDate = new DateOnly(2026, 8, 1),
            Reason = "Fixing August close",
            EndsAt = DateTime.UtcNow.AddDays(-1)
        });
        await db.SaveChangesAsync();
        var controller = NewControllerAs(db, userId);
        var createResult = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var created = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(createResult.Result).Value);

        var result = await controller.Post(companyId, created.Id);

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    // B4: a revoked exception cannot let a user post either, even before its EndsAt.
    [Fact]
    public async Task Post_WithRevokedExceptionForAccountingLockDate_StillRejected()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var company = await db.Companies.SingleAsync(c => c.Id == companyId);
        company.AccountingLockDate = new DateOnly(2026, 8, 26);
        await db.SaveChangesAsync();
        var userId = Guid.NewGuid();
        db.AccountLockExceptions.Add(new AccountLockException
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            UserId = userId,
            LockDateField = LockDateField.AccountingLockDate,
            LockDate = new DateOnly(2026, 8, 1),
            Reason = "Fixing August close",
            EndsAt = DateTime.UtcNow.AddDays(1),
            RevokedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        var controller = NewControllerAs(db, userId);
        var createResult = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 100m));
        var created = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(createResult.Result).Value);

        var result = await controller.Post(companyId, created.Id);

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    // B5: the headline proof — numbering is derived from max(existing), not a stored counter,
    // and the company-row FOR UPDATE lock InvoicesController.Post already takes fully serializes
    // concurrent posts for the same company, so 50 genuinely concurrent posts (each its own
    // PakoDbContext/connection, since a single DbContext isn't thread-safe) still produce exactly
    // 50 consecutive, gapless numbers — no two colliding, none skipped.
    [Fact]
    public async Task Post_50ParallelPostsForSameCompany_Produce50ConsecutiveNumbers()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);

        var draftIds = new List<Guid>();
        for (var i = 0; i < 50; i++)
        {
            var createResult = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 10m));
            var created = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(createResult.Result).Value);
            draftIds.Add(created.Id);
        }

        var postTasks = draftIds.Select(async draftId =>
        {
            var postDb = PostgresTestDatabase.CreateAdditionalContext(db);
            _dbContexts.Add(postDb);
            var postController = new InvoicesController(postDb, TaxService, new DocumentNumberService(), new NumberSeriesService(postDb), new NullStringLocalizer<ErrorMessages>(), CompanyAccessContext.Unrestricted())
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(
                            new[] { new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()) }, "TestAuth"))
                    }
                }
            };
            return await postController.Post(companyId, draftId);
        });

        var results = await Task.WhenAll(postTasks);

        Assert.All(results, r => Assert.IsType<OkObjectResult>(r.Result));

        var numbers = results
            .Select(r => ((InvoiceResponse)((OkObjectResult)r.Result!).Value!).InvoiceNumber!)
            .ToList();
        var sequenceValues = numbers.Select(n => int.Parse(n.Split('/')[0])).OrderBy(v => v).ToList();

        Assert.Equal(50, numbers.Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 50), sequenceValues);
    }

    // B5: a discarded draft never had a number reserved (numbering happens only at Post), so
    // discarding one and then posting a different draft mints the FIRST number, not the second —
    // proving there's no stray counter anywhere that a discard could leave incremented.
    [Fact]
    public async Task Discard_DraftThenPostAnother_DoesNotSkipNumbers()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var controller = NewController(db);
        var discardedResult = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 10m));
        var discarded = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(discardedResult.Result).Value);
        await controller.Discard(companyId, discarded.Id);

        var keptResult = await controller.Create(companyId, RequestWithLine(partnerId, 1m, 20m));
        var kept = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(keptResult.Result).Value);
        var postResult = await controller.Post(companyId, kept.Id);

        var posted = Assert.IsType<InvoiceResponse>(Assert.IsType<OkObjectResult>(postResult.Result).Value);
        Assert.StartsWith("01/", posted.InvoiceNumber);
    }

    // B6: a line referencing an item with its own default revenue account uses that account,
    // not the company's, when the line doesn't specify one explicitly.
    [Fact]
    public async Task Create_LineWithItemHavingDefaultRevenueAccount_UsesItemDefault()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var itemRevenueAccountId = Guid.NewGuid();
        db.Accounts.Add(new Account { Id = itemRevenueAccountId, CompanyId = companyId, Code = "4002", Name = "Widget Revenue", AccountType = AccountType.Income });
        var item = new Item { Id = Guid.NewGuid(), CompanyId = companyId, Code = 1, Name = "Widget", Unit = "pcs", DefaultRevenueAccountId = itemRevenueAccountId };
        db.Items.Add(item);
        await db.SaveChangesAsync();
        var controller = NewController(db);

        var request = new CreateInvoiceRequest(partnerId, new DateOnly(2026, 8, 26), new DateOnly(2026, 9, 25),
            new List<CreateInvoiceLineRequest> { new("Widget", 1m, 50m, null, null, null, item.Id) });

        var result = await controller.Create(companyId, request);

        var created = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(result.Result).Value);
        Assert.Equal(itemRevenueAccountId, created.Lines[0].RevenueAccountId);
    }

    // B6: a line referencing an item with NO default revenue account falls back to the
    // company's default — the resolved "company fallback, not refuse the save" decision.
    [Fact]
    public async Task Create_LineWithItemHavingNoDefaultRevenueAccount_FallsBackToCompanyDefault()
    {
        var (db, companyId, partnerId, _) = await SeedAsync();
        var item = new Item { Id = Guid.NewGuid(), CompanyId = companyId, Code = 1, Name = "Widget", Unit = "pcs" };
        db.Items.Add(item);
        await db.SaveChangesAsync();
        var companyRevenueAccountId = (await db.CompanyAccountDefaults.SingleAsync(d => d.CompanyId == companyId)).RevenueAccountId;
        var controller = NewController(db);

        var request = new CreateInvoiceRequest(partnerId, new DateOnly(2026, 8, 26), new DateOnly(2026, 9, 25),
            new List<CreateInvoiceLineRequest> { new("Widget", 1m, 50m, null, null, null, item.Id) });

        var result = await controller.Create(companyId, request);

        var created = Assert.IsType<InvoiceResponse>(Assert.IsType<ObjectResult>(result.Result).Value);
        Assert.Equal(companyRevenueAccountId, created.Lines[0].RevenueAccountId);
    }
}
