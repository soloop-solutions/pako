import { useMemo, useState, type FormEvent } from "react";
import type { ColumnDef } from "@tanstack/react-table";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { ApiException, type HomeResponse } from "@pako/shared";
import { Server } from "lucide-react";
import { useIntl } from "react-intl";
import { toast } from "sonner";

import { apiClient, getApiErrorMessage } from "@/api/client";
import { DataGrid } from "@/components/data-grid/DataGrid";
import { serverSideColumns, usePagedGrid } from "@/components/data-grid/usePagedGrid";
import { PageHeader } from "@/components/list/PageHeader";
import { Alert, AlertDescription } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { useConfirm } from "@/components/ui/confirm-context";
import { Dialog, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { EmptyState } from "@/components/ui/empty-state";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { useCompany } from "@/context/CompanyContext";
import { useMyAccess } from "@/hooks/useMyAccess";
import { HomeStatusChips } from "@/pages/sync/HomeStatusChips";
import { PairingCodeDialog, type IssuedCode } from "@/pages/sync/PairingCodeDialog";
import { formatDateTime, syncHomePath } from "@/pages/sync/homeStatus";

export function Homes() {
  const intl = useIntl();
  const t = (id: string, values?: Record<string, string | number>) => intl.formatMessage({ id }, values);
  const { activeCompanyId } = useCompany();
  const { canApprove } = useMyAccess();
  const confirm = useConfirm();
  const queryClient = useQueryClient();
  const [creating, setCreating] = useState(false);
  const [issued, setIssued] = useState<IssuedCode | null>(null);
  const allowed = canApprove("inventory");

  const paged = usePagedGrid<HomeResponse>({
    gridId: "sync-homes",
    enabled: !!activeCompanyId && allowed,
    queryKey: ["sync-homes", activeCompanyId],
    fetchPage: async ({ page, pageSize }) => {
      const result = await apiClient.syncHomes(activeCompanyId as string, page, pageSize);
      return { items: result.items, total: result.total };
    },
  });

  const refresh = () => queryClient.invalidateQueries({ queryKey: ["sync-homes"] });

  const issueCode = useMutation({
    gcTime: 0,
    mutationFn: async (home: { id: string; name: string }) => {
      const result = await apiClient.syncPairingCode(activeCompanyId as string, home.id);
      return { homeName: home.name, code: result.code, expiresAt: result.expiresAt };
    },
    onSuccess: (code) => setIssued(code),
    onError: (err) => toast.error(getApiErrorMessage(err, t("sync.homes.pairing.error"))),
  });

  const revoke = useMutation({
    mutationFn: (home: HomeResponse) => apiClient.syncRevokeHome(activeCompanyId as string, home.id),
    onSuccess: () => {
      toast.success(t("sync.homes.revoked.toast"));
      void refresh();
    },
    onError: (err) => toast.error(getApiErrorMessage(err, t("sync.homes.revoke.error"))),
  });

  const columns = useMemo<ColumnDef<HomeResponse>[]>(() => {
    const t = (id: string) => intl.formatMessage({ id });
    return serverSideColumns<HomeResponse>(
        [
          { accessorKey: "name", header: t("sync.homes.col.name") },
          { id: "status", header: t("sync.homes.col.status"), cell: ({ row }) => <HomeStatusChips home={row.original} /> },
          {
            id: "lastSeen",
            header: t("sync.homes.col.lastSeen"),
            cell: ({ row }) => formatDateTime(row.original.lastSeenAt) || t("sync.homes.neverSeen"),
          },
          { id: "appVersion", header: t("sync.homes.col.version"), cell: ({ row }) => row.original.appVersion ?? "" },
          { accessorKey: "unsentEvents", header: t("sync.homes.col.unsent") },
        ],
        [],
      );
  }, [intl]);

  if (!activeCompanyId) return <p className="text-muted-foreground">{t("common.selectCompanyFirst")}</p>;

  const error = paged.query.error;
  const forbidden = !allowed || (error instanceof ApiException && error.status === 403);

  return (
    <div className="flex flex-col gap-4">
      <PageHeader
        title={t("sync.homes.title")}
        description={t("sync.homes.description")}
        newAction={allowed ? { label: t("sync.homes.create"), onClick: () => setCreating(true) } : undefined}
      />
      {forbidden ? (
        <Alert variant="destructive">
          <AlertDescription>{t("sync.homes.forbidden")}</AlertDescription>
        </Alert>
      ) : error ? (
        <Alert variant="destructive">
          <AlertDescription>{getApiErrorMessage(error, t("sync.homes.loadError"))}</AlertDescription>
        </Alert>
      ) : paged.query.isSuccess && paged.total === 0 ? (
        <EmptyState
          icon={Server}
          title={t("sync.homes.empty.title")}
          description={t("sync.homes.empty.description")}
          actions={<Button onClick={() => setCreating(true)}>{t("sync.homes.create")}</Button>}
        />
      ) : (
        <DataGrid
          gridId="sync-homes"
          columns={columns}
          data={paged.items}
          rowCount={paged.total}
          isLoading={paged.query.isPending}
          getRowId={(h) => h.id}
          getRowLink={(h) => syncHomePath(h.id)}
          getRowClassName={(h) => (h.revokedAt ? "text-muted-foreground" : undefined)}
          rowActions={(h) =>
            h.revokedAt ? null : (
              <span className="flex gap-1">
                <Button size="sm" variant="outline" disabled={issueCode.isPending} onClick={() => issueCode.mutate({ id: h.id, name: h.name })}>
                  {t("sync.homes.pairing.new")}
                </Button>
                <Button
                  size="sm"
                  variant="outline"
                  onClick={() => confirm(t("sync.homes.revoke.confirm", { name: h.name }), () => revoke.mutate(h), { destructive: true, confirmLabel: t("sync.homes.revoke") })}
                >
                  {t("sync.homes.revoke")}
                </Button>
              </span>
            )
          }
        />
      )}
      {creating && (
        <CreateHomeDialog
          onClose={() => setCreating(false)}
          onCreated={(code) => {
            setCreating(false);
            setIssued(code);
            void refresh();
          }}
        />
      )}
      {issued && (
        <PairingCodeDialog
          issued={issued}
          onClose={() => {
            setIssued(null);
            issueCode.reset();
          }}
        />
      )}
    </div>
  );
}

function CreateHomeDialog({ onClose, onCreated }: { onClose: () => void; onCreated: (code: IssuedCode) => void }) {
  const intl = useIntl();
  const t = (id: string) => intl.formatMessage({ id });
  const { activeCompanyId } = useCompany();
  const [name, setName] = useState("");
  const [error, setError] = useState<string | null>(null);
  const create = useMutation({
    gcTime: 0,
    mutationFn: async () => {
      const home = await apiClient.syncCreateHome(activeCompanyId as string, { name: name.trim() });
      const result = await apiClient.syncPairingCode(activeCompanyId as string, home.id);
      return { homeName: home.name, code: result.code, expiresAt: result.expiresAt };
    },
    onSuccess: onCreated,
    onError: (err) => setError(getApiErrorMessage(err, t("sync.homes.create.error"))),
  });

  function submit(e: FormEvent) {
    e.preventDefault();
    setError(null);
    create.mutate();
  }

  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent className="sm:max-w-md" aria-describedby={undefined}>
        <DialogHeader>
          <DialogTitle>{t("sync.homes.create.title")}</DialogTitle>
        </DialogHeader>
        <form className="flex flex-col gap-3" onSubmit={submit}>
          {error && (
            <Alert variant="destructive">
              <AlertDescription>{error}</AlertDescription>
            </Alert>
          )}
          <div className="flex flex-col gap-1">
            <Label htmlFor="home-name">{t("sync.homes.create.name")}</Label>
            <Input id="home-name" required autoFocus maxLength={120} value={name} onChange={(e) => setName(e.target.value)} />
          </div>
          <DialogFooter>
            <Button type="button" variant="outline" onClick={onClose}>
              {t("common.cancel")}
            </Button>
            <Button type="submit" disabled={!name.trim() || create.isPending}>
              {t("sync.homes.create.submit")}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
