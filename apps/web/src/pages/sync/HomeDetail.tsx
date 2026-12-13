import { useState, type FormEvent } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ApiException, type HomeResponse } from "@pako/shared";
import { useIntl } from "react-intl";
import { Link, useParams } from "react-router-dom";
import { toast } from "sonner";

import { apiClient, getApiErrorMessage } from "@/api/client";
import { PageHeader } from "@/components/list/PageHeader";
import { Alert, AlertDescription } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { useCompany } from "@/context/CompanyContext";
import { useMyAccess } from "@/hooks/useMyAccess";
import { useWarehouses } from "@/hooks/useStock";
import { HomeStatusChips } from "@/pages/sync/HomeStatusChips";
import { formatDateTime } from "@/pages/sync/homeStatus";

const CLOUD = "cloud";

export function HomeDetail() {
  const intl = useIntl();
  const t = (id: string, values?: Record<string, string | number>) => intl.formatMessage({ id }, values);
  const { homeId } = useParams();
  const { activeCompanyId } = useCompany();
  const { canApprove } = useMyAccess();
  const allowed = canApprove("inventory");
  const query = useQuery({
    queryKey: ["sync-homes", "detail", activeCompanyId],
    queryFn: () => apiClient.syncHomes(activeCompanyId as string, 1, 200),
    enabled: !!activeCompanyId && allowed,
  });

  if (!activeCompanyId) return <p className="text-muted-foreground">{t("common.selectCompanyFirst")}</p>;

  const home = query.data?.items.find((h) => h.id === homeId);
  const forbidden = !allowed || (query.error instanceof ApiException && query.error.status === 403);

  return (
    <div className="flex flex-col gap-4">
      <PageHeader title={home?.name ?? t("sync.homes.title")} description={t("sync.homes.description")} />
      <Link className="text-sm text-primary underline" to="/sync/homes">
        {t("sync.homes.detail.back")}
      </Link>
      {forbidden ? (
        <Alert variant="destructive">
          <AlertDescription>{t("sync.homes.forbidden")}</AlertDescription>
        </Alert>
      ) : query.error ? (
        <Alert variant="destructive">
          <AlertDescription>{getApiErrorMessage(query.error, t("sync.homes.loadError"))}</AlertDescription>
        </Alert>
      ) : query.isSuccess && !home ? (
        <p className="text-muted-foreground">{t("sync.homes.detail.notFound")}</p>
      ) : home ? (
        <>
          <Card>
            <CardContent className="flex flex-col gap-2 pt-6 text-sm">
              <HomeStatusChips home={home} />
              <span>
                {t("sync.homes.col.lastSeen")}: {formatDateTime(home.lastSeenAt) || t("sync.homes.neverSeen")}
              </span>
              {home.appVersion && <span>{t("sync.homes.detail.version", { version: home.appVersion })}</span>}
              <span>{t("sync.homes.detail.unsent", { count: home.unsentEvents })}</span>
              <span>{t("sync.homes.detail.applied", { seq: home.appliedThrough })}</span>
              {home.fiscal && (
                <span>{t("sync.homes.detail.fiscal", { pending: home.fiscal.pending, overdue: home.fiscal.overdue, rejected: home.fiscal.rejected })}</span>
              )}
            </CardContent>
          </Card>
          <SettingsCard key={home.id} homeId={home.id} initialHours={home.offlineAfterHours} />
          <WarehousesCard key={home.id} homeId={home.id} homes={query.data?.items ?? []} />
        </>
      ) : null}
    </div>
  );
}

function SettingsCard({ homeId, initialHours }: { homeId: string; initialHours: number }) {
  const intl = useIntl();
  const t = (id: string) => intl.formatMessage({ id });
  const { activeCompanyId } = useCompany();
  const queryClient = useQueryClient();
  const [text, setText] = useState(String(initialHours));
  const [error, setError] = useState<string | null>(null);
  const hours = /^\d+$/.test(text.trim()) ? Number(text.trim()) : NaN;
  const valid = Number.isInteger(hours) && hours >= 1 && hours <= 168;

  const save = useMutation({
    mutationFn: () => apiClient.syncHomeSettings(activeCompanyId as string, homeId, { offlineAfterHours: hours }),
    onSuccess: () => {
      toast.success(t("sync.homes.settings.saved"));
      void queryClient.invalidateQueries({ queryKey: ["sync-homes"] });
    },
    onError: (err) => setError(getApiErrorMessage(err, t("sync.homes.settings.error"))),
  });

  function submit(e: FormEvent) {
    e.preventDefault();
    setError(null);
    if (valid) save.mutate();
  }

  return (
    <Card>
      <CardHeader>
        <CardTitle>{t("sync.homes.settings.title")}</CardTitle>
      </CardHeader>
      <CardContent>
        <form className="flex max-w-sm flex-col gap-3" onSubmit={submit}>
          {error && (
            <Alert variant="destructive">
              <AlertDescription>{error}</AlertDescription>
            </Alert>
          )}
          <div className="flex flex-col gap-1">
            <Label htmlFor="offline-after">{t("sync.homes.settings.offlineAfter")}</Label>
            <Input
              id="offline-after"
              inputMode="numeric"
              value={text}
              aria-invalid={!valid}
              aria-describedby="offline-after-hint"
              onChange={(e) => setText(e.target.value)}
            />
            <p id="offline-after-hint" className={valid ? "text-xs text-muted-foreground" : "text-xs text-destructive"}>
              {valid ? t("sync.homes.settings.offlineAfter.hint") : t("sync.homes.settings.invalid")}
            </p>
          </div>
          <div>
            <Button type="submit" disabled={!valid || save.isPending}>
              {t("sync.homes.settings.save")}
            </Button>
          </div>
        </form>
      </CardContent>
    </Card>
  );
}

function WarehousesCard({ homeId, homes }: { homeId: string; homes: HomeResponse[] }) {
  const intl = useIntl();
  const t = (id: string, values?: Record<string, string>) => intl.formatMessage({ id }, values);
  const { activeCompanyId } = useCompany();
  const warehouses = useWarehouses();
  const current = useQuery({
    queryKey: ["sync-warehouse-homes", activeCompanyId],
    queryFn: () => apiClient.syncWarehouseHomes(activeCompanyId as string),
    enabled: !!activeCompanyId,
  });
  const queryClient = useQueryClient();
  const [error, setError] = useState<string | null>(null);

  const assign = useMutation({
    mutationFn: ({ warehouseId, value }: { warehouseId: string; value: string }) =>
      apiClient.syncWarehouseHome(activeCompanyId as string, warehouseId, { homeId: value === CLOUD ? undefined : value }),
    onSuccess: () => {
      setError(null);
      void queryClient.invalidateQueries({ queryKey: ["sync-warehouse-homes"] });
      toast.success(t("sync.homes.warehouses.assigned"));
    },
    onError: (err) => setError(getApiErrorMessage(err, t("sync.homes.warehouses.error"))),
  });

  const assignedTo = new Map((current.data ?? []).map((a) => [a.warehouseId, a.homeId]));
  const others = [...new Set(assignedTo.values())]
    .filter((id) => id !== homeId)
    .map((id) => ({ value: id, label: homes.find((h) => h.id === id)?.name ?? t("sync.homes.warehouses.otherHome") }));
  const options = [
    { value: homeId, label: t("sync.homes.warehouses.thisHome") },
    { value: CLOUD, label: t("sync.homes.warehouses.cloud") },
    ...others,
  ];
  const list = warehouses.data ?? [];

  return (
    <Card>
      <CardHeader>
        <CardTitle>{t("sync.homes.warehouses.title")}</CardTitle>
        <CardDescription>{t("sync.homes.warehouses.description")}</CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {error && (
          <Alert variant="destructive">
            <AlertDescription>{error}</AlertDescription>
          </Alert>
        )}
        {warehouses.isSuccess && list.length === 0 && <p className="text-sm text-muted-foreground">{t("sync.homes.warehouses.empty")}</p>}
        <ul className="flex flex-col divide-y">
          {list.map((w) => (
            <li key={w.id} className="flex items-center justify-between gap-3 py-2">
              <span className="text-sm">
                {w.name} <span className="text-muted-foreground">({w.code})</span>
              </span>
              <Select
                className="w-48"
                aria-label={t("sync.homes.warehouses.aria", { name: w.name })}
                value={current.isSuccess ? (assignedTo.get(w.id) ?? CLOUD) : ""}
                placeholder={t("sync.homes.warehouses.choose")}
                options={options}
                searchable={false}
                disabled={assign.isPending}
                onValueChange={(value) => assign.mutate({ warehouseId: w.id, value })}
              />
            </li>
          ))}
        </ul>
      </CardContent>
    </Card>
  );
}
