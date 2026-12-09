import type { HomeResponse } from "@pako/shared";

const SKEW_LIMIT_MS = 5 * 60_000;
const UNSENT_LIMIT_MS = 60 * 60_000;

export const syncHomePath = (id: string) => `/sync/homes/${id}`;

export interface HomeFlags {
  offline: boolean;
  clockSkew: boolean;
  unsentOld: boolean;
  fiscalAttention: boolean;
}

export function homeFlags(home: HomeResponse, now = Date.now()): HomeFlags {
  if (home.revokedAt) return { offline: false, clockSkew: false, unsentOld: false, fiscalAttention: false };
  const skew = home.clockSkewMs ?? 0;
  const oldest = home.oldestUnsentAt ? new Date(home.oldestUnsentAt).getTime() - skew : undefined;
  const fiscal = home.fiscal;
  return {
    offline: home.offline,
    clockSkew: Math.abs(skew) > SKEW_LIMIT_MS,
    unsentOld: oldest !== undefined && now - oldest > UNSENT_LIMIT_MS,
    fiscalAttention: !!fiscal && (fiscal.past24h > 0 || fiscal.past36h > 0 || fiscal.overdue > 0 || fiscal.rejected > 0),
  };
}

export function formatDateTime(iso: string | undefined): string {
  if (!iso) return "";
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return "";
  const p = (n: number) => String(n).padStart(2, "0");
  return `${p(d.getDate())}.${p(d.getMonth() + 1)}.${d.getFullYear()} ${p(d.getHours())}:${p(d.getMinutes())}`;
}

export function formatCountdown(ms: number): string {
  const total = Math.max(0, Math.ceil(ms / 1000));
  return `${String(Math.floor(total / 60)).padStart(2, "0")}:${String(total % 60).padStart(2, "0")}`;
}
