using Microsoft.EntityFrameworkCore;
using Pako.Domain.Bills;
using Pako.Domain.Companies;
using Pako.Domain.Tax;
using Pako.Infrastructure;

namespace Pako.Tests;

// IAsyncLifetime: xUnit creates a fresh instance of this class per [Fact] and calls DisposeAsync
// after it finishes, which is what actually closes each test's dedicated Postgres connection —
// without it, connections pile up across the run and Postgres refuses new ones past max_connections.
public class BillImmutabilityTests : IAsyncLifetime
{
    private readonly List<PakoDbContext> _dbContexts = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var db in _dbContexts) await PostgresTestDatabase.ReturnAsync(db);
    }

    private async Task<(PakoDbContext Db, Bill Bill)> SeedPostedBill()
    {
        var db = await PostgresTestDatabase.CreateAsync();
        _dbContexts.Add(db);
        var company = new Company { Id = Guid.NewGuid(), Name = "Test Co" };
        var bill = new Bill
        {
            Id = Guid.NewGuid(),
            CompanyId = company.Id,
            PartnerId = Guid.NewGuid(),
            VendorReference = "SUPPLIER-INV-1",
            IssueDate = new DateOnly(2026, 8, 26),
            DueDate = new DateOnly(2026, 9, 25),
            Lines =
            {
                new BillLine
                {
                    Id = Guid.NewGuid(),
                    Description = "Office supplies",
                    Quantity = 1m,
                    UnitPrice = 100m,
                    ExpenseAccountId = Guid.NewGuid()
                }
            }
        };
        bill.Post(company, Guid.NewGuid(), Guid.NewGuid(), new TaxComputationService(), new Dictionary<Guid, TaxDefinition>(), Guid.NewGuid(), Guid.NewGuid());

        db.Companies.Add(company);
        db.Bills.Add(bill);
        await db.SaveChangesAsync();

        return (db, bill);
    }

    // A5 (v2 release): DueDate is no longer a valid "any field" example — it's the one field,
    // alongside InternalNotes, deliberately still editable on a Posted bill. PartnerId stands in
    // as a field that's genuinely still locked.
    [Fact]
    public async Task ModifyingPostedBill_Throws()
    {
        var (db, bill) = await SeedPostedBill();

        bill.PartnerId = Guid.NewGuid();

        await Assert.ThrowsAsync<PostedBillImmutableException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task DueDateChange_Succeeds()
    {
        var (db, bill) = await SeedPostedBill();

        bill.DueDate = bill.DueDate.AddDays(30);

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task InternalNotesChange_Succeeds()
    {
        var (db, bill) = await SeedPostedBill();

        bill.InternalNotes = "Called vendor, confirmed delivery.";

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ModifyingLineOfPostedBill_Throws()
    {
        var (db, bill) = await SeedPostedBill();

        bill.Lines[0].Description = "changed";

        await Assert.ThrowsAsync<PostedBillImmutableException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task DeletingPostedBill_Throws()
    {
        var (db, bill) = await SeedPostedBill();

        db.Bills.Remove(bill);

        await Assert.ThrowsAsync<PostedBillImmutableException>(() => db.SaveChangesAsync());
    }
}
