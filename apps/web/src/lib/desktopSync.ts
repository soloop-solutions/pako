import { useQuery } from "@tanstack/react-query";
import type { IntlShape } from "react-intl";

import { apiClient } from "@/api/client";
import { getDesktopSyncBridge } from "@/lib/desktopBridge";

export const DESKTOP_SYNC_POLL_MS = 30_000;
export const UNSENT_WARNING_MS = 60 * 60 * 1000;
export const DESKTOP_SYNC_API_KEY = ["desktop", "sync", "status"] as const;
export const DESKTOP_SYNC_LOCAL_KEY = ["desktop", "sync", "local"] as const;

const CODE_LENGTH = 8;
const CODE_ALPHABET = /^[0-9A-HJKMNP-TV-Z]+$/;
const LOOPBACK_HOSTS = new Set(["localhost", "127.0.0.1", "[::1]"]);

export function normalizePairingCode(raw: string): string {
  return raw
    .replace(/[\s-]/g, "")
    .toUpperCase()
    .replace(/O/g, "0")
    .replace(/[IL]/g, "1");
}

export function isPairingCodeValid(normalized: string): boolean {
  return normalized.length === CODE_LENGTH && CODE_ALPHABET.test(normalized);
}

export function isCloudUrlValid(raw: string): boolean {
  let url: URL;
  try {
    url = new URL(raw.trim());
  } catch {
    return false;
  }
  if (url.username || url.password || url.search || url.hash) return false;
  if (url.protocol === "https:") return true;
  return url.protocol === "http:" && LOOPBACK_HOSTS.has(url.hostname);
}

export function formatUnsentAge(iso: string | undefined, intl: IntlShape, now: number = Date.now()): string {
  if (!iso) return "";
  const then = new Date(iso).getTime();
  if (Number.isNaN(then)) return "";
  const minutes = Math.max(0, Math.floor((now - then) / 60_000));
  if (minutes < 1) return intl.formatMessage({ id: "sync.till.age.underMinute" });
  if (minutes < 60) return intl.formatMessage({ id: "sync.till.age.minutes" }, { minutes });
  const hours = Math.floor(minutes / 60);
  if (hours < 24) return intl.formatMessage({ id: "sync.till.age.hours" }, { hours, minutes: minutes % 60 });
  return intl.formatMessage({ id: "sync.till.age.days" }, { days: Math.floor(hours / 24), hours: hours % 24 });
}

export function isUnsentOverdue(iso: string | undefined, now: number = Date.now()): boolean {
  if (!iso) return false;
  const then = new Date(iso).getTime();
  return !Number.isNaN(then) && now - then > UNSENT_WARNING_MS;
}

const KNOWN_ERRORS: { match: (message: string) => boolean; id: string }[] = [
  { match: (m) => m.startsWith("PAKO is restoring a backup"), id: "sync.desktop.err.busy" },
  { match: (m) => m.startsWith("Too many pairing attempts"), id: "sync.desktop.err.tooMany" },
  { match: (m) => m.startsWith("Windows cannot protect the cloud credential"), id: "sync.desktop.err.encryption" },
  { match: (m) => m.startsWith("The cloud returned an invalid pairing answer"), id: "sync.desktop.err.invalidAnswer" },
];

export function syncErrorId(message: string): string | null {
  return KNOWN_ERRORS.find((e) => e.match(message))?.id ?? null;
}

export function useDesktopSyncApiStatus() {
  const bridge = getDesktopSyncBridge();
  return useQuery({
    queryKey: DESKTOP_SYNC_API_KEY,
    queryFn: () => apiClient.desktopSyncStatus(),
    enabled: bridge !== null,
    refetchInterval: DESKTOP_SYNC_POLL_MS,
    retry: false,
  });
}

export function useDesktopSyncLocalStatus() {
  const bridge = getDesktopSyncBridge();
  return useQuery({
    queryKey: DESKTOP_SYNC_LOCAL_KEY,
    queryFn: () => bridge!.syncStatus(),
    enabled: bridge !== null,
    refetchInterval: DESKTOP_SYNC_POLL_MS,
    retry: false,
  });
}
