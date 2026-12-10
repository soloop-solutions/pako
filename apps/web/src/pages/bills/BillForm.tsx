import { useEffect, useRef, useState, type FormEvent } from "react";
import { useLineGridKeys, type LineGridCells } from "@/hooks/useLineGridKeys";
import { formatMoney } from "@/lib/amount";
import { useFormDraft } from "@/hooks/useFormDraft";
import { useIntl } from "react-intl";
import type { AccountResponse, BillResponse, ItemResponse, PartnerResponse, PaymentMethodResponse, TaxDefinitionResponse } from "@pako/shared";
import { toast } from "sonner";

import { apiClient, getApiErrorMessage } from "@/api/client";
import { ApiException } from "@pako/shared";
import { isConcurrencyConflict, toastConcurrencyConflict } from "@/lib/concurrency";
import { Alert, AlertDescription } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { FormField } from "@/components/ui/form-field";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import { SearchableSelect } from "@/components/ui/searchable-select";
import { Select } from "@/components/ui/select";
import { BILL_DOCUMENT_TYPE_OPTION_KEYS, BillDocumentType } from "@/lib/document-types";
import { useEntityFavorites } from "@/hooks/useEntityFavorites";
import { applyItemDefaultsToLine, overriddenItemLineFields, reapplyPartnerDefaults, type ItemDefaultsSource } from "@/lib/item-line-defaults";
import { isExpenseAccountType } from "@/lib/ledger-enums";
import { partnerOptionLabel } from "@/lib/partners";
import { PaymentMethodKind } from "@/lib/payment-method-enums";
import { computeLine, findTaxByCode, getLastUsedTaxId, setLastUsedTaxId, PriceMode, taxRatePercentLabel } from "@/lib/tax-enums";
import { PaymentMethodSelect } from "@/pages/shared/PaymentMethodSelect";
import { FreeUnitInput } from "@/components/shared/FreeUnitInput";
import { LineUnitSelect, OnHandHint, WarehouseField } from "@/pages/inventory/StockFields";
import { baseQuantity } from "@/lib/item-units";
import { useStockOnHand } from "@/hooks/useStock";
// docs/ERP_VERTICALS_PLAN.md §1: the bill's project and, on a construction site, each line's cost code.
import { useProjectCostCodes } from "@/hooks/useVerticals";
import { BillProjectField, CostCodeSelect } from "@/pages/construction/BillProjectFields";
import { FormDialog } from "@/components/shared/FormDialog";
import { InlinePartnerCreate } from "@/pages/shared/InlinePartnerCreate";
import { QuickItemForm } from "@/pages/shared/QuickItemForm";
import { useHotkey } from "@/hooks/useHotkey";

type Line = {
  description: string;
  quantity: string;
  unitPrice: string;
  discountPercent: string;
  taxDefinitionId: string;
  itemId: string;
  expenseAccountId: string;
  // §12 P7: the item unit the quantity is in (undefined = the base unit).
  unitName?: string;
  // §12 P8: for lot-tracked items, the lot received and its expiry.
  lotNumber?: string;
  expiryDate?: string;
  // The purchase-order line this bill line bills. A draft edit rebuilds every line, so it has to
  // travel with the line or the link to the order is lost.
  purchaseOrderLineId?: string;
  // The construction site's cost code the line is charged to (only with a site's project).
  costCodeId?: string;
};

function emptyLine(defaultTaxId: string, defaultAccountId = ""): Line {
  return { description: "", quantity: "1", unitPrice: "", discountPercent: "0", taxDefinitionId: defaultTaxId, itemId: "", expenseAccountId: defaultAccountId };
}

function today() {
  return new Date().toISOString().slice(0, 10);
}

// Price is either gross (VAT-inclusive) or net (VAT-exclusive), per the document's own PriceMode.
function lineEnteredAmount(line: Line): number {
  const quantity = parseFloat(line.quantity) || 0;
  const unitPrice = parseFloat(line.unitPrice) || 0;
  const discountPercent = parseFloat(line.discountPercent) || 0;
  return quantity * unitPrice * (1 - discountPercent / 100);
}

// F5 — thin adapters onto the shared, unit-tested item-defaults/override logic in
// src/lib/item-line-defaults.ts (mirror of InvoiceForm.tsx's identical pair, only the account
// field name differs). See that module for the full rationale, including the switch-between-items
// fix: a field the newly selected item leaves unset resets to the form's own baseline, never to
// whatever value was left over from a previously selected item on this line.
function itemDefaultsSource(item: ItemResponse): ItemDefaultsSource {
  return {
    name: item.name,
    defaultUnitPrice: undefined,
    defaultTaxDefinitionId: item.defaultTaxDefinitionId,
    defaultAccountId: item.defaultExpenseAccountId,
  };
}

function applyItemDefaults(line: Line, item: ItemResponse | undefined, baselineTaxId: string, baselineAccountId = ""): Line {
  if (!item) return { ...line, itemId: "" };
  const applied = applyItemDefaultsToLine(
    { description: line.description, unitPrice: line.unitPrice, taxDefinitionId: line.taxDefinitionId, accountId: line.expenseAccountId },
    itemDefaultsSource(item),
    baselineTaxId,
    baselineAccountId,
  );
  return {
    ...line,
    itemId: item.id,
    description: applied.description,
    unitPrice: applied.unitPrice,
    taxDefinitionId: applied.taxDefinitionId,
    expenseAccountId: applied.accountId,
  };
}

function overriddenFields(line: Line, item: ItemResponse | undefined): { price: boolean; tax: boolean; account: boolean } {
  return overriddenItemLineFields(
    { description: line.description, unitPrice: line.unitPrice, taxDefinitionId: line.taxDefinitionId, accountId: line.expenseAccountId },
    item ? itemDefaultsSource(item) : undefined,
  );
}

type BillFormProps = {
  companyId: string;
  vendors: PartnerResponse[];
  taxes: TaxDefinitionResponse[];
  paymentMethods: PaymentMethodResponse[];
  isVatRegistered: boolean;
  // F5 — see InvoiceForm.tsx's identical props for the full rationale. Optional/defaulted so
  // PurchaseReturns.tsx keeps compiling unchanged until it's wired up too.
  items?: ItemResponse[];
  accounts?: AccountResponse[];
  /** `keepOpen` is true for "Save and add new": the parent refreshes but keeps the dialog open. */
  onCreated: (options?: { keepOpen?: boolean; bill?: BillResponse }) => void;
  // A6 (v2 release): see InvoiceForm.tsx's identical prop for the full rationale — used by the
  // Purchase returns page to fix this form to PurchaseReturn with no type selector shown.
  fixedDocumentType?: number;
  prefill?: { partnerId: string; documentType: number; originalBillId: string };
  // A5 (v2 release): mirror of InvoiceForm.tsx's identical props — edits an existing Draft bill
  // (PUT, full replace) in place instead of creating a new one (POST).
  editingBill?: BillResponse;
  onSaved?: () => void;
  onReload?: () => void;
  /** Called after an inline vendor creation so the parent can refresh its data. */
  onPartnerCreated?: (id: string) => void;
  /** Called after an inline item creation so the parent can refresh its data. */
  onItemCreated?: (id: string) => void;
  /** Full-page editor (BillEditorPage): a Cancel button that leaves the page. */
  onCancel?: () => void;
};

const LINE_COLUMNS = ["description", "quantity", "price", "discount"] as const;

/** Grid cells (useLineGridKeys) as a line patch. */
function linePatch(cells: LineGridCells): Partial<Line> {
  const patch: Partial<Line> = {};
  if (cells.description !== undefined) patch.description = cells.description;
  if (cells.quantity !== undefined) patch.quantity = cells.quantity;
  if (cells.price !== undefined) patch.unitPrice = cells.price;
  if (cells.discount !== undefined) patch.discountPercent = cells.discount;
  return patch;
}

export function BillForm({
  companyId,
  vendors,
  taxes,
  paymentMethods,
  isVatRegistered,
  items = [],
  accounts = [],
  onCreated,
  fixedDocumentType,
  prefill,
  editingBill,
  onSaved,
  onReload,
  onPartnerCreated,
  onItemCreated,
  onCancel,
}: BillFormProps) {
  const intl = useIntl();
  const partnerFavs = useEntityFavorites("Partner");
  const accountFavs = useEntityFavorites("Account");
  const itemFavs = useEntityFavorites("Item");
  // C2: same rule as InvoiceForm — default new lines to the exempt purchase code (BEX).
  // "Remember last tax": localStorage fallback between company default and partner/item override.
  const companyDefaultTaxId = isVatRegistered ? (findTaxByCode(taxes, "BEX")?.id ?? "") : "";
  const lastUsedTaxId = getLastUsedTaxId("bill", companyId);
  const defaultTaxId = (lastUsedTaxId && taxes.some((t) => t.id === lastUsedTaxId) ? lastUsedTaxId : null) ?? companyDefaultTaxId;
  // B13: AccountType widened to Odoo's real 19 values — Expense is now a family of types
  // (Expense/OtherExpense/Depreciation/CostOfRevenue), not one bucket.
  const expenseAccounts = accounts.filter((a) => isExpenseAccountType(a.accountType));
  // C5: a bill can only take cash inline at creation — a bank payment is only ever known once it
  // clears the statement, recorded later through the ordinary payment route.
  const cashPaymentMethods = paymentMethods.filter((m) => m.kind === PaymentMethodKind.Cash);

  const [partnerId, setPartnerId] = useState(editingBill?.partnerId ?? prefill?.partnerId ?? "");
  // F6 — same fix as InvoiceForm (see its comment): a VAT-registered vendor defaults new lines
  // to the standard domestic purchase rate (B18), not the exempt baseline — the earlier version
  // always collapsed back to the same exempt `defaultTaxId` regardless of branch and never
  // actually changed anything. A non-VAT-registered vendor, or none selected yet, keeps the
  // exempt baseline.
  const selectedVendor = vendors.find((v) => v.id === partnerId);
  // Client request 2026-11-23: the vendor's own default VAT code and expense account come first.
  const partnerDrivenTaxId =
    (selectedVendor?.defaultPurchaseTaxDefinitionId && taxes.some((t) => t.id === selectedVendor.defaultPurchaseTaxDefinitionId)
      ? selectedVendor.defaultPurchaseTaxDefinitionId
      : undefined) ??
    (isVatRegistered && selectedVendor?.isVatRegistered
      ? (findTaxByCode(taxes, "B18")?.id ?? defaultTaxId)
      : defaultTaxId);
  const partnerDrivenAccountId = selectedVendor?.defaultExpenseAccountId ?? "";
  const [documentType, setDocumentType] = useState<number>(editingBill?.documentType ?? fixedDocumentType ?? prefill?.documentType ?? BillDocumentType.Bill);
  const [originalBillId, setOriginalBillId] = useState(editingBill?.originalBillId ?? prefill?.originalBillId ?? "");
  const [vendorReference, setVendorReference] = useState(editingBill?.vendorReference ?? "");
  const [issueDate, setIssueDate] = useState(editingBill?.issueDate ?? today);
  // Empty = the issue date; the server fills it in (client request 2026-11-23).
  const [dueDate, setDueDate] = useState(editingBill?.dueDate ?? "");
  const [internalNotes, setInternalNotes] = useState(editingBill?.internalNotes ?? "");
  // docs/INVENTORY_PLAN.md §6: the warehouse stock-tracked lines arrive in ("" = the default one).
  const [warehouseId, setWarehouseId] = useState(editingBill?.warehouseId ?? "");
  const [projectId, setProjectId] = useState(editingBill?.projectId ?? "");
  const projectCostCodes = useProjectCostCodes(projectId || undefined);
  // C1/C5: PriceMode/inline-payment are Create-only features — UpdateBillRequest (the Draft-edit
  // path) doesn't carry either field, so this state is only read from the Create branch of
  // handleSubmit and its inputs are hidden while editing. A draft being edited still starts in its
  // own mode, so the line preview and the "price incl./excl. VAT" label match what is saved.
  const [priceMode, setPriceMode] = useState<number>(editingBill?.priceMode ?? PriceMode.GrossInclusive);
  const [takePaymentNow, setTakePaymentNow] = useState(false);
  const [paymentAmount, setPaymentAmount] = useState("");
  const [paymentMethodId, setPaymentMethodId] = useState("");
  const [lines, setLines] = useState<Line[]>(
    editingBill
      ? editingBill.lines.map((l) => ({
          description: l.description,
          quantity: String(l.quantity),
          unitPrice: String(l.unitPrice),
          discountPercent: String(l.discountPercent),
          taxDefinitionId: l.taxDefinitionId ?? "",
          itemId: l.itemId ?? "",
          unitName: l.unitName ?? undefined,
          lotNumber: l.lotNumber ?? undefined,
          expiryDate: l.expiryDate ?? undefined,
          expenseAccountId: l.expenseAccountId ?? "",
          purchaseOrderLineId: l.purchaseOrderLineId ?? undefined,
          costCodeId: l.costCodeId ?? undefined,
        }))
      : [emptyLine(defaultTaxId)],
  );
  const [apiError, setApiError] = useState<string | null>(null);
  const [fieldErrors, setFieldErrors] = useState<Record<string, string | null>>({});
  const clearFieldError = (field: string) => setFieldErrors(prev => { if (!prev[field]) return prev; const next = { ...prev }; delete next[field]; return next; });
  const [submitting, setSubmitting] = useState(false);
  // Set by the "Save and add new" button just before the form submits.
  const keepOpenRef = useRef(false);
  const formRef = useRef<HTMLFormElement>(null);
  // Ctrl+S / ⌘S saves, like the Save button (client request 2026-11-24).
  useHotkey("mod+s", () => {
    keepOpenRef.current = false;
    formRef.current?.requestSubmit();
  }, !submitting);
  const [newPartnerOpen, setNewPartnerOpen] = useState(false);
  // The name typed in the vendor picker, carried into the quick-create form (UI/UX round 2026-11-24).
  const [newPartnerName, setNewPartnerName] = useState("");
  const [newItemOpen, setNewItemOpen] = useState(false);
  const [newItemLineIndex, setNewItemLineIndex] = useState<number | null>(null);
  const lineGrid = isVatRegistered
    ? "grid-cols-[1.5rem_minmax(0,1.3fr)_minmax(0,1.3fr)_minmax(0,2fr)_5.5rem_6rem_8.5rem_5rem_minmax(0,1.2fr)_5rem_5rem_5rem]"
    : "grid-cols-[1.5rem_minmax(0,1.3fr)_minmax(0,1.3fr)_minmax(0,2fr)_5.5rem_6rem_8.5rem_5rem_minmax(0,1.2fr)_5rem]";
  const trackedItemIds = lines.map((l) => l.itemId).filter((id) => items.find((i) => i.id === id)?.trackInventory);
  const onHand = useStockOnHand(trackedItemIds, warehouseId || null);

  // A different vendor (or none) re-applies its VAT code and expense account to every line still
  // showing the previous vendor's — the first line included; lines the user changed, and fields the
  // line's item sets, stay as they are.
  const lastPartnerDefaults = useRef({ taxDefinitionId: partnerDrivenTaxId, accountId: partnerDrivenAccountId });
  useEffect(() => {
    const previous = lastPartnerDefaults.current;
    const next = { taxDefinitionId: partnerDrivenTaxId, accountId: partnerDrivenAccountId };
    if (previous.taxDefinitionId === next.taxDefinitionId && previous.accountId === next.accountId) return;
    lastPartnerDefaults.current = next;
    setLines((prev) => prev.map((line) => {
      const item = items.find((i) => i.id === line.itemId);
      return reapplyPartnerDefaults(line, (l) => l.expenseAccountId, (l, id) => ({ ...l, expenseAccountId: id }),
        item ? itemDefaultsSource(item) : undefined, previous, next);
    }));
    // eslint-disable-next-line react-hooks/exhaustive-deps -- only react to the vendor's defaults
  }, [partnerDrivenTaxId, partnerDrivenAccountId]);

  // Auto-populate lines from the original bill when creating a Purchase Return. Only fires when:
  // 1. This form is fixed to PurchaseReturn (fixedDocumentType === 2)
  // 2. The user selects an originalBillId
  // 3. The user has NOT already entered lines manually (still on a single empty line)
  // The user can then modify quantities for partial returns or remove lines they don't want.
  const isPurchaseReturn = fixedDocumentType === BillDocumentType.PurchaseReturn;
  useEffect(() => {
    if (!(isPurchaseReturn || prefill) || !originalBillId || editingBill) return;

    // Don't overwrite if the user has already entered lines manually.
    const hasManualLines = lines.length > 1 || (lines.length === 1 && lines[0].description.trim() !== "");
    if (hasManualLines) return;

    let cancelled = false;
    apiClient
      .billsGET(companyId, originalBillId)
      .then((bill) => {
        if (cancelled) return;
        if (bill.lines.length === 0) return;
        // Not purchaseOrderLineId: a return does not bill the order line a second time.
        const populated: Line[] = bill.lines.map((l) => ({
          description: l.description,
          quantity: String(l.quantity),
          unitPrice: String(l.unitPrice),
          discountPercent: String(l.discountPercent),
          taxDefinitionId: l.taxDefinitionId ?? defaultTaxId,
          itemId: l.itemId ?? "",
          unitName: l.unitName ?? undefined,
          lotNumber: l.lotNumber ?? undefined,
          expiryDate: l.expiryDate ?? undefined,
          expenseAccountId: l.expenseAccountId ?? "",
        }));
        setLines(populated);
      })
      .catch(() => {
        // Silently ignore — the user can still enter lines manually.
      });
    return () => {
      cancelled = true;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps -- intentionally only react to originalBillId changes
  }, [originalBillId]);

  // PurchaseReturn joins CreditNote in offering an original-bill picker. It is optional for both
  // (client request 2026-11-23: a return need not be linked to a bill).
  const needsOriginalBill = documentType === BillDocumentType.CreditNote || documentType === BillDocumentType.PurchaseReturn;
  const [originalBillCandidates, setOriginalBillCandidates] = useState<BillResponse[]>([]);
  useEffect(() => {
    if (!needsOriginalBill || !partnerId) {
      setOriginalBillCandidates([]);
      return;
    }
    let cancelled = false;
    void apiClient
      .paged(companyId, 1, 200, undefined, undefined, undefined, "Posted", "-issuedate", partnerId, undefined, undefined, undefined, undefined, undefined)
      .then((result) => {
        if (!cancelled) setOriginalBillCandidates(result.items);
      })
      .catch(() => {
        if (!cancelled) setOriginalBillCandidates([]);
      });
    return () => {
      cancelled = true;
    };
  }, [companyId, needsOriginalBill, partnerId]);

  function updateLine(index: number, patch: Partial<Line>) {
    setLines((prev) => prev.map((line, i) => (i === index ? { ...line, ...patch } : line)));
  }

  function selectLineItem(index: number, itemId: string, created?: ItemResponse) {
    const item = created ?? items.find((i) => i.id === itemId);
    // Another item is no longer the purchase-order line this one billed.
    setLines((prev) => prev.map((line, i) => (i === index
      ? { ...applyItemDefaults(line, item, partnerDrivenTaxId, partnerDrivenAccountId), unitName: undefined, purchaseOrderLineId: line.itemId === itemId ? line.purchaseOrderLineId : undefined }
      : line)));
  }

  function addLine() {
    setLines((prev) => [...prev, emptyLine(partnerDrivenTaxId, partnerDrivenAccountId)]);
  }

  // Excel keyboard model of the lines (user decision 2026-11-24), as on the invoice: see hooks/useLineGridKeys.
  const lineKeys = useLineGridKeys({
    columns: LINE_COLUMNS,
    numericColumns: ["quantity", "price", "discount"],
    rowCount: lines.length,
    addLine,
    setCell: (row, column, value) => updateLine(row, linePatch({ [column]: value })),
    pasteRows: (startRow, rows) =>
      setLines((prev) => {
        const next = [...prev];
        rows.forEach((cells, offset) => {
          const row = startRow + offset;
          while (next.length <= row) next.push(emptyLine(partnerDrivenTaxId, partnerDrivenAccountId));
          next[row] = { ...next[row], ...linePatch(cells) };
        });
        return next;
      }),
  });

  function removeLine(index: number) {
    setLines((prev) => prev.filter((_, i) => i !== index));
  }

  const billDraft = useFormDraft({
    kind: "bill",
    title: intl.formatMessage({ id: "drafts.bill" }),
    enabled: !editingBill && fixedDocumentType === undefined,
    dirty: !!partnerId || !!vendorReference || lines.some((l) => l.description.trim() !== "" || l.itemId !== ""),
    getState: () => ({ partnerId, documentType, vendorReference, issueDate, dueDate, internalNotes, warehouseId, projectId, priceMode, lines }),
    restore: (d) => {
      setPartnerId(d.partnerId);
      setDocumentType(d.documentType);
      setVendorReference(d.vendorReference);
      setIssueDate(d.issueDate);
      setDueDate(d.dueDate);
      setInternalNotes(d.internalNotes);
      setWarehouseId(d.warehouseId);
      setProjectId(d.projectId);
      setPriceMode(d.priceMode);
      setLines(d.lines);
    },
  });

  async function handleSubmit(event: FormEvent) {
    event.preventDefault();
    setApiError(null);
    setFieldErrors({});

    const errors: Record<string, string> = {};
    if (!partnerId) {
      errors.partnerId = intl.formatMessage({ id: "billForm.selectVendorError" });
    }
    const validLines = lines.filter((line) => line.description.trim() || line.itemId);
    const noLines = validLines.length === 0;
    if (takePaymentNow) {
      const parsedPaymentAmount = parseFloat(paymentAmount);
      if (!parsedPaymentAmount || parsedPaymentAmount <= 0) {
        errors.paymentAmount = intl.formatMessage({ id: "invoiceForm.paymentAmountError" });
      }
      if (!paymentMethodId) {
        errors.paymentMethodId = intl.formatMessage({ id: "invoiceForm.paymentMethodError" });
      }
    }
    if (noLines) setApiError(intl.formatMessage({ id: "billForm.atLeastOneLine" }));
    if (Object.keys(errors).length > 0 || noLines) {
      setFieldErrors(errors);
      return;
    }

    setSubmitting(true);
    try {
      const lineRequests = validLines.map((line) => ({
        description: line.description.trim() || items.find((i) => i.id === line.itemId)?.name || line.description,
        quantity: parseFloat(line.quantity) || 0,
        unitPrice: parseFloat(line.unitPrice) || 0,
        discountPercent: parseFloat(line.discountPercent) || 0,
        taxDefinitionId: line.taxDefinitionId || undefined,
        expenseAccountId: line.expenseAccountId || undefined,
        itemId: line.itemId || undefined,
        unitName: line.unitName || undefined,
        lotNumber: line.lotNumber?.trim() || undefined,
        expiryDate: line.expiryDate || undefined,
        purchaseOrderLineId: line.purchaseOrderLineId || undefined,
        costCodeId: projectCostCodes.length > 0 ? line.costCodeId || undefined : undefined,
      }));

      const recordFavorites = () => {
        if (partnerId) partnerFavs.recordSelection(partnerId);
        for (const line of validLines) {
          if (line.expenseAccountId) accountFavs.recordSelection(line.expenseAccountId);
          if (line.itemId) itemFavs.recordSelection(line.itemId);
        }
      };

      if (editingBill) {
        await apiClient.billsPUT(companyId, editingBill.id, {
          rowVersion: editingBill.rowVersion,
          partnerId,
          vendorReference: vendorReference.trim() || undefined,
          issueDate,
          dueDate: dueDate || undefined,
          documentType,
          originalBillId: originalBillId || undefined,
          lines: lineRequests,
          internalNotes: internalNotes.trim() || undefined,
          warehouseId: warehouseId || undefined,
          projectId: projectId || undefined,
        });
        recordFavorites();
        onSaved?.();
      } else {
        const created = await apiClient.billsPOST(companyId, {
          partnerId,
          vendorReference: vendorReference.trim() || undefined,
          issueDate,
          dueDate: dueDate || undefined,
          documentType,
          originalBillId: originalBillId || undefined,
          priceMode,
          lines: lineRequests,
          warehouseId: warehouseId || undefined,
          projectId: projectId || undefined,
          payment: takePaymentNow
            ? { amount: parseFloat(paymentAmount), paymentMethodId, date: issueDate }
            : undefined,
        });
        recordFavorites();
        setLastUsedTaxId("bill", companyId, lines[0]?.taxDefinitionId || undefined);
        setPartnerId("");
        setDocumentType(fixedDocumentType ?? BillDocumentType.Bill);
        setOriginalBillId("");
        setVendorReference("");
        setPriceMode(PriceMode.GrossInclusive);
        setLines([emptyLine(defaultTaxId)]);
        setTakePaymentNow(false);
        setPaymentAmount("");
        setPaymentMethodId("");
        toast.success(intl.formatMessage({ id: "toast.billCreated" }));
        billDraft.markDone();
        onCreated({ keepOpen: keepOpenRef.current, bill: created });
      }
    } catch (err) {
      const msg = getApiErrorMessage(err, intl.formatMessage({ id: editingBill ? "billForm.saveError" : "billForm.createError" }));
      if (err instanceof ApiException && err.status === 409 && !isConcurrencyConflict(err)) {
        setFieldErrors(prev => ({ ...prev, vendorReference: msg }));
        toast.error(msg);
      } else {
        setApiError(msg);
        if (isConcurrencyConflict(err)) toastConcurrencyConflict(msg, intl.formatMessage({ id: "errors.reload" }), () => onReload?.());
        else toast.error(msg);
      }
    } finally {
      keepOpenRef.current = false;
      setSubmitting(false);
    }
  }

  return (
    <form ref={formRef} className="flex flex-col gap-4" onSubmit={handleSubmit}>
      {apiError && (
        <Alert variant="destructive">
          <AlertDescription>{apiError}</AlertDescription>
        </Alert>
      )}

      <div className="grid gap-4 sm:grid-cols-5">
        <FormField label={intl.formatMessage({ id: "billForm.vendor" })} htmlFor="bill-vendor" error={fieldErrors.partnerId}>
          <SearchableSelect
            id="bill-vendor"
            value={partnerId}
            onChange={(v) => { setPartnerId(v); clearFieldError("partnerId"); }}
            placeholder={intl.formatMessage({ id: "billForm.selectVendor" })}
            searchPlaceholder={intl.formatMessage({ id: "common.search" })}
            noResultsText={intl.formatMessage({ id: "common.noResults" })}
            emptyOptionLabel={intl.formatMessage({ id: "billForm.selectVendor" })}
            options={vendors.map((vendor) => ({
              value: vendor.id,
              label: partnerOptionLabel(vendor, intl),
              description: vendor.taxNumber ?? undefined,
            }))}
            favorites={{
              pinnedIds: partnerFavs.pinnedIds,
              autoIds: partnerFavs.autoIds,
              onPin: partnerFavs.pin,
              onUnpin: partnerFavs.unpin,
              pinnedLabel: intl.formatMessage({ id: "favorites.pinned" }),
              frequentLabel: intl.formatMessage({ id: "favorites.frequentlyUsed" }),
            }}
            createAction={{
              label: intl.formatMessage({ id: "bills.addVendor" }),
              onClick: (typed) => { setNewPartnerName(typed ?? ""); setNewPartnerOpen(true); },
            }}
            aria-invalid={!!fieldErrors.partnerId}
          />
        </FormField>
        {fixedDocumentType === undefined && (
          <FormField label={intl.formatMessage({ id: "billForm.documentType" })} htmlFor="bill-document-type">
            <Select
              id="bill-document-type"
              value={String(documentType)}
              onValueChange={(v) => {
                setDocumentType(Number(v));
                setOriginalBillId("");
              }}
              options={BILL_DOCUMENT_TYPE_OPTION_KEYS.map((option) => ({
                value: String(option.value),
                label: intl.formatMessage({ id: option.labelKey }),
              }))}
            />
          </FormField>
        )}
        <FormField label={intl.formatMessage({ id: "billForm.vendorInvoiceNumber" })} htmlFor="bill-vendor-reference" error={fieldErrors.vendorReference}>
          <Input
            id="bill-vendor-reference"
            value={vendorReference}
            onChange={(event) => { setVendorReference(event.target.value); clearFieldError("vendorReference"); }}
            aria-invalid={!!fieldErrors.vendorReference}
          />
        </FormField>
        <FormField label={intl.formatMessage({ id: "billForm.issueDate" })} htmlFor="bill-issue-date">
          <Input
            id="bill-issue-date"
            type="date"
            value={issueDate}
            onChange={(event) => setIssueDate(event.target.value)}
            required
          />
        </FormField>
        <FormField label={intl.formatMessage({ id: "billForm.dueDate" })} htmlFor="bill-due-date" hint={dueDate ? undefined : intl.formatMessage({ id: "documentLine.dueDateEmptyHint" })}>
          <Input id="bill-due-date" type="date" value={dueDate} onChange={(event) => setDueDate(event.target.value)} />
        </FormField>
        <WarehouseField id="bill-warehouse" value={warehouseId} onChange={setWarehouseId} />
        <BillProjectField id="bill-project" value={projectId} onChange={setProjectId} />
      </div>

      {editingBill && (
        <FormField label={intl.formatMessage({ id: "billForm.internalNotes" })} htmlFor="bill-internal-notes">
          <Textarea id="bill-internal-notes" rows={3} value={internalNotes} onChange={(event) => setInternalNotes(event.target.value)} />
        </FormField>
      )}

      {!editingBill && (
        <FormField label={intl.formatMessage({ id: "invoiceForm.priceMode" })} htmlFor="bill-price-mode" className="sm:w-1/4">
          <Select
            id="bill-price-mode"
            value={String(priceMode)}
            onValueChange={(v) => setPriceMode(Number(v))}
            options={[
              { value: String(PriceMode.GrossInclusive), label: intl.formatMessage({ id: "invoiceForm.priceModeGross" }) },
              { value: String(PriceMode.NetExclusive), label: intl.formatMessage({ id: "invoiceForm.priceModeNet" }) },
            ]}
          />
        </FormField>
      )}

      {needsOriginalBill && (
        <FormField
          label={intl.formatMessage({ id: "billForm.originalBill" })}
          htmlFor="bill-original"
          error={fieldErrors.originalBillId}
          className="sm:w-1/2"
        >
          <SearchableSelect
            id="bill-original"
            value={originalBillId}
            onChange={(v) => { setOriginalBillId(v); clearFieldError("originalBillId"); }}
            placeholder={intl.formatMessage({ id: "billForm.noOriginalBill" })}
            searchPlaceholder={intl.formatMessage({ id: "common.search" })}
            noResultsText={intl.formatMessage({ id: "common.noResults" })}
            emptyOptionLabel={intl.formatMessage({ id: "billForm.noOriginalBill" })}
            options={originalBillCandidates.map((bill) => ({
              value: bill.id,
              label: bill.vendorReference ?? bill.id,
            }))}
            aria-invalid={!!fieldErrors.originalBillId}
          />
        </FormField>
      )}

      <div
        className="flex flex-col gap-3"
        onKeyDown={lineKeys.onKeyDown}
        onFocus={lineKeys.onFocus}
        onPaste={lineKeys.onPaste}
      >
        <div className={`grid ${lineGrid} items-end gap-x-2 text-xs font-medium text-muted-foreground`}>
          <span />
          <span>{intl.formatMessage({ id: "billForm.item" })}</span>
          <span>{intl.formatMessage({ id: "billForm.expenseAccount" })}</span>
          <span>{intl.formatMessage({ id: "billForm.description" })}</span>
          <span className="pr-2.5 text-right">{intl.formatMessage({ id: "billForm.qty" })}</span>
          <span>{intl.formatMessage({ id: "items.unit" })}</span>
          <span className="whitespace-nowrap pr-2.5 text-right">
            {intl.formatMessage({ id: priceMode === PriceMode.NetExclusive ? "billForm.priceExclVat" : "billForm.priceInclVat" })}
          </span>
          <span className="pr-2.5 text-right">{intl.formatMessage({ id: "billForm.discountPercent" })}</span>
          <span>{intl.formatMessage({ id: "billForm.tax" })}</span>
          {isVatRegistered && <span className="text-right">{intl.formatMessage({ id: "billForm.net" })}</span>}
          {isVatRegistered && <span className="text-right">{intl.formatMessage({ id: "billForm.vat" })}</span>}
          <span />
        </div>
        {lines.map((line, index) => {
          const enteredAmount = lineEnteredAmount(line);
          const { net, tax } = computeLine(enteredAmount, taxes.find((t) => t.id === line.taxDefinitionId), priceMode);
          const selectedItem = items.find((i) => i.id === line.itemId);
          const overridden = overriddenFields(line, selectedItem);
          const onHandQuantity = selectedItem?.trackInventory && onHand.data ? (onHand.data.get(selectedItem.id) ?? 0) : undefined;
          const hasNotes = overridden.price || overridden.tax || overridden.account || !!selectedItem?.trackLots || onHandQuantity !== undefined;
          return (
          <div key={index} className="flex flex-col gap-1">
            <div className={`grid ${lineGrid} items-start gap-x-2`}>
              <span className="pt-1.5 text-xs tabular-nums text-muted-foreground">{index + 1}</span>
              <SearchableSelect
                value={line.itemId}
                onChange={(val) => selectLineItem(index, val)}
                placeholder={intl.formatMessage({ id: "billForm.noItem" })}
                searchPlaceholder={intl.formatMessage({ id: "common.search" })}
                noResultsText={intl.formatMessage({ id: "common.noResults" })}
                emptyOptionLabel={intl.formatMessage({ id: "billForm.noItem" })}
                options={items.map((item) => ({
                  value: item.id,
                  label: item.name,
                }))}
                favorites={{
                  pinnedIds: itemFavs.pinnedIds,
                  autoIds: itemFavs.autoIds,
                  onPin: itemFavs.pin,
                  onUnpin: itemFavs.unpin,
                  pinnedLabel: intl.formatMessage({ id: "favorites.pinned" }),
                  frequentLabel: intl.formatMessage({ id: "favorites.frequentlyUsed" }),
                }}
                createAction={{
                  label: intl.formatMessage({ id: "items.createItem" }),
                  onClick: () => { setNewItemLineIndex(index); setNewItemOpen(true); },
                }}
              />
              <SearchableSelect
                value={line.expenseAccountId}
                onChange={(val) => updateLine(index, { expenseAccountId: val })}
                placeholder={intl.formatMessage({ id: "common.companyDefault" })}
                searchPlaceholder={intl.formatMessage({ id: "common.search" })}
                noResultsText={intl.formatMessage({ id: "common.noResults" })}
                emptyOptionLabel={intl.formatMessage({ id: "common.companyDefault" })}
                options={expenseAccounts.map((account) => ({
                  value: account.id,
                  label: `${account.code} · ${account.name}`,
                }))}
                favorites={{
                  pinnedIds: accountFavs.pinnedIds,
                  autoIds: accountFavs.autoIds,
                  onPin: accountFavs.pin,
                  onUnpin: accountFavs.unpin,
                  pinnedLabel: intl.formatMessage({ id: "favorites.pinned" }),
                  frequentLabel: intl.formatMessage({ id: "favorites.frequentlyUsed" }),
                }}
              />
              <div className="flex flex-col gap-1" data-line-cell="description" data-row={index}>
                <Input aria-label={intl.formatMessage({ id: "billForm.description" })} value={line.description} onChange={(event) => updateLine(index, { description: event.target.value })} />
                {projectCostCodes.length > 0 && (
                  <CostCodeSelect costCodes={projectCostCodes} value={line.costCodeId ?? ""} onChange={(v) => updateLine(index, { costCodeId: v || undefined })} />
                )}
              </div>
              <div data-line-cell="quantity" data-row={index}>
                <Input
                  type="number"
                  step="0.01"
                  min="0"
                  className="text-right tabular-nums [appearance:textfield] [&::-webkit-inner-spin-button]:appearance-none [&::-webkit-outer-spin-button]:appearance-none"
                  aria-label={intl.formatMessage({ id: "billForm.qty" })}
                  value={line.quantity}
                  onChange={(event) => updateLine(index, { quantity: event.target.value })}
                />
              </div>
              <div>
                {selectedItem
                  ? (selectedItem.purchaseUnit || selectedItem.salesUnit
                    ? <LineUnitSelect className="h-7 text-[12.5px]" item={selectedItem} value={line.unitName ?? ""} onChange={(v) => updateLine(index, { unitName: v || undefined })} />
                    : <Input readOnly tabIndex={-1} className="bg-muted/40 text-muted-foreground" aria-label={intl.formatMessage({ id: "items.lineUnit" })} value={selectedItem.unit} />)
                  : <FreeUnitInput className="h-7 text-[12.5px]" value={line.unitName ?? ""} onChange={(v) => updateLine(index, { unitName: v || undefined })} />}
              </div>
              <div data-line-cell="price" data-row={index}>
                <Input
                  type="number"
                  step="0.01"
                  min="0"
                  className="text-right tabular-nums [appearance:textfield] [&::-webkit-inner-spin-button]:appearance-none [&::-webkit-outer-spin-button]:appearance-none"
                  placeholder="0.00"
                  aria-label={intl.formatMessage({ id: priceMode === PriceMode.NetExclusive ? "billForm.priceExclVat" : "billForm.priceInclVat" })}
                  value={line.unitPrice}
                  onChange={(event) => updateLine(index, { unitPrice: event.target.value })}
                />
              </div>
              <div data-line-cell="discount" data-row={index}>
                <Input
                  type="number"
                  step="0.01"
                  min="0"
                  max="100"
                  className="text-right tabular-nums [appearance:textfield] [&::-webkit-inner-spin-button]:appearance-none [&::-webkit-outer-spin-button]:appearance-none"
                  aria-label={intl.formatMessage({ id: "billForm.discountPercent" })}
                  value={line.discountPercent}
                  onChange={(event) => updateLine(index, { discountPercent: event.target.value })}
                />
              </div>
              <SearchableSelect
                value={line.taxDefinitionId}
                onChange={(val) => updateLine(index, { taxDefinitionId: val })}
                placeholder={intl.formatMessage({ id: "billForm.noTax" })}
                searchPlaceholder={intl.formatMessage({ id: "common.search" })}
                noResultsText={intl.formatMessage({ id: "common.noResults" })}
                emptyOptionLabel={!isVatRegistered ? intl.formatMessage({ id: "billForm.noTax" }) : undefined}
                options={taxes.map((tax) => ({
                  value: tax.id,
                  label: taxRatePercentLabel(tax),
                  description: tax.code ?? undefined,
                }))}
              />
              {isVatRegistered && (
                <p className="flex h-7 items-center justify-end text-[12.5px] tabular-nums text-muted-foreground">{formatMoney(net)}</p>
              )}
              {isVatRegistered && (
                <p className="flex h-7 items-center justify-end text-[12.5px] tabular-nums text-muted-foreground">{formatMoney(tax)}</p>
              )}
              <Button type="button" variant="ghost" size="sm" className="h-7" onClick={() => removeLine(index)} disabled={lines.length <= 1}>
                {intl.formatMessage({ id: "billForm.remove" })}
              </Button>
            </div>
            {hasNotes && (
              <div className="flex flex-wrap items-center gap-x-3 gap-y-1 pl-1 text-[11px]">
                {overridden.price && (
                  <span className="text-warning-foreground">{intl.formatMessage({ id: "billForm.priceOverridden" })}</span>
                )}
                {overridden.account && (
                  <span className="text-warning-foreground">{intl.formatMessage({ id: "billForm.expenseAccount" })}: {intl.formatMessage({ id: "common.modified" })}</span>
                )}
                {overridden.tax && (
                  <span className="text-warning-foreground">{intl.formatMessage({ id: "billForm.tax" })}: {intl.formatMessage({ id: "common.modified" })}</span>
                )}
                {selectedItem?.trackLots && (
                  <span className="flex gap-1">
                    <Input className="h-7 w-32 text-xs" placeholder={intl.formatMessage({ id: "stock.lot.number" })} aria-label={intl.formatMessage({ id: "stock.lot.number" })}
                      value={line.lotNumber ?? ""} onChange={(event) => updateLine(index, { lotNumber: event.target.value })} />
                    <Input className="h-7 w-36 text-xs" type="date" aria-label={intl.formatMessage({ id: "stock.lot.expiry" })}
                      value={line.expiryDate ?? ""} onChange={(event) => updateLine(index, { expiryDate: event.target.value })} />
                  </span>
                )}
                {selectedItem?.trackInventory && (
                  <OnHandHint
                    onHand={onHandQuantity}
                    requested={baseQuantity(selectedItem, line.unitName, parseFloat(line.quantity) || 0)}
                    warnWhenShort={documentType === BillDocumentType.PurchaseReturn}
                  />
                )}
              </div>
            )}
          </div>
          );
        })}
        <Button type="button" variant="outline" size="sm" className="w-fit" onClick={addLine}>
          {intl.formatMessage({ id: "billForm.addLine" })}
        </Button>
      </div>

      {!editingBill && (
        <div className="flex flex-col gap-2 rounded-md border p-3">
          <label className="flex items-center gap-2 text-sm font-medium">
            <Checkbox checked={takePaymentNow} onChange={(event) => setTakePaymentNow(event.target.checked)} />
            {intl.formatMessage({ id: "billForm.takeCashPaymentNow" })}
          </label>
          {takePaymentNow && (
            <div className="grid gap-4 sm:grid-cols-2">
              <FormField label={intl.formatMessage({ id: "recordPayment.amount" })} htmlFor="bill-payment-amount" error={fieldErrors.paymentAmount}>
                <Input
                  id="bill-payment-amount"
                  type="number"
                  step="0.01"
                  min="0"
                  value={paymentAmount}
                  onChange={(event) => { setPaymentAmount(event.target.value); clearFieldError("paymentAmount"); }}
                  aria-invalid={!!fieldErrors.paymentAmount}
                />
              </FormField>
              <FormField label={intl.formatMessage({ id: "recordPayment.cashBankAccount" })} htmlFor="bill-payment-method" error={fieldErrors.paymentMethodId}>
                <PaymentMethodSelect
                  id="bill-payment-method"
                  paymentMethods={cashPaymentMethods}
                  value={paymentMethodId}
                  onChange={(v) => { setPaymentMethodId(v); clearFieldError("paymentMethodId"); }}
                  emptyOptionLabelKey="invoiceForm.selectPaymentMethod"
                  aria-invalid={!!fieldErrors.paymentMethodId}
                />
              </FormField>
            </div>
          )}
        </div>
      )}

      <div className="flex flex-wrap gap-2">
        <Button type="submit" className="w-fit" disabled={submitting} onClick={() => { keepOpenRef.current = false; }}>
          {editingBill
            ? submitting
              ? intl.formatMessage({ id: "billForm.saving" })
              : intl.formatMessage({ id: "billForm.saveChanges" })
            : submitting
              ? intl.formatMessage({ id: "billForm.creating" })
              : intl.formatMessage({ id: "billForm.createBill" })}
        </Button>
        {!editingBill && (
          <Button type="submit" variant="outline" className="w-fit" disabled={submitting} onClick={() => { keepOpenRef.current = true; }}>
            {intl.formatMessage({ id: "common.saveAndAddNew" })}
          </Button>
        )}
        {onCancel && (
          <Button type="button" variant="ghost" className="w-fit" disabled={submitting} onClick={onCancel}>
            {intl.formatMessage({ id: "common.cancel" })}
          </Button>
        )}
      </div>

      {/* Inline vendor creation dialog — full registration form */}
      <FormDialog
        open={newPartnerOpen}
        onOpenChange={(open) => { if (!open) setNewPartnerOpen(false); }}
        title={intl.formatMessage({ id: "bills.addVendor" })}
        size="md"
        draggable
      >
        <InlinePartnerCreate
          key={newPartnerName}
          companyId={companyId}
          role="vendor"
          initialName={newPartnerName}
          onCreated={(id) => {
            setNewPartnerOpen(false);
            if (id) setPartnerId(id);
            onPartnerCreated?.(id);
          }}
        />
      </FormDialog>

      {/* Inline item creation dialog */}
      <FormDialog
        open={newItemOpen}
        onOpenChange={(open) => { if (!open) { setNewItemOpen(false); setNewItemLineIndex(null); } }}
        title={intl.formatMessage({ id: "items.createItem" })}
        size="sm"
      >
        <QuickItemForm
          companyId={companyId}
          items={items}
          showPrice={false}
          onCreated={(created) => {
            setNewItemOpen(false);
            if (newItemLineIndex != null) {
              selectLineItem(newItemLineIndex, created.id, created);
            }
            setNewItemLineIndex(null);
            onItemCreated?.(created.id);
          }}
        />
      </FormDialog>
    </form>
  );
}
