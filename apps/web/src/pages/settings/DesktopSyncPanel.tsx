import { useState } from "react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { useIntl } from "react-intl";

import { apiClient, getApiErrorMessage } from "@/api/client";
import { Alert, AlertDescription } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { useConfirm } from "@/components/ui/confirm-context";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { useCompany } from "@/context/CompanyContext";
import { useIsCompanyAdmin } from "@/hooks/useIsCompanyAdmin";
import { getDesktopSyncBridge } from "@/lib/desktopBridge";
import {
  DESKTOP_SYNC_API_KEY,
  DESKTOP_SYNC_LOCAL_KEY,
  formatUnsentAge,
  isCloudUrlValid,
  isPairingCodeValid,
  isUnsentOverdue,
  normalizePairingCode,
  syncErrorId,
  useDesktopSyncApiStatus,
  useDesktopSyncLocalStatus,
} from "@/lib/desktopSync";
import { formatDateTime } from "@/lib/format";
import { cn } from "@/lib/utils";

function hostOf(url: string | undefined): string {
  if (!url) return "";
  try {
    return new URL(url).host;
  } catch {
    return url;
  }
}

function Stat({ label, hint, children, tone }: { label: string; hint?: string; children: React.ReactNode; tone?: "warning" }) {
  return (
    <div className="flex flex-col gap-0.5">
      <dt className="text-xs text-muted-foreground">{label}</dt>
      <dd className={cn("text-sm", tone === "warning" && "text-warning-foreground")}>{children}</dd>
      {hint && <p className="text-xs text-muted-foreground">{hint}</p>}
    </div>
  );
}

function PairForm() {
  const intl = useIntl();
  const t = (id: string, values?: Record<string, string | number>) => intl.formatMessage({ id }, values);
  const queryClient = useQueryClient();
  const { companies, activeCompanyId } = useCompany();
  const [cloudUrl, setCloudUrl] = useState("");
  const [code, setCode] = useState("");
  const companyId = activeCompanyId ?? "";
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const normalized = normalizePairingCode(code);
  const urlOk = cloudUrl.trim() === "" || isCloudUrlValid(cloudUrl);
  const codeOk = code === "" || isPairingCodeValid(normalized);
  const ready = isCloudUrlValid(cloudUrl) && isPairingCodeValid(normalized) && companyId !== "" && !busy;

  async function submit() {
    const bridge = getDesktopSyncBridge();
    if (!bridge || !ready) return;
    setBusy(true);
    setError(null);
    try {
      const result = await bridge.syncPair(cloudUrl.trim(), normalized, companyId);
      if (result.ok) {
        queryClient.setQueryData(DESKTOP_SYNC_LOCAL_KEY, result.status);
        void queryClient.invalidateQueries({ queryKey: DESKTOP_SYNC_API_KEY });
      } else {
        const id = syncErrorId(result.error);
        setError(id ? t(id) : result.error);
      }
    } catch (err) {
      setError(err instanceof Error && err.message ? err.message : t("sync.desktop.err.generic"));
    } finally {
      setCode("");
      setBusy(false);
    }
  }

  return (
    <form
      className="flex max-w-md flex-col gap-3"
      onSubmit={(e) => {
        e.preventDefault();
        void submit();
      }}
    >
      <h3 className="text-sm font-medium">{t("sync.desktop.pair.title")}</h3>
      {error && (
        <Alert variant="destructive">
          <AlertDescription>{error}</AlertDescription>
        </Alert>
      )}
      <div className="flex flex-col gap-1">
        <Label htmlFor="sync-cloud-url">{t("sync.desktop.pair.cloudUrl")}</Label>
        <Input id="sync-cloud-url" inputMode="url" autoComplete="off" value={cloudUrl} aria-invalid={!urlOk} onChange={(e) => setCloudUrl(e.target.value)} />
        {!urlOk && <p className="text-xs text-destructive">{t("sync.desktop.pair.cloudUrl.invalid")}</p>}
      </div>
      <div className="flex flex-col gap-1">
        <Label htmlFor="sync-code">{t("sync.desktop.pair.code")}</Label>
        <Input
          id="sync-code"
          autoComplete="off"
          spellCheck={false}
          className="font-mono uppercase"
          value={code}
          aria-invalid={!codeOk}
          onChange={(e) => setCode(e.target.value)}
        />
        {codeOk ? <p className="text-xs text-muted-foreground">{t("sync.desktop.pair.code.hint")}</p> : <p className="text-xs text-destructive">{t("sync.desktop.pair.code.invalid")}</p>}
      </div>
      <div className="flex flex-col gap-1">
        <Label htmlFor="sync-company">{t("sync.desktop.pair.company")}</Label>
        <Select
          id="sync-company"
          aria-label={t("sync.desktop.pair.company")}
          value={companyId}
          onValueChange={() => {}}
          options={companies.filter((c) => c.id === companyId).map((c) => ({ value: c.id, label: c.name }))}
        />
        <p className="text-xs text-muted-foreground">{t("sync.desktop.pair.company.hint")}</p>
      </div>
      <div>
        <Button type="submit" disabled={!ready}>
          {busy ? t("sync.desktop.pair.working") : t("sync.desktop.pair.submit")}
        </Button>
      </div>
    </form>
  );
}

export function DesktopSyncPanel() {
  const intl = useIntl();
  const t = (id: string, values?: Record<string, string | number>) => intl.formatMessage({ id }, values);
  const confirm = useConfirm();
  const queryClient = useQueryClient();
  const { activeCompanyId } = useCompany();
  const { isAdmin } = useIsCompanyAdmin(activeCompanyId);
  const bridge = getDesktopSyncBridge();
  const local = useDesktopSyncLocalStatus();
  const api = useDesktopSyncApiStatus();
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);

  const unpair = useMutation({
    mutationFn: async () => {
      const result = await bridge!.syncUnpair();
      if (!result.ok) throw new Error(result.error);
      return result.status;
    },
    onSuccess: (status) => {
      queryClient.setQueryData(DESKTOP_SYNC_LOCAL_KEY, status);
      void queryClient.invalidateQueries({ queryKey: DESKTOP_SYNC_API_KEY });
      setNotice(t("sync.desktop.unpair.done"));
    },
    onError: (err: unknown) => {
      const message = err instanceof Error ? err.message : "";
      const id = syncErrorId(message);
      setError(id ? t(id) : message || t("sync.desktop.err.generic"));
    },
  });

  const resync = useMutation({
    mutationFn: () => apiClient.desktopSyncRebase(),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: DESKTOP_SYNC_API_KEY });
      setNotice(t("sync.desktop.resync.done"));
    },
    onError: (err: unknown) => setError(getApiErrorMessage(err, t("sync.desktop.resync.error"))),
  });

  if (!bridge || !local.data) return null;
  const status = local.data;
  const info = api.data;
  const overdue = isUnsentOverdue(info?.oldestUnsentAt);
  const age = formatUnsentAge(info?.oldestUnsentAt, intl);

  return (
    <Card id="cloud-sync">
      <CardHeader>
        <CardTitle>{t("sync.desktop.title")}</CardTitle>
        <CardDescription>{t("sync.desktop.description")}</CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        {error && (
          <Alert variant="destructive">
            <AlertDescription>{error}</AlertDescription>
          </Alert>
        )}
        {notice && (
          <p className="text-sm text-muted-foreground" role="status">
            {notice}
          </p>
        )}
        <div className="flex items-center gap-2">
          <Badge variant={status.paired ? "default" : "secondary"}>{status.paired ? t("sync.desktop.paired") : t("sync.desktop.notPaired")}</Badge>
          {!status.paired && status.reason && <span className="text-xs text-warning-foreground">{t(`sync.desktop.reason.${status.reason}`)}</span>}
        </div>

        {status.paired && (
          <>
            <dl className="grid gap-3 sm:grid-cols-2">
              <Stat label={t("sync.desktop.cloud")}>{hostOf(status.cloudUrl)}</Stat>
              <Stat label={t("sync.desktop.home")}>
                <span className="font-mono text-xs">{status.homeId}</span>
              </Stat>
              {info?.paired && (
                <>
                  <Stat label={t("sync.desktop.lastAck")}>{info.lastAckAt ? formatDateTime(info.lastAckAt) : t("sync.desktop.never")}</Stat>
                  <Stat label={t("sync.desktop.unsent")}>
                    <span>{t("sync.desktop.unsent.value", { count: info.unsent })}</span>
                    {info.unsent > 0 && age && (
                      <span className={cn("ml-2", overdue && "text-warning-foreground")}>{t("sync.desktop.unsent.oldest", { age })}</span>
                    )}
                  </Stat>
                  <Stat label={t("sync.desktop.epoch")}>
                    <span className="font-mono text-xs">{info.epochId ?? ""}</span>
                  </Stat>
                  <Stat label={t("sync.desktop.unhomedMoves")} hint={t("sync.desktop.unhomedMoves.hint")} tone={info.movesInUnhomedWarehouses > 0 ? "warning" : undefined}>
                    {info.movesInUnhomedWarehouses}
                  </Stat>
                  <Stat label={t("sync.desktop.held")} hint={t("sync.desktop.held.hint")}>
                    {info.heldMasterRows}
                  </Stat>
                </>
              )}
            </dl>
            {info?.paired && info.lastError && <p className="text-xs text-destructive">{t("sync.desktop.lastError", { error: info.lastError })}</p>}
            {api.isError && <p className="text-xs text-destructive">{t("sync.desktop.statusError")}</p>}
          </>
        )}

        {!isAdmin && <p className="text-xs text-muted-foreground">{t("sync.desktop.adminOnly")}</p>}

        {isAdmin && status.paired && (
          <div className="flex flex-wrap gap-2">
            <Button
              type="button"
              variant="outline"
              disabled={resync.isPending}
              onClick={() => {
                setError(null);
                setNotice(null);
                confirm(t("sync.desktop.resync.confirm"), () => resync.mutate());
              }}
            >
              {t("sync.desktop.resync")}
            </Button>
            <Button
              type="button"
              variant="destructive"
              disabled={unpair.isPending}
              onClick={() => {
                setError(null);
                setNotice(null);
                confirm(t("sync.desktop.unpair.confirm"), () => unpair.mutate(), { destructive: true });
              }}
            >
              {t("sync.desktop.unpair")}
            </Button>
          </div>
        )}

        {isAdmin && !status.paired && <PairForm />}
      </CardContent>
    </Card>
  );
}
