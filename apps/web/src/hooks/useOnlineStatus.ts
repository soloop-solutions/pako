import { useSyncExternalStore } from "react";
import { getDesktopBridge } from "@/lib/desktopBridge";

function subscribe(cb: () => void) {
  window.addEventListener("online", cb);
  window.addEventListener("offline", cb);
  return () => {
    window.removeEventListener("online", cb);
    window.removeEventListener("offline", cb);
  };
}

/**
 * Whether PAKO's server can be reached, as far as the browser can tell. In the desktop app the
 * server (and Sef.Local, which signs coupons offline) runs on this PC, so losing the internet does
 * not make the till offline: it keeps selling and Sef.Local sends the coupons to ATK later.
 */
export function isServerReachable(): boolean {
  return getDesktopBridge() !== null || navigator.onLine;
}

/** Reactive version of isServerReachable. */
export function useOnlineStatus(): boolean {
  return useSyncExternalStore(subscribe, isServerReachable, () => true);
}
