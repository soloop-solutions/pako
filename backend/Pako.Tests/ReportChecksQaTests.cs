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

public class ReportChecksQaTests : QaFixture
{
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
}
