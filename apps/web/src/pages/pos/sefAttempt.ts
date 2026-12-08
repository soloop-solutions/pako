import { ApiException, type PosOrderRequest } from "@pako/shared";

const storageKey = (registerId: string) => `pako.pos.sefAttempt.${registerId}`;

export function loadSefAttempt(registerId: string): PosOrderRequest | null {
  const raw = sessionStorage.getItem(storageKey(registerId));
  if (!raw) return null;
  try {
    return JSON.parse(raw) as PosOrderRequest;
  } catch {
    return null;
  }
}

export function saveSefAttempt(registerId: string, request: PosOrderRequest) {
  sessionStorage.setItem(storageKey(registerId), JSON.stringify(request));
}

export function clearSefAttempt(registerId: string) {
  sessionStorage.removeItem(storageKey(registerId));
}

function isApiRefusal(err: ApiException) {
  try {
    return typeof JSON.parse(err.response) === "string";
  } catch {
    return false;
  }
}

export const isSefUnavailable = (err: unknown) =>
  !(err instanceof ApiException) || [503, 504].includes(err.status) || (err.status === 502 && !isApiRefusal(err));
