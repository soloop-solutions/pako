import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { formatMoney } from "@/lib/amount";
import { PageHeader } from "@/components/list/PageHeader";
import type { ColumnDef } from "@tanstack/react-table";
import { useEffect, useMemo, useState } from "react";
import { useIntl } from "react-intl";
import type { AccountResponse, PartnerResponse } from "@pako/shared";
import { toast } from "sonner";

import { apiClient, getApiErrorMessage } from "@/api/client";
import { conflictMessage, partnerFormError, type PartnerFormError } from "@/pages/partners/partnerError";
import { Alert, AlertDescription } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { useConfirm } from "@/components/ui/confirm-context";
import { RowActionButton } from "@/components/list/DocumentActions";
import { Archive, ArchiveRestore, Pencil, Trash2 } from "lucide-react";
import { DataGrid } from "@/components/data-grid/DataGrid";
import { serverSideColumns, usePagedGrid } from "@/components/data-grid/usePagedGrid";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { FormDialog } from "@/components/shared/FormDialog";
import { EntityHistory } from "@/components/shared/EntityHistory";
import { useCompany } from "@/context/CompanyContext";
import { isConcurrencyConflict, toastConcurrencyConflict } from "@/lib/concurrency";
import { useMyAccess } from "@/hooks/useMyAccess";
import { useOpenParam } from "@/hooks/useOpenParam";
import { PartnerDocuments } from "@/pages/partners/PartnerDocuments";
import { PartnerRegisterForm, type PartnerRegisterFormFields } from "@/pages/partners/PartnerRegisterForm";
import { PartnerPortalAccess } from "@/pages/partners/PartnerPortalAccess";

export interface PartnerListPageLabels {
  titleKey: string;
  descriptionKey: string;
  addButtonKey: string;
  editTitleKey: string;
  createdKey: string;
  savedKey: string;
  createErrorKey: string;
  saveErrorKey: string;
  loadErrorKey: string;
  emptyKey: string;
  searchPlaceholderKey: string;
}

interface PartnerListPageProps {
  gridId: string;
  labels: PartnerListPageLabels;
  /** Server-side role filter for this list. Omit to show all. */
  role?: "customer" | "vendor";
  /** Default role when creating from this page. */
  defaultRole?: "customer" | "vendor";
  /** Show the Type column with Customer/Vendor badges. Defaults to true. */
  showTypeColumn?: boolean;
  /** Column ids to hide from the grid (e.g. hide payable columns on the Customers page). */
  hiddenColumnIds?: string[];
  exportFileName: string;
}

export function PartnerListPage({
  gridId,
  labels,
  role,
  defaultRole,
  showTypeColumn = true,
  hiddenColumnIds,
  exportFileName,
}: PartnerListPageProps) {
  const intl = useIntl();
  const { activeCompanyId } = useCompany();
  const queryClient = useQueryClient();
  const confirm = useConfirm();
  const mayWrite = useMyAccess().canWrite("partners");
  const [showArchived, setShowArchived] = useState(false);

  const [formOpen, setFormOpen] = useState(false);
  const [rolePickerOpen, setRolePickerOpen] = useState(false);
  const [selectedCreateRole, setSelectedCreateRole] = useState<"customer" | "vendor" | undefined>(defaultRole);
  const [editingId, setEditingId] = useOpenParam();
  const [mutationError, setMutationError] = useState<PartnerFormError | null>(null);
  const [dirty, setDirty] = useState(false);
  const [highlightId, setHighlightId] = useState<string | null>(null);

  useEffect(() => {
    if (!highlightId) return;
    const timer = setTimeout(() => setHighlightId(null), 3000);
    return () => clearTimeout(timer);
  }, [highlightId]);

  const partnersQueryKey = ["partners", activeCompanyId] as const;
  const paged = usePagedGrid<PartnerResponse>({
    gridId,
    enabled: !!activeCompanyId,
    queryKey: [...partnersQueryKey, "paged", role ?? "all", showArchived],
    defaultPageSize: 100,
    fetchPage: async ({ page, pageSize, search, sort }) => {
      const result = await apiClient.paged4(activeCompanyId as string, page, pageSize, search, role, sort, showArchived || undefined);
      return { items: result.items, total: result.total };
    },
  });
  const partnersQuery = paged.query;
  const editingQuery = useQuery({
    queryKey: [...partnersQueryKey, "one", editingId],
    queryFn: () => apiClient.partnersGET(activeCompanyId as string, editingId as string),
    enabled: !!activeCompanyId && !!editingId,
  });

  const accountsQuery = useQuery({
    queryKey: ["accounts", activeCompanyId],
    queryFn: () => apiClient.accountsAll(activeCompanyId as string),
    enabled: !!activeCompanyId,
  });

  const partners = paged.items;
  const accounts = useMemo<AccountResponse[]>(
    () => accountsQuery.data ?? [],
    [accountsQuery.data],
  );
  const getAccountLabel = (id: string | undefined) => {
    if (!id) return "\u2014";
    const account = accounts.find((a) => a.id === id);
    return account ? `${account.code} \u2014 ${account.name}` : "\u2014";
  };

  const fetchedPartner = editingQuery.data;
  const fetchedBelongsToList =
    !!fetchedPartner &&
    (role === "customer" ? fetchedPartner.isCustomer : role === "vendor" ? fetchedPartner.isVendor : true);
  const editingPartner =
    editingId && mayWrite
      ? (partners.find((p) => p.id === editingId) ?? (fetchedBelongsToList ? fetchedPartner : null) ?? null)
      : null;

  async function refresh() {
    await queryClient.invalidateQueries({ queryKey: partnersQueryKey });
  }

  const createMutation = useMutation({
    mutationFn: async (fields: PartnerRegisterFormFields) => {
      if (!activeCompanyId) throw new Error("no active company");
      return apiClient.partnersPOST(activeCompanyId, {
        name: fields.name,
        taxNumber: fields.taxNumber ?? undefined,
        isCustomer: fields.isCustomer,
        isVendor: fields.isVendor,
        fiscalNumber: fields.fiscalNumber ?? undefined,
        isVatRegistered: fields.isVatRegistered,
        vatNumber: fields.vatNumber ?? undefined,
        receivableAccountId: fields.receivableAccountId ?? undefined,
        payableAccountId: fields.payableAccountId ?? undefined,
        defaultSaleTaxDefinitionId: fields.defaultSaleTaxDefinitionId ?? undefined,
        defaultPurchaseTaxDefinitionId: fields.defaultPurchaseTaxDefinitionId ?? undefined,
        defaultRevenueAccountId: fields.defaultRevenueAccountId ?? undefined,
        defaultExpenseAccountId: fields.defaultExpenseAccountId ?? undefined,
        paymentTermDays: fields.paymentTermDays ?? undefined,
        creditLimit: fields.creditLimit ?? undefined,
        priceListId: fields.priceListId ?? undefined,
        priceTier: fields.priceTier,
        overdueBlockDays: fields.overdueBlockDays ?? undefined,
        email: fields.email ?? undefined,
        phone: fields.phone ?? undefined,
        contactPerson: fields.contactPerson ?? undefined,
        streetAddress: fields.streetAddress ?? undefined,
        city: fields.city ?? undefined,
        postalCode: fields.postalCode ?? undefined,
        country: fields.country ?? undefined,
      });
    },
    onSuccess: async (created) => {
      setMutationError(null);
      setDirty(false);
      setFormOpen(false);
      setHighlightId(created.id);
      toast.success(intl.formatMessage({ id: labels.createdKey }));
      await refresh();
    },
    onError: (err: unknown) =>
      setMutationError(partnerFormError(err, intl.formatMessage({ id: labels.createErrorKey }))),
  });

  const updateMutation = useMutation({
    mutationFn: (vars: { id: string; rowVersion?: number; fields: PartnerRegisterFormFields }) =>
      apiClient.partnersPUT(activeCompanyId as string, vars.id, {
        rowVersion: vars.rowVersion,
        name: vars.fields.name,
        taxNumber: vars.fields.taxNumber ?? undefined,
        isCustomer: vars.fields.isCustomer,
        isVendor: vars.fields.isVendor,
        fiscalNumber: vars.fields.fiscalNumber ?? undefined,
        isVatRegistered: vars.fields.isVatRegistered,
        vatNumber: vars.fields.vatNumber ?? undefined,
        receivableAccountId: vars.fields.receivableAccountId ?? undefined,
        payableAccountId: vars.fields.payableAccountId ?? undefined,
        defaultSaleTaxDefinitionId: vars.fields.defaultSaleTaxDefinitionId ?? undefined,
        defaultPurchaseTaxDefinitionId: vars.fields.defaultPurchaseTaxDefinitionId ?? undefined,
        defaultRevenueAccountId: vars.fields.defaultRevenueAccountId ?? undefined,
        defaultExpenseAccountId: vars.fields.defaultExpenseAccountId ?? undefined,
        paymentTermDays: vars.fields.paymentTermDays ?? undefined,
        creditLimit: vars.fields.creditLimit ?? undefined,
        priceListId: vars.fields.priceListId ?? undefined,
        priceTier: vars.fields.priceTier,
        overdueBlockDays: vars.fields.overdueBlockDays ?? undefined,
        email: vars.fields.email ?? undefined,
        phone: vars.fields.phone ?? undefined,
        contactPerson: vars.fields.contactPerson ?? undefined,
        streetAddress: vars.fields.streetAddress ?? undefined,
        city: vars.fields.city ?? undefined,
        postalCode: vars.fields.postalCode ?? undefined,
        country: vars.fields.country ?? undefined,
      }),
    onSuccess: async () => {
      setMutationError(null);
      setDirty(false);
      setEditingId(null);
      toast.success(intl.formatMessage({ id: labels.savedKey }));
      await refresh();
    },
    onError: (err: unknown) => {
      const failure = partnerFormError(err, intl.formatMessage({ id: labels.saveErrorKey }));
      setMutationError(failure);
      if (isConcurrencyConflict(err)) {
        toastConcurrencyConflict(failure.message, intl.formatMessage({ id: "errors.reload" }), () => {
          setMutationError(null);
          setDirty(false);
          setEditingId(null);
          void refresh();
        });
      }
    },
  });

  const archiveMutation = useMutation({
    mutationFn: (vars: { id: string; archive: boolean }) =>
      vars.archive
        ? apiClient.archivePartner(activeCompanyId as string, vars.id)
        : apiClient.unarchivePartner(activeCompanyId as string, vars.id),
    onSuccess: async (_data, vars) => {
      setEditingId(null);
      toast.success(intl.formatMessage({ id: vars.archive ? "partners.archive.success" : "partners.unarchive.success" }));
      await refresh();
    },
    onError: (err: unknown) => toast.error(getApiErrorMessage(err, intl.formatMessage({ id: "partners.archive.error" }))),
  });

  const deleteMutation = useMutation({
    mutationFn: (id: string) => apiClient.deletePartner(activeCompanyId as string, id),
    onSuccess: async () => {
      setEditingId(null);
      toast.success(intl.formatMessage({ id: "partners.delete.success" }));
      await refresh();
    },
    onError: (err: unknown, id) => {
      const inUse = conflictMessage(err);
      if (inUse) {
        toast.error(inUse, {
          action: {
            label: intl.formatMessage({ id: "partners.archive" }),
            onClick: () => archiveMutation.mutate({ id, archive: true }),
          },
        });
        return;
      }
      toast.error(getApiErrorMessage(err, intl.formatMessage({ id: "partners.delete.error" })));
    },
  });

  function askArchive(partner: PartnerResponse) {
    if (partner.isActive === false) {
      archiveMutation.mutate({ id: partner.id, archive: false });
      return;
    }
    confirm(
      intl.formatMessage({ id: "partners.archive.confirm" }, { name: partner.name }),
      () => archiveMutation.mutate({ id: partner.id, archive: true }),
      { confirmLabel: intl.formatMessage({ id: "partners.archive" }) },
    );
  }

  function askDelete(partner: PartnerResponse) {
    confirm(
      intl.formatMessage({ id: "partners.delete.confirm" }, { name: partner.name }),
      () => deleteMutation.mutate(partner.id),
      { confirmLabel: intl.formatMessage({ id: "partners.delete" }), destructive: true },
    );
  }

  const rowActions = (partner: PartnerResponse) => !mayWrite ? null : (
    <>
      <RowActionButton
        label={intl.formatMessage({ id: "common.edit" })}
        icon={Pencil}
        onClick={() => { setEditingId(partner.id); setFormOpen(false); setMutationError(null); setDirty(false); }}
      />
      <RowActionButton
        label={intl.formatMessage({ id: partner.isActive === false ? "partners.unarchive" : "partners.archive" })}
        icon={partner.isActive === false ? ArchiveRestore : Archive}
        onClick={() => askArchive(partner)}
      />
      <RowActionButton label={intl.formatMessage({ id: "partners.delete" })} icon={Trash2} destructive onClick={() => askDelete(partner)} />
    </>
  );

  /* eslint-disable react-hooks/exhaustive-deps */
  const columns = useMemo<ColumnDef<PartnerResponse>[]>(() => {
    const hidden = new Set(hiddenColumnIds ?? []);
    const cols: ColumnDef<PartnerResponse>[] = [
      {
        accessorKey: "name",
        header: intl.formatMessage({ id: "partners.form.name" }),
        cell: ({ row }) => (
          <span className="flex items-center gap-2">
            {row.original.name}
            {row.original.isActive === false && (
              <Badge variant="outline" className="text-muted-foreground text-[10px]">{intl.formatMessage({ id: "partners.archived" })}</Badge>
            )}
          </span>
        ),
      },
    ];

    if (showTypeColumn) {
      cols.push({
        id: "type",
        header: intl.formatMessage({ id: "partners.type" }),
        enableSorting: false,
        enableColumnFilter: false,
        cell: ({ row }) => (
          <div className="flex flex-wrap gap-1">
            {row.original.isCustomer && <Badge variant="secondary">{intl.formatMessage({ id: "partners.form.isCustomer" })}</Badge>}
            {row.original.isVendor && <Badge variant="outline">{intl.formatMessage({ id: "partners.form.isVendor" })}</Badge>}
          </div>
        ),
      });
    }

    // When viewing a role-specific list (Customers or Vendors), show a subtle indicator
    // for partners that also have the other role.
    if (defaultRole === "customer") {
      cols.push({
        id: "alsoVendor",
        header: "",
        enableSorting: false,
        enableColumnFilter: false,
        enableGrouping: false,
        enableHiding: false,
        cell: ({ row }) =>
          row.original.isVendor
            ? <Badge variant="outline" className="text-muted-foreground text-[10px]">{intl.formatMessage({ id: "partners.alsoVendor" })}</Badge>
            : null,
      });
    } else if (defaultRole === "vendor") {
      cols.push({
        id: "alsoCustomer",
        header: "",
        enableSorting: false,
        enableColumnFilter: false,
        enableGrouping: false,
        enableHiding: false,
        cell: ({ row }) =>
          row.original.isCustomer
            ? <Badge variant="outline" className="text-muted-foreground text-[10px]">{intl.formatMessage({ id: "partners.alsoCustomer" })}</Badge>
            : null,
      });
    }

    cols.push(
      {
        id: "vatStatus",
        header: intl.formatMessage({ id: "partnerForm.vatRegistered" }),
        enableSorting: false,
        enableColumnFilter: false,
        accessorFn: (row) =>
          intl.formatMessage({ id: row.isVatRegistered ? "partners.vatRegisteredShort" : "partners.notVatRegisteredShort" }),
        cell: ({ row }) =>
          row.original.isVatRegistered
            ? <Badge variant="secondary">{intl.formatMessage({ id: "partners.vatRegisteredShort" })}</Badge>
            : <span className="text-muted-foreground">{intl.formatMessage({ id: "partners.notVatRegisteredShort" })}</span>,
      },
      {
        accessorKey: "taxNumber",
        header: intl.formatMessage({ id: "partners.form.nui" }),
        cell: ({ getValue }) => (getValue() as string | undefined) || "\u2014",
      },
      {
        accessorKey: "fiscalNumber",
        header: intl.formatMessage({ id: "partners.form.fiscalNumber" }),
        cell: ({ getValue }) => (getValue() as string | undefined) || "\u2014",
      },
      {
        id: "receivableAccount",
        header: intl.formatMessage({ id: "partners.form.receivableAccount" }),
        enableSorting: false,
        accessorFn: (row) => getAccountLabel(row.receivableAccountId),
      },
      {
        id: "payableAccount",
        header: intl.formatMessage({ id: "partners.form.payableAccount" }),
        enableSorting: false,
        accessorFn: (row) => getAccountLabel(row.payableAccountId),
      },
      {
        accessorKey: "paymentTermDays",
        header: intl.formatMessage({ id: "partners.form.paymentTermDays" }),
        meta: { numeric: true },
        cell: ({ getValue }) => { const v = getValue(); return typeof v === "number" ? v : "\u2014"; },
      },
      {
        accessorKey: "creditLimit",
        header: intl.formatMessage({ id: "partners.form.creditLimit" }),
        meta: { numeric: true },
        cell: ({ getValue }) => { const v = getValue(); return typeof v === "number" ? `${formatMoney(v)} \u20AC` : "\u2014"; },
      },
    );

    return hidden.size > 0
      ? cols.filter((c) => {
          const id = "id" in c ? c.id : "accessorKey" in c ? String(c.accessorKey) : undefined;
          return !id || !hidden.has(id);
        })
      : cols;
  }, [intl, accounts, editingId, showTypeColumn, defaultRole]);
  /* eslint-enable react-hooks/exhaustive-deps */

  const visibleColumns = useMemo(() => serverSideColumns(columns, ["name", "taxNumber"]), [columns]);

  if (!activeCompanyId) {
    return <p className="text-muted-foreground">{intl.formatMessage({ id: "common.selectCompanyFirst" })}</p>;
  }

  const loadError = partnersQuery.isError
    ? getApiErrorMessage(partnersQuery.error, intl.formatMessage({ id: labels.loadErrorKey }))
    : null;

  return (
    <div className="space-y-6">
      <PageHeader
        title={intl.formatMessage({ id: labels.titleKey })}
        description={intl.formatMessage({ id: labels.descriptionKey })}
        newAction={mayWrite ? {
          label: intl.formatMessage({ id: labels.addButtonKey }),
          onClick: () => {
            if (!defaultRole) {
              setRolePickerOpen(true);
            } else {
              setSelectedCreateRole(defaultRole);
              setFormOpen(true);
            }
            setEditingId(null); setMutationError(null); setDirty(false);
          },
        } : undefined}
      />

      {loadError && (
        <Alert variant="destructive"><AlertDescription>{loadError}</AlertDescription></Alert>
      )}

      {/* Role picker — shown when creating from the generic /partners page */}
      <Dialog open={rolePickerOpen} onOpenChange={setRolePickerOpen}>
        <DialogContent className="sm:max-w-sm">
          <DialogHeader>
            <DialogTitle>{intl.formatMessage({ id: "partners.form.selectRole" })}</DialogTitle>
            <DialogDescription>{intl.formatMessage({ id: "partners.form.selectRoleDescription" })}</DialogDescription>
          </DialogHeader>
          <div className="flex gap-3 pt-2">
            <Button className="flex-1" variant="outline" onClick={() => { setSelectedCreateRole("customer"); setRolePickerOpen(false); setFormOpen(true); }}>
              {intl.formatMessage({ id: "partners.form.isCustomer" })}
            </Button>
            <Button className="flex-1" variant="outline" onClick={() => { setSelectedCreateRole("vendor"); setRolePickerOpen(false); setFormOpen(true); }}>
              {intl.formatMessage({ id: "partners.form.isVendor" })}
            </Button>
          </div>
        </DialogContent>
      </Dialog>

      <FormDialog
        open={formOpen}
        onOpenChange={(open) => { if (!open) { setFormOpen(false); setMutationError(null); setDirty(false); } }}
        title={intl.formatMessage({ id: labels.addButtonKey })}
        size="md"
        dirty={dirty}
      >
        <PartnerRegisterForm
          mode="create"
          accounts={accounts}
          submitting={createMutation.isPending}
          error={mutationError?.message ?? null}
          errorOnTaxNumber={mutationError?.taxNumber ?? false}
          onSubmit={(fields) => createMutation.mutate(fields)}
          onCancel={() => { setFormOpen(false); setMutationError(null); setDirty(false); }}
          defaultRole={selectedCreateRole}
          role={selectedCreateRole}
          createButtonLabelKey={labels.addButtonKey}
          onDirtyChange={setDirty}
        />
      </FormDialog>

      <FormDialog
        open={editingPartner !== null}
        onOpenChange={(open) => { if (!open) { setEditingId(null); setMutationError(null); setDirty(false); } }}
        title={editingPartner ? intl.formatMessage({ id: labels.editTitleKey }, { name: editingPartner.name }) : ""}
        size="md"
        dirty={dirty}
      >
        {editingPartner && (
          <PartnerRegisterForm
            key={editingPartner.id}
            mode="edit"
            accounts={accounts}
            initial={editingPartner}
            role={defaultRole}
            submitting={updateMutation.isPending}
            error={mutationError?.message ?? null}
          errorOnTaxNumber={mutationError?.taxNumber ?? false}
            onSubmit={(fields) => updateMutation.mutate({ id: editingPartner.id, rowVersion: editingPartner.rowVersion, fields })}
            onCancel={() => { setEditingId(null); setMutationError(null); setDirty(false); }}
            onDirtyChange={setDirty}
          />
        )}
        {editingPartner && activeCompanyId && (editingPartner.isCustomer || editingPartner.isVendor) && (
          <PartnerDocuments companyId={activeCompanyId} partnerId={editingPartner.id} showSales={editingPartner.isCustomer} showPurchases={editingPartner.isVendor} />
        )}
        {editingPartner?.isCustomer && activeCompanyId && <PartnerPortalAccess companyId={activeCompanyId} partnerId={editingPartner.id} />}
        {editingPartner && <div className="mt-4"><EntityHistory entityType="Partner" entityId={editingPartner.id} /></div>}
      </FormDialog>

      <label className="flex w-fit items-center gap-2 text-sm">
        <Checkbox checked={showArchived} onChange={(e) => setShowArchived(e.target.checked)} />
        {intl.formatMessage({ id: "partners.showArchived" })}
      </label>

      <DataGrid
        gridId={gridId}
        columns={visibleColumns}
        rowActions={mayWrite ? rowActions : undefined}
        data={partners}
        rowCount={paged.total}
        isLoading={partnersQuery.isPending}
        getRowId={(row) => row.id}
        getRowClassName={(row) => row.id === highlightId ? "animate-pulse border-primary bg-primary/10" : row.isActive === false ? "text-muted-foreground" : undefined}
        enableGlobalFilter
        globalFilterPlaceholder={intl.formatMessage({ id: labels.searchPlaceholderKey })}
        emptyMessage={intl.formatMessage({ id: labels.emptyKey })}
        exportFileName={exportFileName}
        defaultPageSize={100}
        pageSizeOptions={[50, 100, 200]}
      />
    </div>
  );
}
