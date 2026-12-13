import { ApiException } from "@pako/shared";

const KEY_UNREADABLE_TEXTS = [
  "The fiscal service cannot read this register's signing key. Contact support before onboarding it again.",
  "Shërbimi fiskal nuk mund ta lexojë çelësin e nënshkrimit të kësaj arke. Kontaktoni mbështetjen para se ta regjistroni përsëri.",
];

export function isSefKeyUnreadable(err: unknown): boolean {
  if (!(err instanceof ApiException) || err.status !== 409) return false;
  const raw = err.response?.trim();
  if (!raw) return false;
  let text = raw;
  try {
    const parsed = JSON.parse(raw);
    if (typeof parsed === "string") text = parsed;
  } catch {
    text = raw;
  }
  return KEY_UNREADABLE_TEXTS.includes(text);
}
