import { keepPreviousData, useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { formatMoney } from "@/lib/amount";
import { PageHeader } from "@/components/list/PageHeader";
import type { ColumnDef } from "@tanstack/react-table";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { useIntl } from "react-intl";
import { toast } from "sonner";

import { apiClient, getApiErrorMessage } from "@/api/client";
import { Alert, AlertDescription } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { DataGrid } from "@/components/data-grid/DataGrid";
import { useDataGridUrlState } from "@/components/data-grid/useDataGridUrlState";
import { EntityHistory } from "@/components/shared/EntityHistory";
import { FormDialog } from "@/components/shared/FormDialog";
import { useOpenParam } from "@/hooks/useOpenParam";
import { useCompany } from "@/context/CompanyContext";
import { AccountType, isExpenseAccountType, isIncomeAccountType } from "@/lib/ledger-enums";
import { ItemType, itemTypeLabel } from "@/lib/item-types";
import { useFeatures } from "@/hooks/useFeatures";
import { isConcurrencyConflict, toastConcurrencyConflict } from "@/lib/concurrency";
import { useMyAccess } from "@/hooks/useMyAccess";
import { useStockOnHand } from "@/hooks/useStock";
import { ItemCardPanel } from "@/pages/inventory/ItemCardDialog";
import { ItemForm, type ItemFormFields } from "@/pages/items/ItemForm";
import { ItemAttributesDialog, ItemVariantsPanel } from "@/pages/items/ItemVariants";
import { ItemRecipePanel } from "@/pages/items/ItemRecipe";
import { ItemPartsPanel } from "@/pages/items/ItemParts";
import { StockImportDialog } from "@/pages/items/StockImportDialog";
import type { AccountResponse, ItemResponse, TaxDefinitionResponse } from "@pako/shared";
import { useConfirm } from "@/components/ui/confirm-context";
import { TabButton } from "@/components/ui/tabs";

const ITEMS_GRID_ID = "items";

function BarcodeCell({
  item,
  onAdd,
  onRemove,
}: {
  item: ItemResponse;
  onAdd: (itemId: string, barcode: string) => Promise<void>;
  onRemove: (itemId: string, barcodeId: string) => Promise<void>;
}) {
  const intl = useIntl();
  const [editing, setEditing] = useState(false);
  const [value, setValue] = useState("");

  return (
    <div className="flex flex-wrap items-center gap-1">
      {item.barcodes?.map((b) => (
        <Badge
          key={b.id}
          variant="outline"
          className="cursor-pointer"
          onClick={() => onRemove(item.id, b.id)}
        >
          {b.barcode} ×
        </Badge>
      ))}
      {editing ? (
        <span className="flex items-center gap-1">
          <Input
            className="h-6 w-32 text-xs"
            value={value}
            onChange={(e) => setValue(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === "Enter" && value.trim()) {
                onAdd(item.id, value);
                setValue("");
                setEditing(false);
              }
            }}
            placeholder="barcode..."
            autoFocus
          />
          <Button size="sm" variant="outline" className="h-6 text-xs" onClick={() => { onAdd(item.id, value); setValue(""); setEditing(false); }}>
            +
          </Button>
          <Button size="sm" variant="ghost" className="h-6 text-xs" onClick={() => setEditing(false)}>
            ×
          </Button>
        </span>
      ) : (
        <Button
          size="sm"
          variant="ghost"
          className="h-6 text-xs"
          onClick={() => { setEditing(true); setValue(""); }}
        >
          + {intl.formatMessage({ id: "items.addBarcode" })}
        </Button>
      )}
    </div>
  );
}

export function Items() {
  const intl = useIntl();
  const { activeCompanyId } = useCompany();
  const queryClient = useQueryClient();
  const urlState = useDataGridUrlState(ITEMS_GRID_ID, 50);

  const [createOpen, setCreateOpen] = useState(false);
  const [editingId, setEditingId] = useOpenParam();
  const [createFormKey, setCreateFormKey] = useState(0);
  const [createError, setCreateError] = useState<string | null>(null);
  const [editError, setEditError] = useState<string | null>(null);
  const [dirty, setDirty] = useState(false);
  const [accountsComplete, setAccountsComplete] = useState(false);
  const createInFlight = useRef(false);
  const [highlightId, setHighlightId] = useState<string | null>(null);

  useEffect(() => {
    if (!highlightId) return;
    const timer = setTimeout(() => setHighlightId(null), 3000);
    return () => clearTimeout(timer);
  }, [highlightId]);

  const [barcodeError, setBarcodeError] = useState<string | null>(null);
  const [importOpen, setImportOpen] = useState(false);

  // Wizard step state for create dialog.
  const [wizardStep, setWizardStep] = useState(0);
  const WIZARD_STEPS = ["general", "pricing", "stock", "review"] as const;
  const totalWizardSteps = WIZARD_STEPS.length;


  const sortParam = urlState.sort ? `${urlState.sort.desc ? "-" : ""}${urlState.sort.id}` : undefined;
  const itemsQueryKey = ["items", activeCompanyId, urlState.skip, urlState.take, urlState.globalFilter, sortParam] as const;

  const itemsQuery = useQuery({
    queryKey: itemsQueryKey,
    queryFn: async () => {
      // B7: itemsGET is now page-based (1-indexed page, pageSize), not skip/take — convert.
      const page = Math.floor(urlState.skip / urlState.take) + 1;
      return apiClient.itemsGET(activeCompanyId as string, page, urlState.take, urlState.globalFilter || undefined, sortParam);
    },
    enabled: !!activeCompanyId,
    placeholderData: keepPreviousData,
  });

  const taxesQuery = useQuery({
    queryKey: ["taxes", activeCompanyId],
    queryFn: () => apiClient.taxes(activeCompanyId as string),
    enabled: !!activeCompanyId,
  });

  const accountsQuery = useQuery({
    queryKey: ["accounts", activeCompanyId],
    queryFn: () => apiClient.accountsAll(activeCompanyId as string),
    enabled: !!activeCompanyId,
  });

  const taxes = useMemo<TaxDefinitionResponse[]>(() => taxesQuery.data ?? [], [taxesQuery.data]);
  const accounts = useMemo<AccountResponse[]>(() => accountsQuery.data ?? [], [accountsQuery.data]);
  const { canSee, canWrite } = useMyAccess();
  const mayWrite = canWrite("items");
  const { hasFeature } = useFeatures();
  const showStock = canSee("inventory");
  const categoriesQuery = useQuery({
    queryKey: ["itemCategories", activeCompanyId],
    queryFn: () => apiClient.listItemCategories(activeCompanyId as string),
    enabled: !!activeCompanyId,
  });
  const categories = categoriesQuery.data ?? [];
  // The edit dialog's tab, remembered for the item it was picked on.
  const [tabFor, setTabFor] = useState<{ id: string; tab: "stock" | "variants" | "recipe" | "parts" } | null>(null);
  const editTab: "details" | "stock" | "variants" | "recipe" | "parts" = tabFor !== null && tabFor.id === editingId ? tabFor.tab : "details";
  const setEditTab = (tab: "details" | "stock" | "variants" | "recipe" | "parts") => setTabFor(tab === "details" || !editingId ? null : { id: editingId, tab });
  const [attributesOpen, setAttributesOpen] = useState(false);
  // B13: AccountType widened to Odoo's real 19 values — Income/Expense are each now a family of
  // types (e.g. Expense/OtherExpense/Depreciation/CostOfRevenue), not one bucket.
  const incomeAccounts = useMemo(() => accounts.filter((a) => isIncomeAccountType(a.accountType)), [accounts]);
  const expenseAccounts = useMemo(() => accounts.filter((a) => isExpenseAccountType(a.accountType)), [accounts]);
  // B6: the real third default account (inventory) — no dedicated "Inventory" AccountType exists
  // in the real 19-value set, so this matches the backend's own fallback classification for a
  // general Class-1/Group-12 asset (AccountTypeDerivation.DeriveAccountType's `(1, _) =>
  // CurrentAsset` case, which is what a company's inventory-holding account lands on).
  const inventoryAccounts = useMemo(() => accounts.filter((a) => a.accountType === AccountType.CurrentAsset), [accounts]);

  const refreshItems = useCallback(async () => {
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: ["items", activeCompanyId] }),
      queryClient.invalidateQueries({ queryKey: ["item", activeCompanyId] }),
      queryClient.invalidateQueries({ queryKey: ["stockOnHand"] }),
      queryClient.invalidateQueries({ queryKey: ["resolvedPrices"] }),
    ]);
  }, [queryClient, activeCompanyId]);

  const createMutation = useMutation({
    mutationFn: async (fields: ItemFormFields) => {
      if (!activeCompanyId) throw new Error("no active company");
      return apiClient.itemsPOST(activeCompanyId, {
        name: fields.name,
        unit: fields.unit,
        type: fields.type,
        defaultUnitPrice: fields.defaultUnitPrice,
        wholesalePrice: fields.wholesalePrice,
        defaultTaxDefinitionId: fields.defaultTaxDefinitionId,
        defaultRevenueAccountId: fields.defaultRevenueAccountId,
        defaultExpenseAccountId: fields.defaultExpenseAccountId,
        defaultInventoryAccountId: fields.defaultInventoryAccountId,
        description: fields.description,
        categoryId: fields.categoryId,
        trackInventory: fields.trackInventory,
        minimumStock: fields.minimumStock,
        trackLots: fields.trackLots,
        purchaseUnit: fields.purchaseUnit,
        purchaseUnitFactor: fields.purchaseUnitFactor,
        salesUnit: fields.salesUnit,
        salesUnitFactor: fields.salesUnitFactor,
        plu: fields.plu,
        sellByWeight: fields.sellByWeight,
        openPrice: fields.openPrice,
        minimumAge: fields.minimumAge,
        depositItemId: fields.depositItemId,
        trackSerials: fields.trackSerials,
        warrantyMonths: fields.warrantyMonths,
        isBookable: fields.isBookable,
        durationMinutes: fields.durationMinutes,
        bufferMinutes: fields.bufferMinutes,
        packageServiceItemId: fields.packageServiceItemId,
        packageSessions: fields.packageSessions,
        packageValidDays: fields.packageValidDays,
        membershipDays: fields.membershipDays,
        // P7: pharmacy and agency fields.
        atcCode: fields.atcCode,
        activeIngredient: fields.activeIngredient,
        isPrescriptionOnly: fields.isPrescriptionOnly,
        isControlled: fields.isControlled,
        maxRetailPrice: fields.maxRetailPrice,
        agencyPartnerId: fields.agencyPartnerId,
        agencyCommissionPercent: fields.agencyCommissionPercent,
        atkCategoryCode: fields.atkCategoryCode,
      });
    },
    onSuccess: async (created) => {
      setCreateError(null);
      setDirty(false);
      setCreateOpen(false);
      setCreateFormKey((k) => k + 1);
      urlState.setPage(1);
      setHighlightId(created.id);
      toast.success(intl.formatMessage({ id: "toast.itemCreated" }));
      await refreshItems();
    },
    onError: (err: unknown) => setCreateError(getApiErrorMessage(err, intl.formatMessage({ id: "items.createError" }))),
  });

  const updateMutation = useMutation({
    mutationFn: async (vars: { id: string; rowVersion?: number; fields: ItemFormFields }) => {
      if (!activeCompanyId) throw new Error("no active company");
      return apiClient.itemsPUT(activeCompanyId, vars.id, {
        rowVersion: vars.rowVersion,
        name: vars.fields.name,
        unit: vars.fields.unit,
        type: vars.fields.type,
        defaultUnitPrice: vars.fields.defaultUnitPrice,
        wholesalePrice: vars.fields.wholesalePrice,
        defaultTaxDefinitionId: vars.fields.defaultTaxDefinitionId,
        defaultRevenueAccountId: vars.fields.defaultRevenueAccountId,
        defaultExpenseAccountId: vars.fields.defaultExpenseAccountId,
        defaultInventoryAccountId: vars.fields.defaultInventoryAccountId,
        description: vars.fields.description,
        categoryId: vars.fields.categoryId,
        trackInventory: vars.fields.trackInventory,
        minimumStock: vars.fields.minimumStock,
        trackLots: vars.fields.trackLots,
        purchaseUnit: vars.fields.purchaseUnit,
        purchaseUnitFactor: vars.fields.purchaseUnitFactor,
        salesUnit: vars.fields.salesUnit,
        salesUnitFactor: vars.fields.salesUnitFactor,
        plu: vars.fields.plu,
        sellByWeight: vars.fields.sellByWeight,
        openPrice: vars.fields.openPrice,
        minimumAge: vars.fields.minimumAge,
        depositItemId: vars.fields.depositItemId,
        trackSerials: vars.fields.trackSerials,
        warrantyMonths: vars.fields.warrantyMonths,
        isBookable: vars.fields.isBookable,
        durationMinutes: vars.fields.durationMinutes,
        bufferMinutes: vars.fields.bufferMinutes,
        packageServiceItemId: vars.fields.packageServiceItemId,
        packageSessions: vars.fields.packageSessions,
        packageValidDays: vars.fields.packageValidDays,
        membershipDays: vars.fields.membershipDays,
        // P7: pharmacy and agency fields.
        atcCode: vars.fields.atcCode,
        activeIngredient: vars.fields.activeIngredient,
        isPrescriptionOnly: vars.fields.isPrescriptionOnly,
        isControlled: vars.fields.isControlled,
        maxRetailPrice: vars.fields.maxRetailPrice,
        agencyPartnerId: vars.fields.agencyPartnerId,
        agencyCommissionPercent: vars.fields.agencyCommissionPercent,
        atkCategoryCode: vars.fields.atkCategoryCode,
      });
    },
    onSuccess: async () => {
      setEditError(null);
      setDirty(false);
      setEditingId(null);
      toast.success(intl.formatMessage({ id: "toast.itemSaved" }));
      await refreshItems();
    },
    onError: (err: unknown, vars) => {
      const message = getApiErrorMessage(err, intl.formatMessage({ id: "items.saveError" }));
      setEditError(message);
      if (isConcurrencyConflict(err)) {
        toastConcurrencyConflict(message, intl.formatMessage({ id: "errors.reload" }), () => {
          setEditError(null);
          setDirty(false);
          setEditingId(null);
          void queryClient.invalidateQueries({ queryKey: ["items", activeCompanyId] });
          void queryClient.invalidateQueries({ queryKey: ["item", activeCompanyId, vars.id] });
        });
      }
    },
  });

  const handleAddBarcode = useCallback(
    async (itemId: string, barcode: string) => {
      if (!activeCompanyId || !barcode.trim()) return;
      setBarcodeError(null);
      try {
        await apiClient.barcodesPOST(activeCompanyId, itemId, { barcode: barcode.trim() });
        await queryClient.invalidateQueries({ queryKey: ["items", activeCompanyId] });
      } catch (err) {
        setBarcodeError(getApiErrorMessage(err, intl.formatMessage({ id: "items.barcodeError" })));
      }
    },
    [activeCompanyId, queryClient, intl],
  );

  const handleRemoveBarcode = useCallback(
    async (itemId: string, barcodeId: string) => {
      if (!activeCompanyId) return;
      try {
        await apiClient.barcodesDELETE(activeCompanyId, itemId, barcodeId);
        await queryClient.invalidateQueries({ queryKey: ["items", activeCompanyId] });
      } catch {
        /* ignore */
      }
    },
    [activeCompanyId, queryClient],
  );

  const confirm = useConfirm();

  const handleDelete = useCallback(
    (itemId: string) => {
      if (!activeCompanyId) return;
      confirm(intl.formatMessage({ id: "items.deleteConfirm" }), async () => {
        try {
          await apiClient.itemsDELETE(activeCompanyId, itemId);
          toast.success(intl.formatMessage({ id: "toast.itemDeleted" }));
          await refreshItems();
        } catch (err) {
          toast.error(getApiErrorMessage(err));
        }
      }, { destructive: true });
    },
    [activeCompanyId, confirm, intl, refreshItems],
  );

  const handleToggleActive = useCallback(
    async (item: ItemResponse) => {
      if (!activeCompanyId) return;
      try {
        if (item.isActive) {
          await apiClient.deactivate2(activeCompanyId, item.id);
          toast.success(intl.formatMessage({ id: "toast.itemDeactivated" }));
        } else {
          await apiClient.reactivate(activeCompanyId, item.id);
          toast.success(intl.formatMessage({ id: "toast.itemReactivated" }));
        }
        await refreshItems();
      } catch (err) {
        toast.error(getApiErrorMessage(err));
      }
    },
    [activeCompanyId, intl, refreshItems],
  );

  const items = useMemo(() => itemsQuery.data?.items ?? [], [itemsQuery.data]);
  const total = itemsQuery.data?.total ?? 0;

  // Fetch stock on hand for tracked items on the current page.
  const trackedItemIds = useMemo(() => items.filter((i) => i.trackInventory).map((i) => i.id), [items]);
  const stockOnHandQuery = useStockOnHand(trackedItemIds, null);
  const stockOnHand = stockOnHandQuery.data;
  const pageItem = editingId ? items.find((i) => i.id === editingId) : undefined;
  const linkedItemQuery = useQuery({
    queryKey: ["item", activeCompanyId, editingId],
    queryFn: () => apiClient.itemsGET2(activeCompanyId as string, editingId as string),
    enabled: !!activeCompanyId && !!editingId && !itemsQuery.isPending && !pageItem,
    retry: false,
  });
  const editingItem = !mayWrite ? undefined : pageItem ?? (editingId ? linkedItemQuery.data : undefined);
  const hasStockTab = showStock && !!editingItem?.trackInventory;
  // P2 variants: any item but a variant itself can carry variants (generating turns it into a template).
  const hasVariantsTab = !!editingItem && !editingItem.variantOfItemId;
  // P3 recipes: what a sold unit consumes, for companies on the point of sale (not variant templates).
  const hasRecipeTab = canSee("pos") && hasFeature("hospitality") && !!editingItem && !editingItem.isVariantTemplate;
  const editTabs: ("details" | "stock" | "variants" | "recipe" | "parts")[] = ["details"];
  if (hasStockTab) editTabs.push("stock");
  if (hasVariantsTab) editTabs.push("variants");
  if (hasRecipeTab) editTabs.push("recipe");
  // P7 auto parts: other makers' numbers and the vehicles a stocked good fits.
  // Business types: only for companies on the auto-parts pack.
  if (editingItem && !editingItem.isVariantTemplate && editingItem.type === ItemType.Goods && hasFeature("autoParts")) editTabs.push("parts");
  const shownTab = editTabs.includes(editTab) ? editTab : "details";

  const columns = useMemo<ColumnDef<ItemResponse>[]>(
    () => ([
      {
        accessorKey: "code",
        header: intl.formatMessage({ id: "common.code" }),
        meta: { numeric: true },
        cell: ({ getValue }) => {
          const value = getValue();
          return typeof value === "number" ? value : "—";
        },
      },
      {
        accessorKey: "name",
        header: intl.formatMessage({ id: "items.name" }),
        cell: ({ row, getValue }) => {
          const value = getValue();
          return (
            <span className="flex items-center gap-2">
              {typeof value === "string" ? value : ""}
              {row.original.isVariantTemplate && <Badge variant="secondary">{intl.formatMessage({ id: "items.variants.template" })}</Badge>}
            </span>
          );
        },
      },
      {
        id: "type",
        header: intl.formatMessage({ id: "items.form.type" }),
        accessorFn: (row) => itemTypeLabel(row.type, intl),
      },
      {
        accessorKey: "unit",
        header: intl.formatMessage({ id: "items.unit" }),
        cell: ({ getValue }) => {
          const value = getValue();
          return typeof value === "string" ? value : "";
        },
      },
      {
        accessorKey: "defaultUnitPrice",
        header: intl.formatMessage({ id: "items.retailPrice" }),
        meta: { numeric: true },
        cell: ({ getValue }) => {
          const value = getValue();
          return typeof value === "number" ? `${formatMoney(value)} €` : "—";
        },
      },
      {
        id: "wholesalePrice",
        accessorFn: (item) => item.wholesalePrice ?? null,
        header: intl.formatMessage({ id: "items.wholesalePrice" }),
        meta: { numeric: true },
        enableSorting: false,
        cell: ({ getValue }) => {
          const value = getValue();
          return typeof value === "number" ? `${formatMoney(value)} €` : "—";
        },
      },
      {
        id: "onHand",
        header: intl.formatMessage({ id: "items.onHand" }),
        meta: { numeric: true },
        enableSorting: false,
        cell: ({ row }) => {
          if (!row.original.trackInventory) return <span className="text-muted-foreground">{intl.formatMessage({ id: "items.onHand.na" })}</span>;
          const qty = stockOnHand?.get(row.original.id);
          if (qty === undefined) return "…";
          const belowMin = row.original.minimumStock != null && qty < row.original.minimumStock;
          return <span className={belowMin ? "text-warning-foreground font-medium" : undefined}>{qty}</span>;
        },
      },
      {
        id: "vatCode",
        header: intl.formatMessage({ id: "items.form.vatCode" }),
        enableSorting: false,
        accessorFn: (row) => taxes.find((t) => t.id === row.defaultTaxDefinitionId)?.code ?? "—",
      },
      {
        id: "revenueAccount",
        header: intl.formatMessage({ id: "items.form.revenueAccount" }),
        enableSorting: false,
        accessorFn: (row) => accounts.find((a) => a.id === row.defaultRevenueAccountId)?.code ?? "—",
      },
      {
        id: "expenseAccount",
        header: intl.formatMessage({ id: "items.form.expenseAccount" }),
        enableSorting: false,
        accessorFn: (row) => accounts.find((a) => a.id === row.defaultExpenseAccountId)?.code ?? "—",
      },
      {
        id: "inventoryAccount",
        header: intl.formatMessage({ id: "items.form.inventoryAccount" }),
        enableSorting: false,
        accessorFn: (row) => accounts.find((a) => a.id === row.defaultInventoryAccountId)?.code ?? "—",
      },
      {
        id: "barcodes",
        header: intl.formatMessage({ id: "items.barcodes" }),
        enableSorting: false,
        enableColumnFilter: false,
        enableGrouping: false,
        cell: ({ row }) => (
          <BarcodeCell item={row.original} onAdd={handleAddBarcode} onRemove={handleRemoveBarcode} />
        ),
      },
    ] as ColumnDef<ItemResponse>[]).map((col) => ({ ...col, enableColumnFilter: false })),
    [intl, handleAddBarcode, handleRemoveBarcode, taxes, accounts, stockOnHand],
  );

  const rowActions = (item: ItemResponse) => (
    <div className="flex items-center gap-1">
      <Button
        size="sm"
        variant="outline"
        className="h-6 text-xs"
        onClick={() => {
          setEditingId(item.id);
          setCreateOpen(false);
          setEditError(null);
          setDirty(false);
        }}
      >
        {intl.formatMessage({ id: "common.edit" })}
      </Button>
      {item.isInUse ? (
        <Button
          size="sm"
          variant="ghost"
          className="h-6 text-xs"
          onClick={() => handleToggleActive(item)}
        >
          {item.isActive
            ? intl.formatMessage({ id: "common.deactivate" })
            : intl.formatMessage({ id: "common.reactivate" })}
        </Button>
      ) : (
        <Button
          size="sm"
          variant="ghost"
          className="h-6 text-xs text-destructive"
          onClick={() => handleDelete(item.id)}
        >
          {intl.formatMessage({ id: "common.delete" })}
        </Button>
      )}
    </div>
  );

  if (!activeCompanyId) {
    return <p className="text-muted-foreground">{intl.formatMessage({ id: "common.selectCompanyFirst" })}</p>;
  }

  const loadError = itemsQuery.isError ? getApiErrorMessage(itemsQuery.error, intl.formatMessage({ id: "items.loadError" })) : null;

  const isFullyLoaded = items.length === total;

  return (
    <div className="space-y-6">
      <PageHeader
        title={intl.formatMessage({ id: "items.title" })}
        description={intl.formatMessage({ id: "items.description" })}
        actions={mayWrite ? (
          <>
            <Button variant="outline" size="sm" onClick={() => setAttributesOpen(true)}>
              {intl.formatMessage({ id: "items.attributes.manage" })}
            </Button>
            <Button variant="outline" size="sm" onClick={() => setImportOpen(true)}>
              {intl.formatMessage({ id: "items.import.title" })}
            </Button>
          </>
        ) : undefined}
        newAction={mayWrite ? {
          label: intl.formatMessage({ id: "items.addItem" }),
          onClick: () => { setCreateOpen(true); setEditingId(null); setCreateError(null); setDirty(false); setWizardStep(0); },
        } : undefined}
      />
      {attributesOpen && <ItemAttributesDialog onClose={() => setAttributesOpen(false)} />}
      {importOpen && <StockImportDialog open={importOpen} onOpenChange={setImportOpen} onComplete={() => refreshItems()} />}

      {loadError && (
        <Alert variant="destructive">
          <AlertDescription>{loadError}</AlertDescription>
        </Alert>
      )}
      {barcodeError && (
        <Alert variant="destructive">
          <AlertDescription>{barcodeError}</AlertDescription>
        </Alert>
      )}

      <FormDialog
        open={createOpen}
        onOpenChange={(open) => { if (!open) { setCreateOpen(false); setCreateError(null); setDirty(false); setWizardStep(0); } }}
        title={intl.formatMessage({ id: "items.newItem" })}
        description={intl.formatMessage({ id: "items.wizard.stepOf" }, { current: wizardStep + 1, total: totalWizardSteps })}
        size="lg"
        dirty={dirty}
        footer={
          <div className="flex items-center justify-between">
            <div className="flex gap-1">
              {WIZARD_STEPS.map((_, i) => (
                <span key={i} className={`h-1.5 w-6 rounded-full ${i <= wizardStep ? "bg-primary" : "bg-muted"}`} />
              ))}
            </div>
            <div className="flex gap-2">
              <Button type="button" variant="outline" onClick={() => { setCreateOpen(false); setCreateError(null); setDirty(false); setWizardStep(0); }}>
                {intl.formatMessage({ id: "common.cancel" })}
              </Button>
              {wizardStep > 0 && (
                <Button type="button" variant="outline" onClick={() => setWizardStep((s) => s - 1)}>
                  {intl.formatMessage({ id: "items.wizard.back" })}
                </Button>
              )}
              {wizardStep < totalWizardSteps - 1 ? (
                <Button key="wizard-next" type="button" onClick={(e) => { e.preventDefault(); setWizardStep((s) => s + 1); }}>
                  {intl.formatMessage({ id: "items.wizard.next" })}
                </Button>
              ) : (
                <Button key="wizard-submit" type="submit" form="item-create-form" disabled={createMutation.isPending || !accountsComplete}>
                  {createMutation.isPending
                    ? intl.formatMessage({ id: "common.saving" })
                    : intl.formatMessage({ id: "items.addItem" })}
                </Button>
              )}
            </div>
          </div>
        }
      >
        <ItemForm
          key={createFormKey}
          mode="create"
          taxes={taxes}
          incomeAccounts={incomeAccounts}
          expenseAccounts={expenseAccounts}
          inventoryAccounts={inventoryAccounts}
          categories={categories}
          showStock={showStock}
          submitting={createMutation.isPending}
          error={createError}
          onSubmit={(fields) => {
            if (createInFlight.current) return;
            createInFlight.current = true;
            createMutation.mutate(fields, { onSettled: () => { createInFlight.current = false; } });
          }}
          onCancel={() => { setCreateOpen(false); setCreateError(null); setDirty(false); setWizardStep(0); }}
          onDirtyChange={setDirty}
          onAccountsCompleteChange={setAccountsComplete}
          onCategoryCreated={() => queryClient.invalidateQueries({ queryKey: ["itemCategories", activeCompanyId] })}
          wizardStep={wizardStep}
          formId="item-create-form"
        />
      </FormDialog>

      <FormDialog
        open={editingItem !== undefined}
        onOpenChange={(open) => { if (!open) { setEditingId(null); setEditError(null); setDirty(false); } }}
        title={editingItem ? intl.formatMessage({ id: "items.editItem" }, { name: editingItem.name }) : ""}
        size={shownTab === "details" ? "lg" : "xl"}
        dirty={dirty}
      >
        {editingItem && editTabs.length > 1 && (
          // docs/INVENTORY_PLAN.md §5.6: a stock-tracked item also shows its item card; P2: variants.
          <div role="tablist" aria-label={intl.formatMessage({ id: "items.editItem" }, { name: editingItem.name })} className="mb-3 flex gap-1 border-b">
            {editTabs.map((tab) => (
              <TabButton
                key={tab}
                selected={shownTab === tab}
                onClick={() => setEditTab(tab)}
              >
                {intl.formatMessage({ id: tab === "recipe" ? "pos.setup3.recipe.tab" : tab === "parts" ? "spec.partData.tab" : `items.tab.${tab}` })}
              </TabButton>
            ))}
          </div>
        )}
        {editingItem && (
          // Kept mounted while the Stock tab shows, so unsaved edits survive switching tabs.
          <div className={shownTab !== "details" ? "hidden" : undefined}>
            <ItemForm
              key={editingItem.id}
              mode="edit"
              taxes={taxes}
              incomeAccounts={incomeAccounts}
              expenseAccounts={expenseAccounts}
              inventoryAccounts={inventoryAccounts}
              categories={categories}
              showStock={showStock}
              initial={editingItem}
              submitting={updateMutation.isPending}
              error={editError}
              onSubmit={(fields) => updateMutation.mutate({ id: editingItem.id, rowVersion: editingItem.rowVersion, fields })}
              onCancel={() => { setEditingId(null); setEditError(null); setDirty(false); }}
              onDirtyChange={setDirty}
              onCategoryCreated={() => queryClient.invalidateQueries({ queryKey: ["itemCategories", activeCompanyId] })}
            />
          </div>
        )}
        {editingItem && shownTab === "stock" && <ItemCardPanel itemId={editingItem.id} linkRows={false} />}
        {editingItem && shownTab === "variants" && <ItemVariantsPanel itemId={editingItem.id} />}
        {editingItem && shownTab === "recipe" && <ItemRecipePanel itemId={editingItem.id} />}
        {editingItem && shownTab === "parts" && <ItemPartsPanel itemId={editingItem.id} />}
        {editingItem && shownTab === "details" && <div className="mt-4"><EntityHistory entityType="Item" entityId={editingItem.id} /></div>}
      </FormDialog>

      <DataGrid
        gridId={ITEMS_GRID_ID}
        columns={columns}
        rowActions={mayWrite ? rowActions : undefined}
        data={items}
        rowCount={total}
        isLoading={itemsQuery.isPending}
        getRowId={(item) => item.id}
        enableGlobalFilter
        globalFilterPlaceholder={intl.formatMessage({ id: "items.searchPlaceholder" })}
        emptyMessage={intl.formatMessage({ id: "items.noItems" })}
        exportFileName="items"
        getRowClassName={(item) =>
          item.id === highlightId
            ? "animate-pulse border-primary bg-primary/10"
            : item.defaultUnitPrice == null ? "text-muted-foreground/70" : undefined
        }
        manualFiltering
        manualSorting
        manualGrouping={!isFullyLoaded}
      />
    </div>
  );
}
