import { ApiException } from "@pako/shared";
import { toast } from "sonner";

export function isConcurrencyConflict(err: unknown): boolean {
  if (!(err instanceof ApiException) || err.status !== 409) return false;
  const raw = err.response?.trim();
  if (!raw) return true;
  try {
    const parsed = JSON.parse(raw);
    if (typeof parsed !== "object" || parsed === null || Array.isArray(parsed)) return false;
    if (typeof parsed.code === "string") return parsed.code === "ConcurrencyConflict";
    return !parsed.error && !parsed.detail;
  } catch {
    return false;
  }
}

export function toastConcurrencyConflict(message: string, reloadLabel: string, onReload: () => void) {
  toast.error(message, { action: { label: reloadLabel, onClick: onReload } });
}
