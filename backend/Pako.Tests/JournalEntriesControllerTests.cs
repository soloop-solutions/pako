using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Pako.Api;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Services;
using Pako.Domain.Companies;
using Pako.Domain.Ledger;
using Pako.Infrastructure;

namespace Pako.Tests;

// IAsyncLifetime: xUnit creates a fresh instance of this class per [Fact] and calls DisposeAsync
// after it finishes, which is what actually closes each test's dedicated Postgres connection —
// without it, connections pile up across the run and Postgres refuses new ones past max_connections.
public class JournalEntriesControllerTests : IAsyncLifetime
{
    private static readonly Guid TestUserId = Guid.NewGuid();
    private readonly List<PakoDbContext> _dbContexts = new();
    private readonly ActionTokenService _actionTokenService = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var db in _dbContexts) await PostgresTestDatabase.ReturnAsync(db);
    }

    private static JournalEntriesController NewController(PakoDbContext db)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, TestUserId.ToString()) }, "TestAuth"));

        return new JournalEntriesController(db, new NumberSeriesService(db), new NullStringLocalizer<ErrorMessages>(), new ExportLabels(new NullStringLocalizer<ErrorMessages>()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
        };
    }

    private string MakeActionToken(Guid companyId) =>
        _actionTokenService.GenerateToken(TestUserId, companyId, "create-journal-entry").Token;

    private async Task<(PakoDbContext Db, Guid CompanyId, Guid JournalId, Guid AccountAId, Guid AccountBId)> SeedAsync()
    {
        var db = await PostgresTestDatabase.CreateAsync();
        _dbContexts.Add(db);
        var company = new Company { Id = Guid.NewGuid(), Name = "Test Co" };
        var journal = new Journal { Id = Guid.NewGuid(), CompanyId = company.Id, Type = JournalType.General, Code = "GEN", Name = "General", SequencePrefix = "GEN", SequenceNextNumber = 1, SequencePadding = 4 };
        var accountA = new Account { Id = Guid.NewGuid(), CompanyId = company.Id, Code = "1000", Name = "Cash", AccountType = AccountType.Cash, IsPostable = true };
        var accountB = new Account { Id = Guid.NewGuid(), CompanyId = company.Id, Code = "3000", Name = "Capital", AccountType = AccountType.Equity, IsPostable = true };

        db.Companies.Add(company);
        db.Journals.Add(journal);
        db.Accounts.AddRange(accountA, accountB);
        await db.SaveChangesAsync();

        return (db, company.Id, journal.Id, accountA.Id, accountB.Id);
    }

    // Client request 2026-11-24: the debit/credit totals under the journal entry list.
    [Fact]
    public async Task ListTotals_SumTheFilteredEntries()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var controller = NewController(db);
        async Task CreateAsync(DateOnly date, decimal amount)
        {
            var request = new CreateJournalEntryRequest(journalId, date, null, new List<CreateJournalEntryLineRequest>
            {
                new(accountAId, null, amount, 0m, null),
                new(accountBId, null, 0m, amount, null)
            });
            Assert.IsType<ObjectResult>((await controller.Create(companyId, request, _actionTokenService, MakeActionToken(companyId))).Result);
        }

        await CreateAsync(new DateOnly(2026, 8, 26), 100m);
        await CreateAsync(new DateOnly(2026, 9, 2), 40.5m);

        var all = (JournalListTotalsResponse)Assert.IsType<OkObjectResult>((await controller.ListTotals(companyId)).Result).Value!;
        Assert.Equal(new JournalListTotalsResponse(2, 140.5m, 140.5m), all);
        var september = (JournalListTotalsResponse)Assert.IsType<OkObjectResult>(
            (await controller.ListTotals(companyId, from: new DateOnly(2026, 9, 1), to: new DateOnly(2026, 9, 30))).Result).Value!;
        Assert.Equal(new JournalListTotalsResponse(1, 40.5m, 40.5m), september);
        var posted = (JournalListTotalsResponse)Assert.IsType<OkObjectResult>((await controller.ListTotals(companyId, state: "Posted")).Result).Value!;
        Assert.Equal(0, posted.Count);
    }

    [Fact]
    public async Task Create_AmountExceedingNumericCapacity_RejectedWithBadRequest()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var controller = NewController(db);

        var request = new CreateJournalEntryRequest(journalId, new DateOnly(2026, 8, 26), null, new List<CreateJournalEntryLineRequest>
        {
            new(accountAId, null, 99999999999999999.99m, 0m, null),
            new(accountBId, null, 0m, 99999999999999999.99m, null)
        });

        var result = await controller.Create(companyId, request, _actionTokenService, MakeActionToken(companyId));

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Create_AmountWithinNumericCapacity_Succeeds()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var controller = NewController(db);

        var request = new CreateJournalEntryRequest(journalId, new DateOnly(2026, 8, 26), null, new List<CreateJournalEntryLineRequest>
        {
            new(accountAId, null, 100m, 0m, null),
            new(accountBId, null, 0m, 100m, null)
        });

        var result = await controller.Create(companyId, request, _actionTokenService, MakeActionToken(companyId));

        Assert.IsType<ObjectResult>(result.Result);
    }

    [Fact]
    public async Task Post_ZeroLineEntry_RejectedWithBadRequest()
    {
        var (db, companyId, journalId, _, _) = await SeedAsync();
        var controller = NewController(db);

        var entry = new JournalEntry { Id = Guid.NewGuid(), CompanyId = companyId, JournalId = journalId, Date = new DateOnly(2026, 8, 26) };
        db.JournalEntries.Add(entry);
        await db.SaveChangesAsync();

        var result = await controller.Post(companyId, entry.Id);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Contains("no lines", badRequest.Value!.ToString());
    }

    // 60_Posting_Rules R02 (BLOCK).
    [Fact]
    public async Task Create_LineOnNonPostableAccount_Rejected()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var nonPostable = await db.Accounts.SingleAsync(a => a.Id == accountAId);
        nonPostable.IsPostable = false;
        await db.SaveChangesAsync();
        var controller = NewController(db);

        var request = new CreateJournalEntryRequest(journalId, new DateOnly(2026, 8, 26), null, new List<CreateJournalEntryLineRequest>
        {
            new(accountAId, null, 100m, 0m, null),
            new(accountBId, null, 0m, 100m, null)
        });

        var result = await controller.Create(companyId, request, _actionTokenService, MakeActionToken(companyId));

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Contains("not postable", badRequest.Value!.ToString());
    }

    // R26: a deactivated account keeps its history but takes no new manual postings.
    [Fact]
    public async Task Create_LineOnDeactivatedAccount_Rejected_R26()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var inactive = await db.Accounts.SingleAsync(a => a.Id == accountAId);
        inactive.IsActive = false;
        await db.SaveChangesAsync();
        var controller = NewController(db);

        var request = new CreateJournalEntryRequest(journalId, new DateOnly(2026, 8, 26), null, new List<CreateJournalEntryLineRequest>
        {
            new(accountAId, null, 100m, 0m, null),
            new(accountBId, null, 0m, 100m, null)
        });

        var result = await controller.Create(companyId, request, _actionTokenService, MakeActionToken(companyId));

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Contains("1000", badRequest.Value!.ToString());
        Assert.Empty(db.JournalEntries.Where(e => e.CompanyId == companyId));
    }

    // 60_Posting_Rules R04 (BLOCK) — control accounts reject manual postings.
    [Fact]
    public async Task Create_LineOnControlAccount_Rejected()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var control = await db.Accounts.SingleAsync(a => a.Id == accountAId);
        control.IsControl = true;
        await db.SaveChangesAsync();
        var controller = NewController(db);

        var request = new CreateJournalEntryRequest(journalId, new DateOnly(2026, 8, 26), null, new List<CreateJournalEntryLineRequest>
        {
            new(accountAId, null, 100m, 0m, null),
            new(accountBId, null, 0m, 100m, null)
        });

        var result = await controller.Create(companyId, request, _actionTokenService, MakeActionToken(companyId));

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Contains("control account", badRequest.Value!.ToString());
    }

    // 60_Posting_Rules R05 (BLOCK) — 304100 Current Year Profit/Loss is system-computed.
    [Fact]
    public async Task Create_LineOnCurrentYearProfitLossAccount_Rejected()
    {
        var (db, companyId, journalId, _, accountBId) = await SeedAsync();
        var systemComputed = new Account { Id = Guid.NewGuid(), CompanyId = companyId, Code = "304100", Name = "Current Year Profit/Loss", AccountType = AccountType.CurrentYearEarnings, IsPostable = true };
        db.Accounts.Add(systemComputed);
        await db.SaveChangesAsync();
        var controller = NewController(db);

        var request = new CreateJournalEntryRequest(journalId, new DateOnly(2026, 8, 26), null, new List<CreateJournalEntryLineRequest>
        {
            new(systemComputed.Id, null, 100m, 0m, null),
            new(accountBId, null, 0m, 100m, null)
        });

        var result = await controller.Create(companyId, request, _actionTokenService, MakeActionToken(companyId));

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Contains("system-computed", badRequest.Value!.ToString());
    }

    // R03 is no longer enforced on manual entries: the Partner subledger tag on non-control
    // accounts is informational metadata (for reports), not a hard requirement. Control accounts
    // where partner IS mandatory are already blocked by R04.
    [Fact]
    public async Task Create_PartnerSubledgerNonControlAccountWithNoPartnerId_Succeeds()
    {
        var (db, companyId, journalId, _, accountBId) = await SeedAsync();
        var partnerSubledger = new Account { Id = Guid.NewGuid(), CompanyId = companyId, Code = "1200", Name = "Receivable", AccountType = AccountType.Receivable, IsPostable = true, Subledger = SubledgerType.Partner };
        db.Accounts.Add(partnerSubledger);
        await db.SaveChangesAsync();
        var controller = NewController(db);

        var request = new CreateJournalEntryRequest(journalId, new DateOnly(2026, 8, 26), null, new List<CreateJournalEntryLineRequest>
        {
            new(partnerSubledger.Id, null, 100m, 0m, null),
            new(accountBId, null, 0m, 100m, null)
        });

        var result = await controller.Create(companyId, request, _actionTokenService, MakeActionToken(companyId));

        Assert.Equal(201, ((ObjectResult)result.Result!).StatusCode);
    }

    [Fact]
    public async Task Create_PartnerSubledgerAccountWithPartnerId_Accepted()
    {
        var (db, companyId, journalId, _, accountBId) = await SeedAsync();
        var partnerSubledger = new Account { Id = Guid.NewGuid(), CompanyId = companyId, Code = "1200", Name = "Receivable", AccountType = AccountType.Receivable, IsPostable = true, Subledger = SubledgerType.Partner };
        db.Accounts.Add(partnerSubledger);
        await db.SaveChangesAsync();
        var controller = NewController(db);

        var request = new CreateJournalEntryRequest(journalId, new DateOnly(2026, 8, 26), null, new List<CreateJournalEntryLineRequest>
        {
            new(partnerSubledger.Id, Guid.NewGuid(), 100m, 0m, null),
            new(accountBId, null, 0m, 100m, null)
        });

        var result = await controller.Create(companyId, request, _actionTokenService, MakeActionToken(companyId));

        Assert.Equal(201, ((ObjectResult)result.Result!).StatusCode);
    }

    // B14: AnalyticDistribution round-trips through the API — the Create response carries it back
    // immediately, and a fresh List call (there is no single-entry GET) proves it was actually
    // persisted, not just echoed from the request.
    [Fact]
    public async Task Create_WithAnalyticDistribution_RoundTripsThroughCreateAndList()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var controller = NewController(db);
        var costCenterA = Guid.NewGuid();
        var costCenterB = Guid.NewGuid();
        var distribution = new Dictionary<Guid, decimal> { [costCenterA] = 60m, [costCenterB] = 40m };

        var request = new CreateJournalEntryRequest(journalId, new DateOnly(2026, 8, 26), null, new List<CreateJournalEntryLineRequest>
        {
            new(accountAId, null, 100m, 0m, null, distribution),
            new(accountBId, null, 0m, 100m, null)
        });

        var created = await controller.Create(companyId, request, _actionTokenService, MakeActionToken(companyId));
        var createdEntry = Assert.IsType<JournalEntryResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        var createdLine = createdEntry.Lines.Single(l => l.AccountId == accountAId);
        Assert.NotNull(createdLine.AnalyticDistribution);
        Assert.Equal(60m, createdLine.AnalyticDistribution![costCenterA]);
        Assert.Equal(40m, createdLine.AnalyticDistribution[costCenterB]);
        Assert.Null(createdEntry.Lines.Single(l => l.AccountId == accountBId).AnalyticDistribution);

        var listed = await controller.List(companyId);
        var listedEntry = Assert.IsType<List<JournalEntryResponse>>(Assert.IsType<OkObjectResult>(listed.Result).Value)
            .Single(e => e.Id == createdEntry.Id);
        var listedLine = listedEntry.Lines.Single(l => l.AccountId == accountAId);
        Assert.NotNull(listedLine.AnalyticDistribution);
        Assert.Equal(60m, listedLine.AnalyticDistribution![costCenterA]);
        Assert.Equal(40m, listedLine.AnalyticDistribution[costCenterB]);
    }

    // R23: JournalEntry.SequenceNumber, gapless/monotonic per journal, same pattern as invoice
    // numbering. Also verifies R28's PostedByUserId gets set.
    [Fact]
    public async Task Post_AssignsGaplessMonotonicSequenceNumbersAndRecordsPostedByUserId()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var controller = NewController(db);

        var numbers = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var created = await controller.Create(companyId, new CreateJournalEntryRequest(
                journalId, new DateOnly(2026, 8, 26), null, new List<CreateJournalEntryLineRequest>
                {
                    new(accountAId, null, 100m, 0m, null),
                    new(accountBId, null, 0m, 100m, null)
                }), _actionTokenService, MakeActionToken(companyId));
            var entry = Assert.IsType<JournalEntryResponse>(Assert.IsType<ObjectResult>(created.Result).Value);

            var posted = await controller.Post(companyId, entry.Id);
            var response = Assert.IsType<JournalEntryResponse>(Assert.IsType<OkObjectResult>(posted.Result).Value);
            numbers.Add(response.SequenceNumber!);
        }

        // Manual journal entries now use NumberSeriesService (configurable format) instead of
        // JournalSequencer. Default pattern for JournalEntry is "URD-{seq:D6}".
        Assert.Equal(new[] { "URD-000001", "URD-000002", "URD-000003" }, numbers);

        var lastEntry = await db.JournalEntries.AsNoTracking().FirstAsync(e => e.SequenceNumber == "URD-000003");
        Assert.Equal(TestUserId, lastEntry.PostedByUserId);
    }

    [Fact]
    public async Task Create_NumbersTheDraftAtCreation_AndPostKeepsTheSameNumber()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var controller = NewController(db);

        async Task<JournalEntryResponse> CreateDraft() => Assert.IsType<JournalEntryResponse>(Assert.IsType<ObjectResult>((await controller.Create(companyId,
            new CreateJournalEntryRequest(journalId, new DateOnly(2026, 8, 26), null, new List<CreateJournalEntryLineRequest>
            {
                new(accountAId, null, 100m, 0m, null),
                new(accountBId, null, 0m, 100m, null)
            }), _actionTokenService, MakeActionToken(companyId))).Result).Value);

        var first = await CreateDraft();
        var second = await CreateDraft();
        Assert.Equal(("Draft", "URD-000001", "URD-000002"), (first.State, first.SequenceNumber, second.SequenceNumber));

        var posted = Assert.IsType<JournalEntryResponse>(Assert.IsType<OkObjectResult>((await controller.Post(companyId, second.Id)).Result).Value);
        Assert.Equal("URD-000002", posted.SequenceNumber);
        var third = await CreateDraft();
        Assert.Equal("URD-000003", third.SequenceNumber);
    }

    [Fact]
    public async Task Post_NumbersALegacyDraftThatHasNoNumber()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var controller = NewController(db);
        var created = Assert.IsType<JournalEntryResponse>(Assert.IsType<ObjectResult>((await controller.Create(companyId,
            new CreateJournalEntryRequest(journalId, new DateOnly(2026, 8, 26), null, new List<CreateJournalEntryLineRequest>
            {
                new(accountAId, null, 100m, 0m, null),
                new(accountBId, null, 0m, 100m, null)
            }), _actionTokenService, MakeActionToken(companyId))).Result).Value);
        var row = await db.JournalEntries.FirstAsync(e => e.Id == created.Id);
        row.SequenceNumber = null;
        await db.SaveChangesAsync();

        var posted = Assert.IsType<JournalEntryResponse>(Assert.IsType<OkObjectResult>((await controller.Post(companyId, created.Id)).Result).Value);
        Assert.Equal("URD-000001", posted.SequenceNumber);
    }

    [Fact]
    public async Task Reverse_NumbersTheReversalFromTheSameSeries()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var controller = NewController(db);
        var created = Assert.IsType<JournalEntryResponse>(Assert.IsType<ObjectResult>((await controller.Create(companyId,
            new CreateJournalEntryRequest(journalId, new DateOnly(2026, 8, 26), "Original", new List<CreateJournalEntryLineRequest>
            {
                new(accountAId, null, 100m, 0m, null),
                new(accountBId, null, 0m, 100m, null)
            }), _actionTokenService, MakeActionToken(companyId))).Result).Value);
        await controller.Post(companyId, created.Id);

        var reversal = Assert.IsType<JournalEntryResponse>(Assert.IsType<ObjectResult>((await controller.Reverse(companyId, created.Id, new ReverseJournalEntryRequest(new DateOnly(2026, 8, 27)))).Result).Value);

        Assert.Equal(("URD-000001", "URD-000002"), (created.SequenceNumber, reversal.SequenceNumber));
    }

    // R16 (storno).
    [Fact]
    public async Task Reverse_PostedEntry_CreatesPostedMirrorAndCancelsOriginal()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, new CreateJournalEntryRequest(
            journalId, new DateOnly(2026, 8, 26), "Original", new List<CreateJournalEntryLineRequest>
            {
                new(accountAId, null, 100m, 0m, null),
                new(accountBId, null, 0m, 100m, null)
            }), _actionTokenService, MakeActionToken(companyId));
        var entry = Assert.IsType<JournalEntryResponse>(Assert.IsType<ObjectResult>(created.Result).Value);
        await controller.Post(companyId, entry.Id);

        var reversed = await controller.Reverse(companyId, entry.Id, new ReverseJournalEntryRequest(new DateOnly(2026, 8, 27)));

        var reversal = Assert.IsType<JournalEntryResponse>(Assert.IsType<ObjectResult>(reversed.Result).Value);
        Assert.Equal(201, ((ObjectResult)reversed.Result!).StatusCode);
        Assert.Equal("Posted", reversal.State);
        Assert.Equal(100m, reversal.Lines.Single(l => l.AccountId == accountAId).Credit);
        Assert.Equal(0m, reversal.Lines.Single(l => l.AccountId == accountAId).Debit);

        var original = await db.JournalEntries.AsNoTracking().FirstAsync(e => e.Id == entry.Id);
        Assert.Equal(JournalEntryState.Cancelled, original.State);

        var reversalEntity = await db.JournalEntries.AsNoTracking().FirstAsync(e => e.Id == reversal.Id);
        Assert.Equal(entry.Id, reversalEntity.SourceDocumentId);
    }

    // B14: AnalyticDistribution round-trips through the jsonb column (proves the converter +
    // value comparer are wired correctly, not just that the code compiles) across a real
    // Create -> Post -> Reverse flow, and the reversal's own copy keeps the same split. The
    // independent-dictionary-instance guarantee itself (Reverse() doesn't share the original
    // line's reference) is proven at the domain level, with no DB involved, by
    // JournalEntryPostingTests.Reverse_CopiesAnalyticDistribution_AsANewDictionaryInstance —
    // not repeated here by mutating a Posted line's dictionary in place, which
    // PakoDbContext.ValidateImmutability correctly refuses to save regardless of B14.
    [Fact]
    public async Task Reverse_CopiesAnalyticDistribution_ThroughRoundTrip()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var costCenterId = Guid.NewGuid();
        var controller = NewController(db);

        var created = await controller.Create(companyId, new CreateJournalEntryRequest(
            journalId, new DateOnly(2026, 8, 26), "Original", new List<CreateJournalEntryLineRequest>
            {
                new(accountAId, null, 100m, 0m, null),
                new(accountBId, null, 0m, 100m, null)
            }), _actionTokenService, MakeActionToken(companyId));
        var entry = Assert.IsType<JournalEntryResponse>(Assert.IsType<ObjectResult>(created.Result).Value);

        var trackedLine = await db.JournalEntryLines.SingleAsync(l => l.JournalEntryId == entry.Id && l.AccountId == accountAId);
        trackedLine.AnalyticDistribution = new Dictionary<Guid, decimal> { [costCenterId] = 60m, [Guid.NewGuid()] = 40m };
        await db.SaveChangesAsync();

        await controller.Post(companyId, entry.Id);
        var reversed = await controller.Reverse(companyId, entry.Id, new ReverseJournalEntryRequest(new DateOnly(2026, 8, 27)));
        var reversal = Assert.IsType<JournalEntryResponse>(Assert.IsType<ObjectResult>(reversed.Result).Value);

        var reversalLine = await db.JournalEntryLines.AsNoTracking()
            .SingleAsync(l => l.JournalEntryId == reversal.Id && l.AccountId == accountAId);
        Assert.NotNull(reversalLine.AnalyticDistribution);
        Assert.Equal(60m, reversalLine.AnalyticDistribution![costCenterId]);
        Assert.Equal(2, reversalLine.AnalyticDistribution.Count);

        var originalLineAfter = await db.JournalEntryLines.AsNoTracking().SingleAsync(l => l.Id == trackedLine.Id);
        Assert.Equal(60m, originalLineAfter.AnalyticDistribution![costCenterId]);
    }

    [Fact]
    public async Task Reverse_DraftEntry_Rejected()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, new CreateJournalEntryRequest(
            journalId, new DateOnly(2026, 8, 26), null, new List<CreateJournalEntryLineRequest>
            {
                new(accountAId, null, 100m, 0m, null),
                new(accountBId, null, 0m, 100m, null)
            }), _actionTokenService, MakeActionToken(companyId));
        var entry = Assert.IsType<JournalEntryResponse>(Assert.IsType<ObjectResult>(created.Result).Value);

        var result = await controller.Reverse(companyId, entry.Id, new ReverseJournalEntryRequest(new DateOnly(2026, 8, 27)));

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Contains("only Posted entries can be reversed", badRequest.Value!.ToString());
    }

    // B11: the export resolves account code/name and partner name itself rather than reusing
    // JournalEntryResponse's raw ids — this proves the file it hands back actually carries those
    // readable identifiers, not just Guids.
    [Fact]
    public async Task Export_ReturnsXlsxWithAccountCodeAndAmounts()
    {
        var (db, companyId, journalId, accountAId, accountBId) = await SeedAsync();
        var controller = NewController(db);

        var created = await controller.Create(companyId, new CreateJournalEntryRequest(
            journalId, new DateOnly(2026, 8, 26), "Opening balance", new List<CreateJournalEntryLineRequest>
            {
                new(accountAId, null, 100m, 0m, "Cash in"),
                new(accountBId, null, 0m, 100m, "Capital contribution")
            }), _actionTokenService, MakeActionToken(companyId));
        var entry = Assert.IsType<JournalEntryResponse>(Assert.IsType<ObjectResult>(created.Result).Value);

        var result = await controller.Export(companyId, entry.Id);

        var fileResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileResult.ContentType);
        using var workbook = new ClosedXML.Excel.XLWorkbook(new MemoryStream(fileResult.FileContents));
        var sheet = workbook.Worksheet(1);
        Assert.Equal("Account Code", sheet.Cell(1, 1).GetString());

        // Line order isn't guaranteed by EF's Include, so match by account code instead of row.
        var dataRows = sheet.RowsUsed().Skip(1).ToList();
        var cashRow = dataRows.Single(r => r.Cell(1).GetString() == "1000");
        Assert.Equal(100m, cashRow.Cell(4).GetValue<decimal>());
        var capitalRow = dataRows.Single(r => r.Cell(1).GetString() == "3000");
        Assert.Equal(100m, capitalRow.Cell(5).GetValue<decimal>());
    }

    [Fact]
    public async Task Export_UnknownId_ReturnsNotFound()
    {
        var (db, companyId, _, _, _) = await SeedAsync();
        var controller = NewController(db);

        var result = await controller.Export(companyId, Guid.NewGuid());

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Get_EntryFromInvoice_ReturnsSourceDocumentWithLinesAndPartner()
    {
        var (db, companyId, journalId, _, _) = await SeedAsync();
        var partner = new Partner { Id = Guid.NewGuid(), CompanyId = companyId, Name = "Buyer SH.P.K.", IsCustomer = true };
        var invoice = new Pako.Domain.Invoicing.Invoice
        {
            Id = Guid.NewGuid(), CompanyId = companyId, PartnerId = partner.Id, InvoiceNumber = "INV-0007",
            IssueDate = new DateOnly(2026, 8, 26), DueDate = new DateOnly(2026, 9, 25), InternalNotes = "Deliver Monday",
            Lines = { new Pako.Domain.Invoicing.InvoiceLine { Id = Guid.NewGuid(), Description = "Widgets", Quantity = 3m, UnitPrice = 10m, RevenueAccountId = Guid.NewGuid() } }
        };
        var entry = new JournalEntry
        {
            Id = Guid.NewGuid(), CompanyId = companyId, JournalId = journalId, Date = invoice.IssueDate,
            Remarks = "Memo text", SourceDocumentId = invoice.Id
        };
        db.Partners.Add(partner);
        db.Invoices.Add(invoice);
        db.JournalEntries.Add(entry);
        await db.SaveChangesAsync();

        var result = await NewController(db).Get(companyId, entry.Id);

        var detail = Assert.IsType<JournalEntryDetailResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal("Memo text", detail.Remarks);
        Assert.Equal("Invoice", detail.SourceKind);
        var source = Assert.IsType<JournalEntrySourceDocumentResponse>(detail.SourceDocument);
        Assert.Equal("INV-0007", source.DocumentNumber);
        Assert.Equal("Buyer SH.P.K.", source.PartnerName);
        Assert.Equal("Deliver Monday", source.Notes);
        var line = Assert.Single(source.Lines);
        Assert.Equal("Widgets", line.Description);
        Assert.Equal(3m, line.Quantity);
        Assert.Equal(30m, source.GrossAmount);
    }

    [Fact]
    public async Task Get_ManualEntry_HasNoSourceDocument()
    {
        var (db, companyId, journalId, _, _) = await SeedAsync();
        var entry = new JournalEntry { Id = Guid.NewGuid(), CompanyId = companyId, JournalId = journalId, Date = new DateOnly(2026, 8, 26) };
        db.JournalEntries.Add(entry);
        await db.SaveChangesAsync();

        var detail = Assert.IsType<JournalEntryDetailResponse>(Assert.IsType<OkObjectResult>((await NewController(db).Get(companyId, entry.Id)).Result).Value);

        Assert.Equal("JournalEntry", detail.SourceKind);
        Assert.Null(detail.SourceDocument);
    }
}
