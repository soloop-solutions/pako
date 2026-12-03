import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { PageHeader } from "@/components/list/PageHeader";
import { formatMoney } from "@/lib/amount";
import type { ColumnDef } from "@tanstack/react-table";
import { useMemo, useState } from "react";
import { useIntl } from "react-intl";
import type { AccountResponse, PartnerResponse } from "@pako/shared";

import { apiClient, getApiErrorMessage } from "@/api/client";
import { partnerFormError, type PartnerFormError } from "@/pages/partners/partnerError";
import { Alert, AlertDescription } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { DataGrid } from "@/components/data-grid/DataGrid";
import { serverSideColumns, usePagedGrid } from "@/components/data-grid/usePagedGrid";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { isConcurrencyConflict, toastConcurrencyConflict } from "@/lib/concurrency";
import { useCompany } from "@/context/CompanyContext";
import { useMyAccess } from "@/hooks/useMyAccess";
import { useOpenParam } from "@/hooks/useOpenParam";
import { PartnerRegisterForm, type PartnerRegisterFormFields } from "@/pages/partners/PartnerRegisterForm";

const GRID_ID = "partners";

export function Partners() {
  const intl = useIntl();
  const { activeCompanyId } = useCompany();
  const queryClient = useQueryClient();
  const mayWrite = useMyAccess().canWrite("partners");

  const [formOpen, setFormOpen] = useState(false);
  const [rolePickerOpen, setRolePickerOpen] = useState(false);
  const [selectedCreateRole, setSelectedCreateRole] = useState<"customer" | "vendor" | undefined>(undefined);
  const [editingId, setEditingId] = useOpenParam();
  const [mutationError, setMutationError] = useState<PartnerFormError | null>(null);

  const partnersQueryKey = ["partners", activeCompanyId] as const;
  const paged = usePagedGrid<PartnerResponse>({
    gridId: GRID_ID,
    enabled: !!activeCompanyId,
    queryKey: [...partnersQueryKey, "paged"],
    defaultPageSize: 100,
    fetchPage: async ({ page, pageSize, search, sort }) => {
      const result = await apiClient.paged4(activeCompanyId as string, page, pageSize, search, undefined, sort, undefined);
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
  const accounts = useMemo<AccountResponse[]>(() => accountsQuery.data ?? [], [accountsQuery.data]);
  const accountLabel = (id: string | undefined) => {
    if (!id) return "\u2014";
    const account = accounts.find((a) => a.id === id);
    return account ? `${account.code} \u2014 ${account.name}` : "\u2014";
  };

  const editingPartner = editingId && mayWrite ? partners.find((p) => p.id === editingId) ?? editingQuery.data ?? null : null;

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
      });
    },
    onSuccess: async () => {
      setMutationError(null);
      setFormOpen(false);
      await refresh();
    },
    onError: (err: unknown) => setMutationError(partnerFormError(err, intl.formatMessage({ id: "partners.createError" }))),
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
      }),
    onSuccess: async () => {
      setMutationError(null);
      setEditingId(null);
      await refresh();
    },
    onError: (err: unknown) => {
      const failure = partnerFormError(err, intl.formatMessage({ id: "partners.saveError" }));
      setMutationError(failure);
      if (isConcurrencyConflict(err)) {
        toastConcurrencyConflict(failure.message, intl.formatMessage({ id: "errors.reload" }), () => {
          setMutationError(null);
          setEditingId(null);
          void queryClient.invalidateQueries({ queryKey: ["partners"] });
        });
      }
    },
  });

  const columns = useMemo<ColumnDef<PartnerResponse>[]>(
    () => [
      {
        accessorKey: "name",
        header: intl.formatMessage({ id: "partners.form.name" }),
      },
      {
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
      },
      {
        id: "vatStatus",
        header: intl.formatMessage({ id: "partnerForm.vatRegistered" }),
        enableSorting: false,
        enableColumnFilter: false,
        accessorFn: (row) =>
          intl.formatMessage({ id: row.isVatRegistered ? "partners.vatRegisteredShort" : "partners.notVatRegisteredShort" }),
        cell: ({ row }) =>
          row.original.isVatRegistered ? (
            <Badge variant="secondary">{intl.formatMessage({ id: "partners.vatRegisteredShort" })}</Badge>
          ) : (
            <span className="text-muted-foreground">{intl.formatMessage({ id: "partners.notVatRegisteredShort" })}</span>
          ),
      },
      {
        accessorKey: "taxNumber",
        header: intl.formatMessage({ id: "partners.form.taxNumber" }),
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
        accessorFn: (row) => accountLabel(row.receivableAccountId),
      },
      {
        id: "payableAccount",
        header: intl.formatMessage({ id: "partners.form.payableAccount" }),
        enableSorting: false,
        accessorFn: (row) => accountLabel(row.payableAccountId),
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
      {
        id: "actions",
        header: "",
        enableSorting: false,
        enableColumnFilter: false,
        enableGrouping: false,
        enableHiding: false,
        cell: ({ row }) => !mayWrite ? null : (
          <Button
            size="sm"
            variant="outline"
            className="h-6 text-xs"
            disabled={editingId !== null && editingId !== row.original.id}
            onClick={() => {
              setEditingId(row.original.id);
              setFormOpen(false);
              setMutationError(null);
            }}
          >
            {intl.formatMessage({ id: "common.edit" })}
          </Button>
        ),
      },
    ],
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [intl, accounts, editingId, mayWrite],
  );

  const visibleColumns = useMemo(() => serverSideColumns(columns, ["name", "taxNumber"]), [columns]);

  if (!activeCompanyId) {
    return <p className="text-muted-foreground">{intl.formatMessage({ id: "common.selectCompanyFirst" })}</p>;
  }

  const loadError = partnersQuery.isError ? getApiErrorMessage(partnersQuery.error, intl.formatMessage({ id: "partners.loadError" })) : null;

  return (
    <div className="flex flex-col gap-4">
      <PageHeader
        title={intl.formatMessage({ id: "partners.title" })}
        description={intl.formatMessage({ id: "partners.description" })}
        newAction={mayWrite ? {
          label: intl.formatMessage({ id: "partners.addPartner" }),
          onClick: () => {
            setRolePickerOpen(true);
            setEditingId(null);
            setMutationError(null);
          },
        } : undefined}
      />

      {loadError && (
        <Alert variant="destructive">
          <AlertDescription>{loadError}</AlertDescription>
        </Alert>
      )}

      {/* Role picker — ask Customer or Vendor first */}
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

      {formOpen && (
        <Card>
          <CardHeader>
            <CardTitle>{intl.formatMessage({ id: "partners.addPartner" })}</CardTitle>
          </CardHeader>
          <CardContent>
            <PartnerRegisterForm
              mode="create"
              accounts={accounts}
              submitting={createMutation.isPending}
              error={mutationError?.message ?? null}
          errorOnTaxNumber={mutationError?.taxNumber ?? false}
              defaultRole={selectedCreateRole}
              onSubmit={(fields) => createMutation.mutate(fields)}
              onCancel={() => {
                setFormOpen(false);
                setMutationError(null);
              }}
            />
          </CardContent>
        </Card>
      )}

      {editingPartner && (
        <Card>
          <CardHeader>
            <CardTitle>{intl.formatMessage({ id: "partners.editPartner" }, { name: editingPartner.name })}</CardTitle>
          </CardHeader>
          <CardContent>
            <PartnerRegisterForm
              key={editingPartner.id}
              mode="edit"
              accounts={accounts}
              initial={editingPartner}
              submitting={updateMutation.isPending}
              error={mutationError?.message ?? null}
          errorOnTaxNumber={mutationError?.taxNumber ?? false}
              onSubmit={(fields) => updateMutation.mutate({ id: editingPartner.id, rowVersion: editingPartner.rowVersion, fields })}
              onCancel={() => {
                setEditingId(null);
                setMutationError(null);
              }}
            />
          </CardContent>
        </Card>
      )}

      <DataGrid
        gridId={GRID_ID}
        columns={visibleColumns}
        data={partners}
        rowCount={paged.total}
        isLoading={partnersQuery.isPending}
        getRowId={(row) => row.id}
        enableGlobalFilter
        globalFilterPlaceholder={intl.formatMessage({ id: "partners.searchPlaceholder" })}
        emptyMessage={intl.formatMessage({ id: "partners.noPartners" })}
        exportFileName="partners"
        defaultPageSize={100}
        pageSizeOptions={[50, 100, 200]}
      />
    </div>
  );
}
