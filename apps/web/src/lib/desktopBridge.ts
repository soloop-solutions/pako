import type { DesktopBridge, DesktopPrintBridge, DesktopSyncBridge, DesktopTillNetworkBridge } from "@pako/shared";

const METHODS = ["backupNow", "listBackups", "restoreFromFile", "chooseBackupDir", "getBackupSettings", "openLogFolder"] as const;

export function getDesktopBridge(): DesktopBridge | null {
  if (typeof window === "undefined") return null;
  const candidate = (window as unknown as { pakoDesktop?: unknown }).pakoDesktop;
  if (!candidate || typeof candidate !== "object") return null;
  const bridge = candidate as Record<string, unknown>;
  if (bridge.isDesktop !== true) return null;
  if (!METHODS.every((m) => typeof bridge[m] === "function")) return null;
  return candidate as DesktopBridge;
}

// "Allow tills on this network" (desktop only, and only in builds that have it).
export function getTillNetworkBridge(): DesktopTillNetworkBridge | null {
  const bridge = getDesktopBridge() as (DesktopBridge & Partial<DesktopTillNetworkBridge>) | null;
  if (!bridge || typeof bridge.getTillNetwork !== "function" || typeof bridge.setTillNetwork !== "function") return null;
  return bridge as DesktopTillNetworkBridge;
}

export function getDesktopSyncBridge(): DesktopSyncBridge | null {
  const bridge = getDesktopBridge() as (DesktopBridge & Partial<DesktopSyncBridge>) | null;
  if (!bridge) return null;
  if (typeof bridge.syncPair !== "function" || typeof bridge.syncUnpair !== "function" || typeof bridge.syncStatus !== "function") return null;
  return bridge as DesktopBridge & DesktopSyncBridge;
}

const PRINT_METHODS = ["printReceipt", "listPrinters", "getReceiptPrinter", "setReceiptPrinter"] as const;

// Receipt printing by the desktop shell: on the main PC through pakoDesktop, on a till PC through
// pakoPrint. Null in a browser and in desktop builds that don't have it.
export function getPrintBridge(): DesktopPrintBridge | null {
  if (typeof window === "undefined") return null;
  const w = window as unknown as { pakoDesktop?: unknown; pakoPrint?: unknown };
  for (const candidate of [w.pakoDesktop, w.pakoPrint]) {
    if (!candidate || typeof candidate !== "object") continue;
    const bridge = candidate as Record<string, unknown>;
    if (PRINT_METHODS.every((m) => typeof bridge[m] === "function")) return candidate as DesktopPrintBridge;
  }
  return null;
}
