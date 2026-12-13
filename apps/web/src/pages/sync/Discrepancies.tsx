import { useMemo, useState } from "react";
import type { ColumnDef } from "@tanstack/react-table";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { ApiException, type DiscrepancyResponse } from "@pako/shared";
import { AlertTriangle } from "lucide-react";
import { Link } from "react-router-dom";
import { useIntl } from "react-intl";
import { toast } from "sonner";

import { apiClient, getApiErrorMessage } from "@/api/client";
import { DataGrid } from "@/components/data-grid/DataGrid";
import { serverSideColumns, usePagedGrid } from "@/components/data-grid/usePagedGrid";
import { PageHeader } from "@/components/list/PageHeader";
import { Alert, AlertDescription } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { EmptyState } from "@/components/ui/empty-state";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { Textarea } from "@/components/ui/textarea";
import { useCompany } from "@/context/CompanyContext";
import { useMyAccess } from "@/hooks/useMyAccess";
import { itemPath } from "@/lib/entityLinks";
import { formatNumber } from "@/lib/format";
import { formatDateTime } from "@/pages/sync/homeStatus";
import { useHomeNames, useItemNames, useWarehouseNames } from "@/pages/sync/syncLookups";

export const DISCREPANCY_KINDS = [
  "CheckpointMismatch",
  "RestoreRebase",
  "TransferQuantity",
  "CouponMissingOnHome",
  "UnmappedItem",
  "CouponMismatch",
  "WarehouseNotHomedHere",
  "SequenceConflict",
] as const;

export const NOTE_MAX = 1000;

export function Discrepancies() {
  const intl = useIntl();
  const t = (id: string, values?: Record<string, string | number>) => intl.formatMessage({ id }, values);
  const { activeCompanyId } = useCompany();
  const { canApprove } = useMyAccess();
  const queryClient = useQueryClient();
  const allowed = canApprove("inventory");
  const [homeId, setHomeId] = useState("");
  const [kind, setKind] = useState("");
  const [state, setState] = useState("open");
  const [acknowledging, setAcknowledging] = useState<DiscrepancyResponse | null>(null);
  const homes = useHomeNames();
  const warehouses = useWarehouseNames();
  const items = useItemNames();

  const kindLabel = (k: string) => (intl.messages[`sync.discrepancy.kind.${k}`] ? t(`sync.discrepancy.kind.${k}`) : k);

  const paged = usePagedGrid<DiscrepancyResponse>({
    gridId: "sync-discrepancies",
    enabled: !!activeCompanyId && allowed,
    queryKey: ["sync-discrepancies", activeCompanyId, homeId, kind, state],
    fetchPage: async ({ page, pageSize }) => {
      const result = await apiClient.syncDiscrepancies(activeCompanyId as string, page, pageSize, state || undefined, homeId || undefined, kind || undefined);
      return { items: result.items, total: result.total };
    },
  });

  const columns = useMemo<ColumnDef<DiscrepancyResponse>[]>(() => {
    const tt = (id: string) => intl.formatMessage({ id });
    const quantities = (d: DiscrepancyResponse) => {
      const parts: string[] = [];
      if (d.homeQuantity != null) parts.push(intl.formatMessage({ id: "sync.discrepancies.detail.home" }, { value: formatNumber(d.homeQuantity) }));
      if (d.mirrorQuantity != null) parts.push(intl.formatMessage({ id: "sync.discrepancies.detail.cloud" }, { value: formatNumber(d.mirrorQuantity) }));
      if (d.asOfSeq != null) parts.push(intl.formatMessage({ id: "sync.discrepancies.detail.seq" }, { value: d.asOfSeq }));
      return parts.join(" · ");
    };
    return serverSideColumns<DiscrepancyResponse>(
      [
        {
          id: "kind",
          header: tt("sync.discrepancies.col.kind"),
          cell: ({ row }) => (intl.messages[`sync.discrepancy.kind.${row.original.kind}`] ? tt(`sync.discrepancy.kind.${row.original.kind}`) : row.original.kind),
        },
        { id: "warehouse", header: tt("sync.discrepancies.col.warehouse"), cell: ({ row }) => warehouses.name(row.original.warehouseId) ?? "" },
        {
          id: "item",
          header: tt("sync.discrepancies.col.item"),
          cell: ({ row }) => {
            const d = row.original;
            const to = itemPath(d.itemId);
            const label = items.label(d.itemId) ?? (d.itemId ? tt("sync.discrepancies.openItem") : "");
            return to ? (
              <Link to={to} className="text-primary hover:underline" onClick={(e) => e.stopPropagation()}>
                {label}
              </Link>
            ) : (
              ""
            );
          },
        },
        { id: "lot", header: tt("sync.discrepancies.col.lot"), cell: ({ row }) => row.original.lotNumber ?? "" },
        {
          id: "detail",
          header: tt("sync.discrepancies.col.detail"),
          cell: ({ row }) => {
            const d = row.original;
            return (
              <span className="flex flex-col">
                <span>{quantities(d)}</span>
                {d.acknowledgedAt && (
                  <span className="text-xs text-muted-foreground">
                    {intl.formatMessage(
                      { id: "sync.discrepancies.acknowledgedBy" },
                      { by: d.acknowledgedBy ?? "", at: formatDateTime(d.acknowledgedAt) },
                    )}
                    {d.note ? ` · ${d.note}` : ""}
                  </span>
                )}
              </span>
            );
          },
        },
        { id: "home", header: tt("sync.discrepancies.col.home"), cell: ({ row }) => homes.name(row.original.homeId) ?? "" },
        { id: "created", header: tt("sync.discrepancies.col.created"), cell: ({ row }) => formatDateTime(row.original.detectedAt) },
      ],
      [],
    );
  }, [intl, homes, warehouses, items]);

  if (!activeCompanyId) return <p className="text-muted-foreground">{t("common.selectCompanyFirst")}</p>;

  const error = paged.query.error;
  const forbidden = !allowed || (error instanceof ApiException && error.status === 403);

  return (
    <div className="flex flex-col gap-4">
      <PageHeader title={t("sync.discrepancies.title")} description={t("sync.discrepancies.description")} />
      {forbidden ? (
        <Alert variant="destructive">
          <AlertDescription>{t("sync.discrepancies.forbidden")}</AlertDescription>
        </Alert>
      ) : (
        <>
          <div className="flex flex-wrap items-end gap-3">
            <div className="flex flex-col gap-1">
              <Label>{t("sync.discrepancies.filter.home")}</Label>
              <Select
                className="w-48"
                aria-label={t("sync.discrepancies.filter.home")}
                value={homeId}
                onValueChange={setHomeId}
                options={[{ value: "", label: t("sync.discrepancies.filter.all") }, ...homes.homes.map((h) => ({ value: h.id, label: h.name }))]}
              />
            </div>
            <div className="flex flex-col gap-1">
              <Label>{t("sync.discrepancies.filter.kind")}</Label>
              <Select
                className="w-56"
                aria-label={t("sync.discrepancies.filter.kind")}
                value={kind}
                onValueChange={setKind}
                options={[{ value: "", label: t("sync.discrepancies.filter.all") }, ...DISCREPANCY_KINDS.map((k) => ({ value: k, label: kindLabel(k) }))]}
              />
            </div>
            <div className="flex flex-col gap-1">
              <Label>{t("sync.discrepancies.filter.state")}</Label>
              <Select
                className="w-40"
                aria-label={t("sync.discrepancies.filter.state")}
                value={state}
                onValueChange={setState}
                options={[
                  { value: "", label: t("sync.discrepancies.filter.all") },
                  { value: "open", label: t("sync.discrepancies.state.open") },
                  { value: "acknowledged", label: t("sync.discrepancies.state.acknowledged") },
                ]}
              />
            </div>
          </div>
          {error ? (
            <Alert variant="destructive">
              <AlertDescription>{getApiErrorMessage(error, t("sync.discrepancies.loadError"))}</AlertDescription>
            </Alert>
          ) : paged.query.isSuccess && paged.total === 0 ? (
            <EmptyState icon={AlertTriangle} title={t("sync.discrepancies.empty.title")} description={t("sync.discrepancies.empty.description")} />
          ) : (
            <DataGrid
              gridId="sync-discrepancies"
              columns={columns}
              data={paged.items}
              rowCount={paged.total}
              isLoading={paged.query.isPending}
              getRowId={(d) => d.id}
              rowActions={(d) =>
                d.acknowledgedAt ? (
                  <Badge variant="success">{t("sync.discrepancies.state.acknowledged")}</Badge>
                ) : (
                  <Button size="sm" variant="outline" onClick={() => setAcknowledging(d)}>
                    {t("sync.discrepancies.acknowledge")}
                  </Button>
                )
              }
            />
          )}
        </>
      )}
      {acknowledging && (
        <AcknowledgeDialog
          discrepancy={acknowledging}
          kindLabel={kindLabel(acknowledging.kind)}
          onClose={() => setAcknowledging(null)}
          onDone={() => {
            setAcknowledging(null);
            toast.success(t("sync.discrepancies.acknowledged.toast"));
            void queryClient.invalidateQueries({ queryKey: ["sync-discrepancies"] });
          }}
        />
      )}
    </div>
  );
}

function AcknowledgeDialog({
  discrepancy,
  kindLabel,
  onClose,
  onDone,
}: {
  discrepancy: DiscrepancyResponse;
  kindLabel: string;
  onClose: () => void;
  onDone: () => void;
}) {
  const intl = useIntl();
  const t = (id: string, values?: Record<string, string | number>) => intl.formatMessage({ id }, values);
  const { activeCompanyId } = useCompany();
  const [note, setNote] = useState("");
  const [error, setError] = useState<string | null>(null);
  const remaining = NOTE_MAX - note.trim().length;
  const tooLong = remaining < 0;
  const save = useMutation({
    mutationFn: () => apiClient.syncAcknowledgeDiscrepancy(activeCompanyId as string, discrepancy.id, { note: note.trim() || undefined }),
    onSuccess: onDone,
    onError: (err) => setError(getApiErrorMessage(err, t("sync.discrepancies.acknowledge.error"))),
  });

  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent className="sm:max-w-md" aria-describedby={undefined}>
        <DialogHeader>
          <DialogTitle>{t("sync.discrepancies.acknowledge.title", { kind: kindLabel })}</DialogTitle>
        </DialogHeader>
        <form
          className="flex flex-col gap-3"
          onSubmit={(e) => {
            e.preventDefault();
            setError(null);
            if (!tooLong) save.mutate();
          }}
        >
          {error && (
            <Alert variant="destructive">
              <AlertDescription>{error}</AlertDescription>
            </Alert>
          )}
          <div className="flex flex-col gap-1">
            <Label htmlFor="discrepancy-note">{t("sync.discrepancies.note")}</Label>
            <Textarea id="discrepancy-note" rows={4} value={note} onChange={(e) => setNote(e.target.value)} />
            <span className={tooLong ? "text-xs text-destructive" : "text-xs text-muted-foreground"}>
              {tooLong ? t("sync.discrepancies.note.tooLong", { max: NOTE_MAX }) : t("sync.discrepancies.note.remaining", { count: remaining })}
            </span>
          </div>
          <DialogFooter>
            <Button type="button" variant="outline" onClick={onClose}>
              {t("common.cancel")}
            </Button>
            <Button type="submit" disabled={tooLong || save.isPending}>
              {t("sync.discrepancies.acknowledge")}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
