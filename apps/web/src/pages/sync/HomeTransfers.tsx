import { useMemo, useState } from "react";
import type { ColumnDef } from "@tanstack/react-table";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { ApiException, type HomeTransferResponse } from "@pako/shared";
import { Info, Truck } from "lucide-react";
import { useIntl } from "react-intl";

import { apiClient, getApiErrorMessage } from "@/api/client";
import { DataGrid } from "@/components/data-grid/DataGrid";
import { serverSideColumns, usePagedGrid } from "@/components/data-grid/usePagedGrid";
import { PageHeader } from "@/components/list/PageHeader";
import { Alert, AlertDescription } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { useConfirm } from "@/components/ui/confirm-context";
import { Dialog, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { EmptyState } from "@/components/ui/empty-state";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { SearchableSelect } from "@/components/ui/searchable-select";
import { Select } from "@/components/ui/select";
import { Textarea } from "@/components/ui/textarea";
import { useCompany } from "@/context/CompanyContext";
import { useMyAccess } from "@/hooks/useMyAccess";
import { useItemSearch } from "@/hooks/useStock";
import { formatNumber } from "@/lib/format";
import { formatDateTime } from "@/pages/sync/homeStatus";
import { problemCode, useHomeNames, useWarehouseNames } from "@/pages/sync/syncLookups";

export const TRANSFER_STATES = ["Requested", "Approved", "Shipped", "Received", "Cancelled"] as const;
const NOTE_MAX = 500;
const LOT_MAX = 64;
const UNAVAILABLE = "InterHomeTransferUnavailable";

const STATE_VARIANT = {
  Requested: "info",
  Approved: "warning",
  Shipped: "default",
  Received: "success",
  Cancelled: "cancelled",
} as const;

export function HomeTransfers() {
  const intl = useIntl();
  const t = (id: string, values?: Record<string, string | number>) => intl.formatMessage({ id }, values);
  const { activeCompanyId } = useCompany();
  const { canApprove } = useMyAccess();
  const confirm = useConfirm();
  const queryClient = useQueryClient();
  const allowed = canApprove("inventory");
  const [state, setState] = useState("");
  const [creating, setCreating] = useState(false);
  const [actionError, setActionError] = useState<string | null>(null);
  const homes = useHomeNames();

  const paged = usePagedGrid<HomeTransferResponse>({
    gridId: "sync-transfers",
    enabled: !!activeCompanyId && allowed,
    queryKey: ["sync-transfers", activeCompanyId, state],
    fetchPage: async ({ page, pageSize }) => {
      const result = await apiClient.syncTransfers(activeCompanyId as string, page, pageSize, state || undefined, undefined);
      return { items: result.items, total: result.total };
    },
  });

  const refresh = () => queryClient.invalidateQueries({ queryKey: ["sync-transfers"] });
  const failure = (err: unknown, fallback: string) =>
    setActionError(problemCode(err) === UNAVAILABLE ? t("sync.transfers.unavailable") : getApiErrorMessage(err, fallback));

  const approve = useMutation({
    mutationFn: (tr: HomeTransferResponse) => apiClient.syncAdminApproveTransfer(activeCompanyId as string, tr.id),
    onSuccess: () => {
      setActionError(null);
      void refresh();
    },
    onError: (err) => failure(err, t("sync.transfers.approve.error")),
  });

  const cancel = useMutation({
    mutationFn: (tr: HomeTransferResponse) => apiClient.syncCancelTransfer(activeCompanyId as string, tr.id),
    onSuccess: () => {
      setActionError(null);
      void refresh();
    },
    onError: (err) => failure(err, t("sync.transfers.cancel.error")),
  });

  const columns = useMemo<ColumnDef<HomeTransferResponse>[]>(() => {
    const tt = (id: string) => intl.formatMessage({ id });
    const place = (name: string, homeId: string | undefined) => (
      <span className="flex flex-col">
        <span>{name}</span>
        <span className="text-xs text-muted-foreground">{homeId ? (homes.name(homeId) ?? tt("sync.transfers.home")) : tt("sync.transfers.cloud")}</span>
      </span>
    );
    return serverSideColumns<HomeTransferResponse>(
      [
        { id: "requestedAt", header: tt("sync.transfers.col.requested"), cell: ({ row }) => formatDateTime(row.original.requestedAt) },
        {
          id: "state",
          header: tt("sync.transfers.col.state"),
          cell: ({ row }) => {
            const r = row.original;
            const variant = STATE_VARIANT[r.state as keyof typeof STATE_VARIANT] ?? "outline";
            return (
              <span className="flex flex-wrap items-center gap-1">
                <Badge variant={variant}>{intl.messages[`sync.transfers.state.${r.state}`] ? tt(`sync.transfers.state.${r.state}`) : r.state}</Badge>
                {r.cancelledAt && r.state !== "Cancelled" && (
                  <span className="text-xs text-muted-foreground">{tt("sync.transfers.cancelledEarlier")}</span>
                )}
              </span>
            );
          },
        },
        { id: "source", header: tt("sync.transfers.col.source"), cell: ({ row }) => place(row.original.sourceWarehouseName, row.original.sourceHomeId) },
        { id: "destination", header: tt("sync.transfers.col.destination"), cell: ({ row }) => place(row.original.destinationWarehouseName, row.original.destinationHomeId) },
        { id: "lines", header: tt("sync.transfers.col.lines"), meta: { numeric: true }, cell: ({ row }) => row.original.lineCount },
        {
          id: "quantities",
          header: tt("sync.transfers.col.quantities"),
          meta: { numeric: true },
          cell: ({ row }) =>
            intl.formatMessage(
              { id: "sync.transfers.quantities" },
              { shipped: formatNumber(row.original.shippedQuantity), received: formatNumber(row.original.receivedQuantity) },
            ),
        },
        { id: "note", header: tt("sync.transfers.col.note"), cell: ({ row }) => row.original.note ?? "" },
      ],
      [],
    );
  }, [intl, homes]);

  if (!activeCompanyId) return <p className="text-muted-foreground">{t("common.selectCompanyFirst")}</p>;

  const error = paged.query.error;
  const forbidden = !allowed || (error instanceof ApiException && error.status === 403);

  return (
    <div className="flex flex-col gap-4">
      <PageHeader
        title={t("sync.transfers.title")}
        description={t("sync.transfers.description")}
        newAction={allowed ? { label: t("sync.transfers.new"), onClick: () => setCreating(true) } : undefined}
      />
      <Alert>
        <Info />
        <AlertDescription>{t("sync.transfers.unavailable")}</AlertDescription>
      </Alert>
      {actionError && (
        <Alert variant="destructive">
          <AlertDescription>{actionError}</AlertDescription>
        </Alert>
      )}
      {forbidden ? (
        <Alert variant="destructive">
          <AlertDescription>{t("sync.transfers.forbidden")}</AlertDescription>
        </Alert>
      ) : (
        <>
          <div className="flex flex-col gap-1">
            <Label>{t("sync.transfers.filter.state")}</Label>
            <Select
              className="w-48"
              aria-label={t("sync.transfers.filter.state")}
              value={state}
              onValueChange={setState}
              options={[{ value: "", label: t("sync.transfers.filter.all") }, ...TRANSFER_STATES.map((s) => ({ value: s, label: t(`sync.transfers.state.${s}`) }))]}
            />
          </div>
          {error ? (
            <Alert variant="destructive">
              <AlertDescription>{getApiErrorMessage(error, t("sync.transfers.loadError"))}</AlertDescription>
            </Alert>
          ) : paged.query.isSuccess && paged.total === 0 ? (
            <EmptyState
              icon={Truck}
              title={t("sync.transfers.empty.title")}
              description={t("sync.transfers.empty.description")}
              actions={<Button onClick={() => setCreating(true)}>{t("sync.transfers.new")}</Button>}
            />
          ) : (
            <DataGrid
              gridId="sync-transfers"
              columns={columns}
              data={paged.items}
              rowCount={paged.total}
              isLoading={paged.query.isPending}
              getRowId={(r) => r.id}
              rowActions={(r) => (
                <span className="flex gap-1">
                  {r.state === "Requested" && (
                    <Button size="sm" variant="outline" disabled={approve.isPending} onClick={() => approve.mutate(r)}>
                      {t("sync.transfers.approve")}
                    </Button>
                  )}
                  {(r.state === "Requested" || r.state === "Approved") && (
                    <Button
                      size="sm"
                      variant="outline"
                      onClick={() => confirm(t("sync.transfers.cancel.confirm"), () => cancel.mutate(r), { destructive: true, confirmLabel: t("sync.transfers.cancel") })}
                    >
                      {t("sync.transfers.cancel")}
                    </Button>
                  )}
                </span>
              )}
            />
          )}
        </>
      )}
      {creating && (
        <NewTransferDialog
          onClose={() => setCreating(false)}
          onCreated={() => {
            setCreating(false);
            setActionError(null);
            void refresh();
          }}
        />
      )}
    </div>
  );
}

interface LineDraft {
  itemId: string;
  lot: string;
  quantity: string;
}

const emptyLine = (): LineDraft => ({ itemId: "", lot: "", quantity: "" });

function NewTransferDialog({ onClose, onCreated }: { onClose: () => void; onCreated: () => void }) {
  const intl = useIntl();
  const t = (id: string, values?: Record<string, string | number>) => intl.formatMessage({ id }, values);
  const { activeCompanyId } = useCompany();
  const warehouses = useWarehouseNames();
  const itemSearch = useItemSearch({ trackedOnly: true });
  const [source, setSource] = useState("");
  const [destination, setDestination] = useState("");
  const [note, setNote] = useState("");
  const [lines, setLines] = useState<LineDraft[]>([emptyLine()]);
  const [error, setError] = useState<string | null>(null);

  const sameWarehouse = !!source && source === destination;
  const quantityOf = (l: LineDraft) => Number(l.quantity.replace(",", "."));
  const linesValid = lines.length > 0 && lines.every((l) => l.itemId && l.quantity.trim() !== "" && quantityOf(l) > 0 && l.lot.length <= LOT_MAX);
  const lineKeys = lines.filter((l) => l.itemId).map((l) => `${l.itemId}|${l.lot.trim()}`);
  const duplicateLines = new Set(lineKeys).size !== lineKeys.length;
  const valid = !!source && !!destination && !sameWarehouse && linesValid && !duplicateLines && note.length <= NOTE_MAX;

  const itemOptions = itemSearch.items.map((i) => ({ value: i.id, label: `${i.code} · ${i.name}`, description: i.unit }));
  const warehouseOptions = warehouses.warehouses.filter((w) => w.isActive).map((w) => ({ value: w.id, label: w.name }));
  const setLine = (index: number, patch: Partial<LineDraft>) => setLines((ls) => ls.map((l, i) => (i === index ? { ...l, ...patch } : l)));

  const create = useMutation({
    mutationFn: () =>
      apiClient.syncCreateTransfer(activeCompanyId as string, {
        sourceWarehouseId: source,
        destinationWarehouseId: destination,
        note: note.trim() || undefined,
        lines: lines.map((l) => ({ itemId: l.itemId, lotNumber: l.lot.trim() || undefined, quantity: quantityOf(l) })),
      }),
    onSuccess: onCreated,
    onError: (err) => setError(problemCode(err) === UNAVAILABLE ? t("sync.transfers.unavailable") : getApiErrorMessage(err, t("sync.transfers.create.error"))),
  });

  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent className="sm:max-w-2xl" aria-describedby={undefined}>
        <DialogHeader>
          <DialogTitle>{t("sync.transfers.new")}</DialogTitle>
        </DialogHeader>
        <form
          className="flex flex-col gap-3"
          onSubmit={(e) => {
            e.preventDefault();
            setError(null);
            if (valid) create.mutate();
          }}
        >
          {error && (
            <Alert variant="destructive">
              <AlertDescription>{error}</AlertDescription>
            </Alert>
          )}
          <div className="grid grid-cols-2 gap-3">
            <div className="flex flex-col gap-1">
              <Label>{t("sync.transfers.form.source")}</Label>
              <Select aria-label={t("sync.transfers.form.source")} value={source} onValueChange={setSource} options={warehouseOptions} placeholder={t("sync.transfers.form.choose")} />
            </div>
            <div className="flex flex-col gap-1">
              <Label>{t("sync.transfers.form.destination")}</Label>
              <Select aria-label={t("sync.transfers.form.destination")} value={destination} onValueChange={setDestination} options={warehouseOptions} placeholder={t("sync.transfers.form.choose")} />
            </div>
          </div>
          {sameWarehouse && (
            <Alert variant="destructive">
              <AlertDescription>{t("sync.transfers.form.sameWarehouse")}</AlertDescription>
            </Alert>
          )}
          <div className="flex flex-col gap-2">
            {lines.map((line, index) => (
              <div key={index} className="grid grid-cols-[minmax(12rem,2fr)_8rem_7rem_auto] items-end gap-2">
                <div className="flex flex-col gap-1">
                  {index === 0 && <Label>{t("sync.transfers.form.item")}</Label>}
                  <SearchableSelect
                    value={line.itemId}
                    onChange={(v) => setLine(index, { itemId: v })}
                    aria-label={t("sync.transfers.form.item")}
                    placeholder={t("sync.transfers.form.pickItem")}
                    searchPlaceholder={t("common.search")}
                    options={itemOptions}
                    onSearchChange={itemSearch.onSearchChange}
                  />
                </div>
                <div className="flex flex-col gap-1">
                  {index === 0 && <Label>{t("sync.transfers.form.lot")}</Label>}
                  <Input aria-label={t("sync.transfers.form.lot")} maxLength={LOT_MAX} value={line.lot} onChange={(e) => setLine(index, { lot: e.target.value })} />
                </div>
                <div className="flex flex-col gap-1">
                  {index === 0 && <Label>{t("common.quantity")}</Label>}
                  <Input
                    aria-label={t("common.quantity")}
                    inputMode="decimal"
                    className="text-right tnum"
                    value={line.quantity}
                    onChange={(e) => setLine(index, { quantity: e.target.value })}
                  />
                </div>
                <Button type="button" variant="ghost" size="sm" disabled={lines.length === 1} onClick={() => setLines((ls) => ls.filter((_, i) => i !== index))}>
                  {t("common.remove")}
                </Button>
              </div>
            ))}
            {duplicateLines && (
              <Alert variant="destructive">
                <AlertDescription>{t("sync.transfers.form.duplicateLines")}</AlertDescription>
              </Alert>
            )}
            <div>
              <Button type="button" variant="outline" size="sm" onClick={() => setLines((ls) => [...ls, emptyLine()])}>
                {t("sync.transfers.form.addLine")}
              </Button>
            </div>
          </div>
          <div className="flex flex-col gap-1">
            <Label htmlFor="transfer-note">{t("sync.transfers.form.note")}</Label>
            <Textarea id="transfer-note" rows={2} maxLength={NOTE_MAX} value={note} onChange={(e) => setNote(e.target.value)} />
          </div>
          <DialogFooter>
            <Button type="button" variant="outline" onClick={onClose}>
              {t("common.cancel")}
            </Button>
            <Button type="submit" disabled={!valid || create.isPending}>
              {t("sync.transfers.form.submit")}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
