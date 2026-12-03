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

public class LedgerQaTests : QaFixture
{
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
}
