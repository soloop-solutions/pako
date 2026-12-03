using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Npgsql;
using Pako.Api;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Api.Services;
using Pako.Domain.Companies;
using Pako.Domain.Hr;
using Pako.Domain.Tax;
using Pako.Infrastructure;

namespace Pako.Api.Controllers;

[ApiController]
[Route("api/companies/{companyId:guid}/partners")]
[Authorize]
public class PartnersController : ControllerBase
{
    private readonly PakoDbContext _db;
    private readonly IStringLocalizer<ErrorMessages> _localizer;
    private readonly CompanyAccessContext _access;

    public PartnersController(PakoDbContext db, IStringLocalizer<ErrorMessages> localizer, CompanyAccessContext access)
    {
        _db = db;
        _localizer = localizer;
        _access = access;
    }

    // Reads stay AccessModule.None (every document form needs the partner picker) but are
    // partner-filtered: a partner-scoped staff user sees only their assigned partners.
    // TODO CFA-050: add pagination — this unbounded endpoint coexists with ListPaged below;
    // it is kept for dropdown/select pickers but should eventually be retired or capped.
    [HttpGet]
    [RequireCompanyAccess]
    public async Task<ActionResult<List<PartnerResponse>>> List(Guid companyId, [FromQuery] bool activeOnly = false)
    {
        var partners = await _db.Partners.AsNoTracking().VisibleTo(_access)
            .Where(p => p.CompanyId == companyId && (!activeOnly || p.IsActive))
            .OrderBy(p => EF.Functions.Collate(p.Name, "sq-x-icu")).ThenBy(p => p.Id)
            .ToListAsync();

        return Ok(partners.Select(ToResponse).ToList());
    }

    [HttpGet("paged")]
    [RequireCompanyAccess]
    public async Task<ActionResult<PaginatedResponse<PartnerResponse>>> ListPaged(
        Guid companyId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? search = null,
        [FromQuery] string? role = null,
        [FromQuery] string? sort = null,
        [FromQuery] bool includeArchived = false)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var query = _db.Partners.AsNoTracking().VisibleTo(_access)
            .Where(p => p.CompanyId == companyId && (includeArchived || p.IsActive));

        if (string.Equals(role, "customer", StringComparison.OrdinalIgnoreCase)) query = query.Where(p => p.IsCustomer);
        else if (string.Equals(role, "vendor", StringComparison.OrdinalIgnoreCase)) query = query.Where(p => p.IsVendor);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            var pattern = LikePattern.Contains(term);
            query = query.Where(p =>
                EF.Functions.ILike(p.Name, pattern, LikePattern.EscapeChar) ||
                (p.TaxNumber != null && EF.Functions.ILike(p.TaxNumber, pattern, LikePattern.EscapeChar)) ||
                (p.FiscalNumber != null && EF.Functions.ILike(p.FiscalNumber, pattern, LikePattern.EscapeChar)));
        }

        var descending = sort is not null && sort.StartsWith('-');
        var sortField = descending ? sort![1..] : sort;
        // TASK-023: default to newest-first; user can switch to alphabetical via column header.
        var defaultDescending = sort is null;
        query = (sortField?.ToLowerInvariant() switch
        {
            "name" => descending ? query.OrderByDescending(p => EF.Functions.Collate(p.Name, "sq-x-icu")) : query.OrderBy(p => EF.Functions.Collate(p.Name, "sq-x-icu")),
            "taxnumber" => descending ? query.OrderByDescending(p => p.TaxNumber) : query.OrderBy(p => p.TaxNumber),
            _ => defaultDescending ? query.OrderByDescending(p => p.CreatedAt) : query.OrderBy(p => p.CreatedAt)
        }).ThenBy(p => p.Id);

        var total = await query.CountAsync();
        var partners = await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();

        return Ok(new PaginatedResponse<PartnerResponse>(partners.Select(ToResponse).ToList(), total, page, pageSize));
    }

    [HttpGet("{partnerId:guid}")]
    [RequireCompanyAccess]
    public async Task<ActionResult<PartnerResponse>> Get(Guid companyId, Guid partnerId)
    {
        var partner = await _db.Partners.AsNoTracking().VisibleTo(_access)
            .FirstOrDefaultAsync(p => p.Id == partnerId && p.CompanyId == companyId);

        if (partner is null) return NotFound();
        return Ok(ToResponse(partner));
    }

    [HttpPost]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Partners)]
    [ProducesResponseType(typeof(PartnerResponse), StatusCodes.Status201Created)]
    public async Task<ActionResult<PartnerResponse>> Create(Guid companyId, CreatePartnerRequest request)
    {
        var validationError = ValidateRolesAndVat(request.IsCustomer, request.IsVendor, request.IsVatRegistered, request.VatNumber)
            ?? ValidateIdentifiers(request.TaxNumber, request.FiscalNumber)
            ?? await ValidateAsync(companyId, request.Name, request.TaxNumber, request.FiscalNumber, request.ReceivableAccountId, request.PayableAccountId, request.CreditLimit)
            ?? await ValidateSalesTermsAsync(companyId, request.PriceListId, request.OverdueBlockDays)
            ?? await ValidateLineDefaultsAsync(companyId, request.DefaultSaleTaxDefinitionId, request.DefaultPurchaseTaxDefinitionId, request.DefaultExpenseAccountId, request.DefaultRevenueAccountId)
            ?? ValidateContact(request.Email, request.Phone, request.ContactPerson, request.StreetAddress, request.City, request.PostalCode, request.Country);
        if (validationError is not null) return validationError;

        var partner = new Partner
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            Name = request.Name,
            TaxNumber = request.TaxNumber?.Trim(),
            IsCustomer = request.IsCustomer,
            IsVendor = request.IsVendor,
            FiscalNumber = request.FiscalNumber,
            IsVatRegistered = request.IsVatRegistered,
            VatNumber = request.IsVatRegistered ? (string.IsNullOrWhiteSpace(request.VatNumber) ? null : request.VatNumber.Trim()) : null,
            ReceivableAccountId = request.ReceivableAccountId,
            PayableAccountId = request.PayableAccountId,
            PaymentTermDays = request.PaymentTermDays,
            CreditLimit = request.CreditLimit,
            PriceListId = request.PriceListId,
            PriceTier = request.PriceTier ?? PriceTier.Retail,
            DefaultSaleTaxDefinitionId = request.DefaultSaleTaxDefinitionId,
            DefaultPurchaseTaxDefinitionId = request.DefaultPurchaseTaxDefinitionId,
            DefaultExpenseAccountId = request.DefaultExpenseAccountId,
            DefaultRevenueAccountId = request.DefaultRevenueAccountId,
            OverdueBlockDays = request.OverdueBlockDays,
            Email = Clean(request.Email),
            Phone = Clean(request.Phone),
            ContactPerson = Clean(request.ContactPerson),
            StreetAddress = Clean(request.StreetAddress),
            City = Clean(request.City),
            PostalCode = Clean(request.PostalCode),
            Country = Clean(request.Country)
        };

        _db.Partners.Add(partner);

        // A partner-scoped user would otherwise create a partner they can't see (or invoice)
        // afterwards — the creator is assigned to it in the same SaveChanges.
        if (_access.IsPartnerRestricted && _access.EmployeeId is { } employeeId)
        {
            _db.EmployeePartnerAssignments.Add(new EmployeePartnerAssignment
            {
                Id = Guid.NewGuid(),
                CompanyId = companyId,
                EmployeeId = employeeId,
                PartnerId = partner.Id
            });
        }

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (IsTaxNumberUniqueViolation(ex))
        {
            return Conflict(_localizer["PartnerTaxNumberAlreadyExists"].Value);
        }

        return StatusCode(StatusCodes.Status201Created, ToResponse(partner));
    }

    [HttpPut("{partnerId:guid}")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Partners)]
    public async Task<ActionResult<PartnerResponse>> Update(Guid companyId, Guid partnerId, UpdatePartnerRequest request)
    {
        var partner = await _db.Partners.VisibleTo(_access).FirstOrDefaultAsync(p => p.Id == partnerId && p.CompanyId == companyId);
        if (partner is null) return NotFound();

        var validationError = ValidateRolesAndVat(request.IsCustomer, request.IsVendor, request.IsVatRegistered, request.VatNumber)
            ?? ValidateIdentifiers(request.TaxNumber, request.FiscalNumber)
            ?? await ValidateAsync(companyId, request.Name, request.TaxNumber, request.FiscalNumber, request.ReceivableAccountId, request.PayableAccountId, request.CreditLimit, partnerId)
            ?? await ValidateSalesTermsAsync(companyId, request.PriceListId, request.OverdueBlockDays)
            ?? await ValidateLineDefaultsAsync(companyId, request.DefaultSaleTaxDefinitionId, request.DefaultPurchaseTaxDefinitionId, request.DefaultExpenseAccountId, request.DefaultRevenueAccountId)
            ?? ValidateContact(request.Email, request.Phone, request.ContactPerson, request.StreetAddress, request.City, request.PostalCode, request.Country);
        if (validationError is not null) return validationError;

        if (request.RowVersion is { } expectedVersion)
        {
            _db.Entry(partner).Property(p => p.RowVersion).OriginalValue = expectedVersion;
        }

        partner.Name = request.Name;
        partner.TaxNumber = request.TaxNumber?.Trim();
        partner.IsCustomer = request.IsCustomer;
        partner.IsVendor = request.IsVendor;
        partner.FiscalNumber = request.FiscalNumber;
        partner.IsVatRegistered = request.IsVatRegistered;
        partner.VatNumber = request.IsVatRegistered ? (string.IsNullOrWhiteSpace(request.VatNumber) ? null : request.VatNumber.Trim()) : null;
        partner.ReceivableAccountId = request.ReceivableAccountId;
        partner.PayableAccountId = request.PayableAccountId;
        partner.PaymentTermDays = request.PaymentTermDays;
        partner.CreditLimit = request.CreditLimit;
        partner.PriceListId = request.PriceListId;
        partner.PriceTier = request.PriceTier ?? PriceTier.Retail;
        partner.DefaultSaleTaxDefinitionId = request.DefaultSaleTaxDefinitionId;
        partner.DefaultPurchaseTaxDefinitionId = request.DefaultPurchaseTaxDefinitionId;
        partner.DefaultExpenseAccountId = request.DefaultExpenseAccountId;
        partner.DefaultRevenueAccountId = request.DefaultRevenueAccountId;
        partner.OverdueBlockDays = request.OverdueBlockDays;
        partner.Email = Clean(request.Email);
        partner.Phone = Clean(request.Phone);
        partner.ContactPerson = Clean(request.ContactPerson);
        partner.StreetAddress = Clean(request.StreetAddress);
        partner.City = Clean(request.City);
        partner.PostalCode = Clean(request.PostalCode);
        partner.Country = Clean(request.Country);

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (IsTaxNumberUniqueViolation(ex))
        {
            return Conflict(_localizer["PartnerTaxNumberAlreadyExists"].Value);
        }
        return Ok(ToResponse(partner));
    }

    [HttpPost("{partnerId:guid}/archive", Name = "ArchivePartner")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Partners)]
    public async Task<ActionResult<PartnerResponse>> Archive(Guid companyId, Guid partnerId)
    {
        var partner = await _db.Partners.VisibleTo(_access).FirstOrDefaultAsync(p => p.Id == partnerId && p.CompanyId == companyId);
        if (partner is null) return NotFound();
        partner.IsActive = false;
        await _db.SaveChangesAsync();
        return Ok(ToResponse(partner));
    }

    [HttpPost("{partnerId:guid}/unarchive", Name = "UnarchivePartner")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Partners)]
    public async Task<ActionResult<PartnerResponse>> Unarchive(Guid companyId, Guid partnerId)
    {
        var partner = await _db.Partners.VisibleTo(_access).FirstOrDefaultAsync(p => p.Id == partnerId && p.CompanyId == companyId);
        if (partner is null) return NotFound();
        partner.IsActive = true;
        await _db.SaveChangesAsync();
        return Ok(ToResponse(partner));
    }

    [HttpDelete("{partnerId:guid}", Name = "DeletePartner")]
    [RequireCompanyAccess(writeAccess: true, module: AccessModule.Partners)]
    public async Task<ActionResult> Delete(Guid companyId, Guid partnerId)
    {
        var partner = await _db.Partners.VisibleTo(_access).FirstOrDefaultAsync(p => p.Id == partnerId && p.CompanyId == companyId);
        if (partner is null) return NotFound();

        if (partner.EmployeeId is not null || await IsInUseAsync(companyId, partnerId))
            return Conflict(_localizer["PartnerInUse"].Value);

        _db.Partners.Remove(partner);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
            return Conflict(_localizer["PartnerInUse"].Value);
        }
        return NoContent();
    }

    private async Task<bool> IsInUseAsync(Guid companyId, Guid partnerId) =>
        await _db.Invoices.AnyAsync(i => i.CompanyId == companyId && i.PartnerId == partnerId)
        || await _db.Bills.AnyAsync(b => b.CompanyId == companyId && b.PartnerId == partnerId)
        || await _db.JournalEntryLines.AnyAsync(l => l.PartnerId == partnerId && l.JournalEntry!.CompanyId == companyId)
        || await _db.Payments.AnyAsync(p => p.CompanyId == companyId && p.PartnerId == partnerId)
        || await _db.SalesOrders.AnyAsync(o => o.CompanyId == companyId && o.PartnerId == partnerId)
        || await _db.PurchaseOrders.AnyAsync(o => o.CompanyId == companyId && o.PartnerId == partnerId)
        || await _db.StockDocuments.AnyAsync(d => d.CompanyId == companyId && d.PartnerId == partnerId);

    [HttpGet("{partnerId:guid}/credit-exposure")]
    [RequireCompanyAccess]
    public async Task<ActionResult<CreditExposureResponse>> CreditExposure(Guid companyId, Guid partnerId)
    {
        var partner = await _db.Partners.AsNoTracking().VisibleTo(_access)
            .FirstOrDefaultAsync(p => p.Id == partnerId && p.CompanyId == companyId);
        if (partner is null) return NotFound();

        var defaults = await _db.CompanyAccountDefaults.AsNoTracking()
            .FirstOrDefaultAsync(d => d.CompanyId == companyId);
        var receivableAccountId = partner.ReceivableAccountId ?? defaults?.ReceivableAccountId ?? Guid.Empty;

        var outstanding = await _db.JournalEntryLines.AsNoTracking()
            .Include(l => l.JournalEntry)
            .Where(l => l.JournalEntry!.CompanyId == companyId
                && l.JournalEntry.State != Domain.Ledger.JournalEntryState.Draft
                && l.AccountId == receivableAccountId
                && l.PartnerId == partnerId)
            .SumAsync(l => l.Debit - l.Credit);
        if (outstanding < 0) outstanding = 0;

        decimal? available = partner.CreditLimit.HasValue ? partner.CreditLimit.Value - outstanding : null;

        return Ok(new CreditExposureResponse(partner.CreditLimit, outstanding, available));
    }

    private async Task<ActionResult?> ValidateAsync(Guid companyId, string name, string? taxNumber, string? fiscalNumber,
        Guid? receivableAccountId, Guid? payableAccountId, decimal? creditLimit = null, Guid? excludePartnerId = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest(_localizer["PartnerNameRequired"].Value);

        if (name.Trim().Length > 256)
            return BadRequest(string.Format(_localizer["FieldTooLong"].Value, "Name", 256));

        if (!string.IsNullOrWhiteSpace(taxNumber))
        {
            var normalizedTaxNumber = taxNumber.Trim();
            var duplicate = await _db.Partners.AsNoTracking()
                .Where(p => p.CompanyId == companyId
                         && p.TaxNumber == normalizedTaxNumber
                         && (excludePartnerId == null || p.Id != excludePartnerId))
                .Select(p => new { p.Id, p.Name })
                .FirstOrDefaultAsync();
            if (duplicate is not null)
            {
                var visible = await _db.Partners.AsNoTracking().VisibleTo(_access).AnyAsync(p => p.Id == duplicate.Id);
                return Conflict(visible
                    ? string.Format(_localizer["PartnerTaxNumberAlreadyRegisteredTo"].Value, normalizedTaxNumber, duplicate.Name)
                    : string.Format(_localizer["PartnerTaxNumberAlreadyRegistered"].Value, normalizedTaxNumber));
            }
        }

        if (fiscalNumber is { Length: > 64 })
            return BadRequest(_localizer["PartnerFiscalNumberTooLong"].Value);

        if (creditLimit is < 0)
            return BadRequest(_localizer["CreditLimitNegative"].Value);

        var accountIdsToCheck = new[] { receivableAccountId, payableAccountId }
            .Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
        if (accountIdsToCheck.Count > 0)
        {
            var validCount = await _db.Accounts.AsNoTracking()
                .Where(a => a.CompanyId == companyId && accountIdsToCheck.Contains(a.Id))
                .CountAsync();
            if (validCount != accountIdsToCheck.Count)
                return BadRequest(_localizer["PartnerControlAccountNotBelongToCompany"].Value);
        }

        return null;
    }

    // Client request 2026-11-23: the partner's line defaults must be the company's own, active tax
    // codes for the right side (sale / purchase) and active, non-control accounts (a control account
    // on a line breaks R04).
    private async Task<ActionResult?> ValidateLineDefaultsAsync(Guid companyId, Guid? saleTaxId, Guid? purchaseTaxId, Guid? expenseAccountId, Guid? revenueAccountId)
    {
        if (saleTaxId is { } saleId &&
            !await _db.TaxDefinitions.AsNoTracking().AnyAsync(t => t.Id == saleId && t.CompanyId == companyId && t.IsActive
                && (t.Scope == TaxScope.Sale || t.Scope == TaxScope.Both)))
            return BadRequest(_localizer["PartnerDefaultTaxInvalid"].Value);
        if (purchaseTaxId is { } purchaseId &&
            !await _db.TaxDefinitions.AsNoTracking().AnyAsync(t => t.Id == purchaseId && t.CompanyId == companyId && t.IsActive
                && (t.Scope == TaxScope.Purchase || t.Scope == TaxScope.Both)))
            return BadRequest(_localizer["PartnerDefaultTaxInvalid"].Value);

        foreach (var accountId in new[] { expenseAccountId, revenueAccountId })
        {
            if (accountId is not { } id) continue;
            var ok = await _db.Accounts.AsNoTracking()
                .AnyAsync(a => a.Id == id && a.CompanyId == companyId && a.IsActive && !a.IsControl);
            if (!ok) return BadRequest(_localizer["PartnerDefaultAccountInvalid"].Value);
        }
        return null;
    }

    // docs/POS_PLAN.md P6: a customer can only be given a customer price list.
    private async Task<ActionResult?> ValidateSalesTermsAsync(Guid companyId, Guid? priceListId, int? overdueBlockDays)
    {
        if (priceListId is { } listId && !await _db.PriceLists.AnyAsync(l => l.Id == listId && l.CompanyId == companyId && l.IsCustomerList))
            return BadRequest(_localizer["PartnerPriceListInvalid"].Value);
        if (overdueBlockDays is < 0 or > 3650)
            return BadRequest(_localizer["PartnerOverdueBlockDays"].Value);
        return null;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private ActionResult? ValidateContact(string? email, string? phone, string? contactPerson, string? street, string? city, string? postalCode, string? country)
    {
        if (Clean(email) is { } e && (e.Length > 256 || !e.Contains('@') || e.StartsWith('@') || e.EndsWith('@') || e.Contains(' ')))
            return BadRequest(_localizer["PartnerEmailInvalid"].Value);
        if (Clean(phone)?.Length > 50 || Clean(contactPerson)?.Length > 256 || Clean(street)?.Length > 512
            || Clean(city)?.Length > 128 || Clean(postalCode)?.Length > 32 || Clean(country)?.Length > 100)
            return BadRequest(_localizer["PartnerContactFieldTooLong"].Value);
        return null;
    }

    private static bool IsTaxNumberUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_partners_CompanyId_TaxNumber_Unique" };

    private static PartnerResponse ToResponse(Partner p) => new(
        p.Id, p.Name, p.TaxNumber, p.IsCustomer, p.IsVendor, p.FiscalNumber, p.IsVatRegistered,
        p.ReceivableAccountId, p.PayableAccountId, p.PaymentTermDays, p.CreditLimit, p.PriceListId, p.OverdueBlockDays,
        p.Email, p.Phone, p.ContactPerson, p.StreetAddress, p.City, p.PostalCode, p.Country, p.PriceTier,
        p.DefaultSaleTaxDefinitionId, p.DefaultPurchaseTaxDefinitionId, p.DefaultExpenseAccountId, p.DefaultRevenueAccountId,
        p.VatNumber, p.IsActive, p.RowVersion);

    // Client request 2026-11-23: customers and suppliers are separate records — a partner is one or
    // the other, never both — and a VAT-registered partner must carry its VAT number.
    private ActionResult? ValidateRolesAndVat(bool isCustomer, bool isVendor, bool isVatRegistered, string? vatNumber)
    {
        if (isCustomer && isVendor)
            return BadRequest(_localizer["PartnerSingleRoleRequired"].Value);
        if (!isCustomer && !isVendor)
            return BadRequest(_localizer["PartnerMustBeCustomerOrVendor"].Value);
        if (isVatRegistered && !string.IsNullOrWhiteSpace(vatNumber) && !IsDigits(vatNumber.Trim(), 9))
            return BadRequest(_localizer["PartnerVatNumberInvalid"].Value);
        return null;
    }

    private ActionResult? ValidateIdentifiers(string? taxNumber, string? fiscalNumber)
    {
        if (!string.IsNullOrWhiteSpace(taxNumber) && !IsDigits(taxNumber.Trim(), 9))
            return BadRequest(_localizer["PartnerTaxNumberInvalid"].Value);
        if (!string.IsNullOrWhiteSpace(fiscalNumber) && !IsDigits(fiscalNumber.Trim(), 9, 10))
            return BadRequest(_localizer["PartnerFiscalNumberInvalid"].Value);
        return null;
    }

    private static bool IsDigits(string value, params int[] lengths) =>
        lengths.Contains(value.Length) && value.All(char.IsAsciiDigit);

    // J15: the partner's account statement. Readable by anyone who can see the partner — including
    // partner-restricted staff for their assigned partners, who get 404 for any other partner.
    [HttpGet("{id:guid}/statement", Name = "GetPartnerStatement")]
    [RequireCompanyAccess(module: AccessModule.Partners)]
    public async Task<ActionResult<PartnerStatementResponse>> Statement(
        Guid companyId, Guid id, [FromQuery] DateOnly from, [FromQuery] DateOnly to, [FromServices] PartnerStatementService statements)
    {
        if (!_access.CanSeePartner(id) || to < from) return NotFound();
        var statement = await statements.StatementAsync(companyId, id, from, to);
        return statement is null ? NotFound() : Ok(statement);
    }
}
