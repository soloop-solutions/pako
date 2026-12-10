using Microsoft.EntityFrameworkCore;
using Pako.Domain.Companies;
using Pako.Domain.Ledger;
using Pako.Domain.Tax;
using Pako.Infrastructure;

namespace Pako.Tests;

/// <summary>
/// Composable builder that reduces the ~60 lines of repeated seed setup across integration tests.
/// Each With* method is additive and idempotent; Build() calls SaveChangesAsync once.
/// </summary>
internal sealed class TestSeedBuilder
{
    private readonly PakoDbContext _db;

    public Guid CompanyId { get; } = Guid.NewGuid();
    public Guid CashAccountId { get; } = Guid.NewGuid();
    public Guid ReceivableAccountId { get; } = Guid.NewGuid();
    public Guid PayableAccountId { get; } = Guid.NewGuid();
    public Guid RevenueAccountId { get; } = Guid.NewGuid();
    public Guid ExpenseAccountId { get; } = Guid.NewGuid();
    public Guid DepositsAccountId { get; } = Guid.NewGuid();
    public Guid PartnerId { get; private set; }

    private bool _hasCompany, _hasAccounts, _hasJournals, _hasDefaults, _hasPartner;
    private bool _isVatRegistered;
    private bool _partnerIsCustomer = true;
    private string _partnerName = "Acme";

    public TestSeedBuilder(PakoDbContext db) => _db = db;

    public TestSeedBuilder WithCompany(bool vatRegistered = false)
    {
        _isVatRegistered = vatRegistered;
        _hasCompany = true;
        return this;
    }

    public TestSeedBuilder WithStandardAccounts()
    {
        _hasAccounts = true;
        return this;
    }

    public TestSeedBuilder WithJournals()
    {
        _hasJournals = true;
        return this;
    }

    public TestSeedBuilder WithDefaults()
    {
        _hasDefaults = true;
        return this;
    }

    public TestSeedBuilder WithPartner(bool isCustomer = true, bool isVendor = false, string name = "Acme")
    {
        _hasPartner = true;
        _partnerIsCustomer = isCustomer;
        _partnerName = name;
        PartnerId = Guid.NewGuid();
        return this;
    }

    /// <summary>
    /// Shorthand: company + standard accounts + journals + defaults + a customer partner.
    /// Covers the most common test seed pattern.
    /// </summary>
    public TestSeedBuilder WithFullInvoiceSetup(bool vatRegistered = false) =>
        WithCompany(vatRegistered).WithStandardAccounts().WithJournals().WithDefaults().WithPartner();

    /// <summary>
    /// Shorthand: company + standard accounts + journals + defaults + a vendor partner.
    /// Covers the most common bill test seed pattern.
    /// </summary>
    public TestSeedBuilder WithFullBillSetup(bool vatRegistered = false) =>
        WithCompany(vatRegistered).WithStandardAccounts().WithJournals().WithDefaults()
            .WithPartner(isCustomer: false, isVendor: true, name: "Vendor Inc");

    public async Task BuildAsync()
    {
        if (_hasCompany)
        {
            _db.Companies.Add(new Company { Id = CompanyId, Name = "Test Co", IsVatRegistered = _isVatRegistered });
        }

        if (_hasAccounts)
        {
            _db.Accounts.AddRange(
                new Account { Id = CashAccountId, CompanyId = CompanyId, Code = "1000", Name = "Cash", AccountType = AccountType.Cash, AccountSubType = AccountSubType.Cash },
                new Account { Id = ReceivableAccountId, CompanyId = CompanyId, Code = "1200", Name = "Accounts Receivable", AccountType = AccountType.Receivable, AccountSubType = AccountSubType.Receivable },
                new Account { Id = PayableAccountId, CompanyId = CompanyId, Code = "2000", Name = "Accounts Payable", AccountType = AccountType.Payable, AccountSubType = AccountSubType.Payable },
                new Account { Id = RevenueAccountId, CompanyId = CompanyId, Code = "4000", Name = "Revenue", AccountType = AccountType.Income },
                new Account { Id = Guid.NewGuid(), CompanyId = CompanyId, Code = "4001", Name = "Other Revenue", AccountType = AccountType.Income },
                new Account { Id = ExpenseAccountId, CompanyId = CompanyId, Code = "6000", Name = "Expenses", AccountType = AccountType.Expense },
                new Account { Id = Guid.NewGuid(), CompanyId = CompanyId, Code = "2100", Name = "VAT Payable", AccountType = AccountType.CurrentLiability },
                new Account { Id = DepositsAccountId, CompanyId = CompanyId, Code = "2500", Name = "Customer Deposits", AccountType = AccountType.CurrentLiability }
            );
        }

        if (_hasJournals)
        {
            _db.Journals.AddRange(
                new Journal { Id = Guid.NewGuid(), CompanyId = CompanyId, Type = JournalType.General, Code = "GEN", Name = "General", SequencePrefix = "GEN", SequenceNextNumber = 1, SequencePadding = 4 },
                new Journal { Id = Guid.NewGuid(), CompanyId = CompanyId, Type = JournalType.Sale, Code = "SAL", Name = "Sales", SequencePrefix = "SAL", SequenceNextNumber = 1, SequencePadding = 4 },
                new Journal { Id = Guid.NewGuid(), CompanyId = CompanyId, Type = JournalType.Purchase, Code = "PUR", Name = "Purchases", SequencePrefix = "PUR", SequenceNextNumber = 1, SequencePadding = 4 },
                new Journal { Id = Guid.NewGuid(), CompanyId = CompanyId, Type = JournalType.Cash, Code = "CSH", Name = "Cash", SequencePrefix = "CSH", SequenceNextNumber = 1, SequencePadding = 4 },
                new Journal { Id = Guid.NewGuid(), CompanyId = CompanyId, Type = JournalType.Bank, Code = "BNK", Name = "Bank", SequencePrefix = "BNK", SequenceNextNumber = 1, SequencePadding = 4 }
            );
        }

        if (_hasDefaults)
        {
            _db.CompanyAccountDefaults.Add(new CompanyAccountDefaults
            {
                Id = Guid.NewGuid(),
                CompanyId = CompanyId,
                ReceivableAccountId = ReceivableAccountId,
                PayableAccountId = PayableAccountId,
                RevenueAccountId = RevenueAccountId,
                ExpenseAccountId = ExpenseAccountId,
                CustomerDepositsAccountId = DepositsAccountId
            });
        }

        if (_hasPartner)
        {
            _db.Partners.Add(new Partner
            {
                Id = PartnerId,
                CompanyId = CompanyId,
                Name = _partnerName,
                IsCustomer = _partnerIsCustomer,
                IsVendor = !_partnerIsCustomer
            });
        }

        await _db.SaveChangesAsync();
    }
}
