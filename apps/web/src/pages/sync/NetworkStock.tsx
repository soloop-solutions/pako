import { useMemo, useState } from "react";
import type { ColumnDef } from "@tanstack/react-table";
import { ApiException, type NetworkStockRow } from "@pako/shared";
import { Boxes } from "lucide-react";
import { Link } from "react-router-dom";
import { useIntl } from "react-intl";

import { apiClient, getApiErrorMessage } from "@/api/client";
import { DataGrid } from "@/components/data-grid/DataGrid";
import { serverSideColumns, usePagedGrid } from "@/components/data-grid/usePagedGrid";
import { PageHeader } from "@/components/list/PageHeader";
import { Alert, AlertDescription } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Checkbox } from "@/components/ui/checkbox";
import { EmptyState } from "@/components/ui/empty-state";
import { Label } from "@/components/ui/label";
import { useCompany } from "@/context/CompanyContext";
import { useMyAccess } from "@/hooks/useMyAccess";
import { itemPath } from "@/lib/entityLinks";
import { formatNumber } from "@/lib/format";
import { formatDateTime } from "@/pages/sync/homeStatus";
import { useHomeNames, useWarehouseNames } from "@/pages/sync/syncLookups";
import { ExportButton } from "@/pages/reports/shared";
import { useReportExport } from "@/pages/reports/useReportExport";

const STALE_AFTER_MS = 24 * 60 * 60 * 1000;

export function NetworkStock() {
  const intl = useIntl();
  const t = (id: string, values?: Record<string, string | number>) => intl.formatMessage({ id }, values);
  const { activeCompanyId } = useCompany();
  const { canSee } = useMyAccess();
  const allowed = canSee("inventory");
  const [negativeOnly, setNegativeOnly] = useState(false);
  const homes = useHomeNames();
  const warehouses = useWarehouseNames();

  const paged = usePagedGrid<NetworkStockRow>({
    gridId: "sync-network-stock",
    enabled: !!activeCompanyId && allowed,
    queryKey: ["sync-network-stock", activeCompanyId, negativeOnly],
    fetchPage: async ({ page, pageSize, search }) => {
      const result = await apiClient.syncNetworkStock(activeCompanyId as string, page, pageSize, undefined, search, negativeOnly || undefined);
      return { items: result.items, total: result.total };
    },
  });

  const search = paged.urlState.globalFilter.trim() || undefined;
  const exporter = useReportExport(
    () => apiClient.syncNetworkStockExport(activeCompanyId as string, undefined, search, negativeOnly || undefined),
    "network-stock.xlsx",
  );

  const columns = useMemo<ColumnDef<NetworkStockRow>[]>(() => {
    const tt = (id: string) => intl.formatMessage({ id });
    return serverSideColumns<NetworkStockRow>(
      [
        { id: "warehouse", header: tt("sync.networkStock.col.warehouse"), cell: ({ row }) => warehouses.name(row.original.warehouseId) ?? "" },
        {
          id: "home",
          header: tt("sync.networkStock.col.home"),
          cell: ({ row }) => (row.original.homeId ? (homes.name(row.original.homeId) ?? tt("sync.networkStock.home")) : tt("sync.networkStock.cloud")),
        },
        {
          id: "item",
          header: tt("sync.networkStock.col.item"),
          cell: ({ row }) => {
            const r = row.original;
            const to = itemPath(r.itemId);
            const label = `${r.itemCode} · ${r.itemName}`;
            return to ? (
              <Link to={to} className="text-primary hover:underline" onClick={(e) => e.stopPropagation()}>
                {label}
              </Link>
            ) : (
              label
            );
          },
        },
        {
          id: "quantity",
          header: tt("sync.networkStock.col.quantity"),
          meta: { numeric: true },
          cell: ({ row }) => (
            <span className={row.original.quantity < 0 ? "font-semibold text-destructive" : undefined}>{formatNumber(row.original.quantity)}</span>
          ),
        },
        { id: "inTransit", header: tt("sync.networkStock.col.inTransit"), meta: { numeric: true }, cell: ({ row }) => formatNumber(row.original.inTransit) },
        {
          id: "asOf",
          header: tt("sync.networkStock.col.asOf"),
          cell: ({ row }) => {
            const r = row.original;
            const stale = !!r.homeId && !!r.asOf && Date.now() - new Date(r.asOf).getTime() > STALE_AFTER_MS;
            return (
              <span className="flex items-center gap-1">
                {formatDateTime(r.asOf)}
                {stale && <Badge variant="warning">{tt("sync.networkStock.stale")}</Badge>}
              </span>
            );
          },
        },
      ],
      [],
    );
  }, [intl, homes, warehouses]);

  if (!activeCompanyId) return <p className="text-muted-foreground">{t("common.selectCompanyFirst")}</p>;

  const error = paged.query.error;
  const forbidden = !allowed || (error instanceof ApiException && error.status === 403);

  return (
    <div className="flex flex-col gap-4">
      <PageHeader title={t("sync.networkStock.title")} description={t("sync.networkStock.description")} />
      {forbidden ? (
        <Alert variant="destructive">
          <AlertDescription>{t("sync.networkStock.forbidden")}</AlertDescription>
        </Alert>
      ) : (
        <>
          <div className="flex flex-wrap items-center gap-4">
            <Label className="flex items-center gap-2">
              <Checkbox checked={negativeOnly} onChange={(e) => setNegativeOnly(e.target.checked)} />
              {t("sync.networkStock.negativeOnly")}
            </Label>
            <div className="ml-auto">
              <ExportButton onClick={() => void exporter.exportFile()} loading={exporter.exporting} />
            </div>
          </div>
          {exporter.exportError && (
            <Alert variant="destructive">
              <AlertDescription>{exporter.exportError}</AlertDescription>
            </Alert>
          )}
          {error ? (
            <Alert variant="destructive">
              <AlertDescription>{getApiErrorMessage(error, t("sync.networkStock.loadError"))}</AlertDescription>
            </Alert>
          ) : paged.query.isSuccess && paged.total === 0 ? (
            <EmptyState icon={Boxes} title={t("sync.networkStock.empty.title")} description={t("sync.networkStock.empty.description")} />
          ) : (
            <DataGrid
              gridId="sync-network-stock"
              columns={columns}
              data={paged.items}
              rowCount={paged.total}
              isLoading={paged.query.isPending}
              getRowId={(r) => `${r.warehouseId}:${r.itemId}`}
            />
          )}
        </>
      )}
    </div>
  );
}
