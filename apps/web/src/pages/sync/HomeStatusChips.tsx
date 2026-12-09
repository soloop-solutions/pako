import type { HomeResponse } from "@pako/shared";
import { useIntl } from "react-intl";

import { Badge } from "@/components/ui/badge";
import { homeFlags } from "@/pages/sync/homeStatus";

export function HomeStatusChips({ home }: { home: HomeResponse }) {
  const intl = useIntl();
  const t = (id: string) => intl.formatMessage({ id });
  if (home.revokedAt) return <Badge variant="cancelled">{t("sync.homes.status.revoked")}</Badge>;
  const flags = homeFlags(home);
  return (
    <span className="flex flex-wrap items-center gap-1">
      {flags.offline ? <Badge variant="destructive">{t("sync.homes.status.offline")}</Badge> : <Badge variant="success">{t("sync.homes.status.online")}</Badge>}
      {flags.clockSkew && <Badge variant="warning">{t("sync.homes.status.clockSkew")}</Badge>}
      {flags.unsentOld && <Badge variant="warning">{t("sync.homes.status.unsentOld")}</Badge>}
      {flags.fiscalAttention && <Badge variant="destructive">{t("sync.homes.status.fiscal")}</Badge>}
      {home.heldMasterRows > 0 && <Badge variant="info">{intl.formatMessage({ id: "sync.homes.status.held" }, { count: home.heldMasterRows })}</Badge>}
    </span>
  );
}
