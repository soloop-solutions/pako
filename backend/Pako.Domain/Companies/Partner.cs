namespace Pako.Domain.Companies;

[Pako.Domain.Shared.Audited]
public class Partner
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? TaxNumber { get; set; }
    public bool IsCustomer { get; set; }
    public bool IsVendor { get; set; }

    // S0.3 (Sprint 0 registers, additive/inert): natural-person identifier, distinct from
    // TaxNumber (the business tax number) — Track B5's "with/without-VAT distinction" wiring.
    // R07 (PostingRuleValidator.ValidateVatCounterpartyTaxNumber): a VAT-registered partner must
    // have a TaxNumber; a non-VAT-registered partner (a natural person, typically) needs no identifier.
    public string? FiscalNumber { get; set; }
    public bool IsVatRegistered { get; set; }
    // Client request 2026-11-23: the partner's VAT number (Nr. i TVSH), distinct from the NUI
    // (TaxNumber). Required when the partner is VAT registered.
    public string? VatNumber { get; set; }

    // H13: set on the partner auto-created for an employee, which expense-claim bills are issued
    // to. Unique per company.
    public Guid? EmployeeId { get; set; }

    // B8: per-partner control account override. Null falls back to the company's own
    // ReceivableAccountId/PayableAccountId (CompanyAccountDefaults) — same "override wins,
    // company default otherwise" chain B6 established for Item's default accounts. Not validated
    // to be a Receivable/Payable-subledger account beyond belonging to the company: an accountant
    // may legitimately want a customer's balance on a different but still valid control account
    // (e.g. "Receivables — Related Parties"), and PostingRuleValidator's own R03/R04 checks still
    // apply at post time regardless of which account this resolves to.
    public Guid? ReceivableAccountId { get; set; }
    public Guid? PayableAccountId { get; set; }

    // B8: stored default that Invoice.Create falls back to when the request doesn't specify its
    // own PaymentTermDays — same fallback shape, not a DueDate auto-computation (DueDate stays a
    // required, independently-supplied field; nothing yet derives it from PaymentTermDays, per
    // Invoice.cs's own "feeds Track C6's aging report" comment).
    public int? PaymentTermDays { get; set; }

    // Client request 2026-11-23: what a document line takes when neither the line nor its item
    // (nor the item's category) says otherwise — the VAT code and revenue account on a customer's
    // invoices, the VAT code and expense account on a vendor's bills. Two VAT codes, because a
    // partner can be both and sale and purchase codes differ (S18 vs B18). Null = no partner default
    // (the company's own default applies).
    public Guid? DefaultSaleTaxDefinitionId { get; set; }
    public Guid? DefaultPurchaseTaxDefinitionId { get; set; }
    public Guid? DefaultExpenseAccountId { get; set; }
    public Guid? DefaultRevenueAccountId { get; set; }

    // B8: stored, inert data — same "field exists, feature doesn't yet" posture as
    // Item.DefaultInventoryAccountId. No document flow reads or enforces this yet; whether it's a
    // hard block or a soft warning, and at what point in the flow, is a product decision this task
    // doesn't answer.
    public decimal? CreditLimit { get => field; set => field = value is null ? null : Math.Round(value.Value, 2, MidpointRounding.AwayFromZero); }

    // docs/POS_PLAN.md P6: the customer's own price list (a customer list), used before the shop's
    // and the company's.
    public Guid? PriceListId { get; set; }

    // Which item price a customer gets when no price list sets one: retail (DefaultUnitPrice) or
    // wholesale (Item.WholesalePrice).
    public PriceTier PriceTier { get; set; } = PriceTier.Retail;

    // docs/POS_PLAN.md P6: refuse new orders and deliveries while an invoice is more than this many
    // days past due (null = never block). Sales: Approve overrides with a reason.
    public int? OverdueBlockDays { get; set; }

    public bool IsActive { get; set; } = true;

    // CFA-002: PostgreSQL xmin-based optimistic concurrency token.
    public uint RowVersion { get; set; }

    // TASK-023: track creation time so lists can default to newest-first.
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? ContactPerson { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
}
