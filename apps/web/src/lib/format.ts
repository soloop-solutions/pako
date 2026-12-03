import { formatDisplayDate } from "@/lib/dates";

export const EMPTY_VALUE = "—";

type Separators = { group: string; decimal: string };

const SEPARATORS: Record<string, Separators> = {
  en: { group: ",", decimal: "." },
  sq: { group: ",", decimal: "." },
};

let activeLocale = "en";

export function setFormatLocale(locale: string | undefined): void {
  activeLocale = locale?.toLowerCase().startsWith("sq") ? "sq" : "en";
}

export function getFormatLocale(): string {
  return activeLocale;
}

function separatorsFor(locale?: string): Separators {
  const key = (locale ?? activeLocale).toLowerCase().startsWith("sq") ? "sq" : "en";
  return SEPARATORS[key];
}

function roundHalfUp(abs: number, digits: number): number {
  const factor = 10 ** digits;
  return Math.round(Number((abs * factor).toPrecision(15))) / factor;
}

function isMissing(value: number | null | undefined): value is null | undefined {
  return value === null || value === undefined || Number.isNaN(value) || !Number.isFinite(value);
}

export interface NumberFormatOptions {
  minFractionDigits?: number;
  maxFractionDigits?: number;
  locale?: string;
  showPlus?: boolean;
}

export function formatNumber(value: number | null | undefined, options: NumberFormatOptions = {}): string {
  if (isMissing(value)) return EMPTY_VALUE;
  const min = options.minFractionDigits ?? 0;
  const max = Math.max(options.maxFractionDigits ?? 4, min);
  const { group, decimal } = separatorsFor(options.locale);
  const rounded = roundHalfUp(Math.abs(value), max);
  const [intPart, fraction = ""] = rounded.toFixed(max).split(".");
  let trimmed = fraction;
  while (trimmed.length > min && trimmed.endsWith("0")) trimmed = trimmed.slice(0, -1);
  const grouped = intPart.replace(/\B(?=(\d{3})+(?!\d))/g, group);
  const body = trimmed ? `${grouped}${decimal}${trimmed}` : grouped;
  if (rounded === 0) return body;
  if (value < 0) return `-${body}`;
  return options.showPlus ? `+${body}` : body;
}

export function formatQuantity(value: number | null | undefined, maxFractionDigits = 4): string {
  return formatNumber(value, { maxFractionDigits });
}

export function formatInteger(value: number | null | undefined): string {
  return formatNumber(value, { maxFractionDigits: 0 });
}

export function formatMoney(value: number | null | undefined): string {
  return formatNumber(value, { minFractionDigits: 2, maxFractionDigits: 2 });
}

export function formatPrice(value: number | null | undefined): string {
  return formatNumber(value, { minFractionDigits: 2, maxFractionDigits: 4 });
}

export function formatPercent(percentValue: number | null | undefined, maxFractionDigits = 2): string {
  if (isMissing(percentValue)) return EMPTY_VALUE;
  return `${formatNumber(percentValue, { maxFractionDigits })}%`;
}

export function formatRate(fraction: number | null | undefined, maxFractionDigits = 2): string {
  if (isMissing(fraction)) return EMPTY_VALUE;
  return formatPercent(Number((fraction * 100).toPrecision(12)), maxFractionDigits);
}

export function formatCompact(value: number | null | undefined): string {
  if (isMissing(value)) return EMPTY_VALUE;
  const abs = Math.abs(value);
  const sign = value < 0 ? "-" : "";
  const tiers: Array<[number, string]> = [[1e9, "B"], [1e6, "M"], [1e3, "K"]];
  for (const [size, suffix] of tiers) {
    if (abs >= size) return `${sign}${formatNumber(abs / size, { maxFractionDigits: 1 })}${suffix}`;
  }
  return formatNumber(value, { maxFractionDigits: 1 });
}

const pad = (n: number) => String(n).padStart(2, "0");

const ISO_DATE_ONLY = /^\d{4}-\d{2}-\d{2}$/;
const ISO_MIDNIGHT = /^(\d{4}-\d{2}-\d{2})T00:00(:00(\.0+)?)?$/;

export type DateInput = string | number | Date | null | undefined;

function toDate(value: DateInput): Date | null {
  if (value === null || value === undefined || value === "") return null;
  const date = value instanceof Date ? value : new Date(value);
  return Number.isNaN(date.getTime()) ? null : date;
}

interface ZonedParts {
  day: string;
  month: string;
  year: string;
  hour: string;
  minute: string;
  second: string;
}

function partsOf(date: Date, timeZone?: string): ZonedParts {
  if (!timeZone) {
    return {
      day: pad(date.getDate()),
      month: pad(date.getMonth() + 1),
      year: String(date.getFullYear()).padStart(4, "0"),
      hour: pad(date.getHours()),
      minute: pad(date.getMinutes()),
      second: pad(date.getSeconds()),
    };
  }
  const found: Record<string, string> = {};
  new Intl.DateTimeFormat("en-GB", {
    timeZone,
    hourCycle: "h23",
    year: "numeric",
    month: "2-digit",
    day: "2-digit",
    hour: "2-digit",
    minute: "2-digit",
    second: "2-digit",
  })
    .formatToParts(date)
    .forEach((p) => {
      found[p.type] = p.value;
    });
  return { day: found.day, month: found.month, year: found.year, hour: found.hour, minute: found.minute, second: found.second };
}

export interface DateFormatOptions {
  timeZone?: string;
}

export function formatDate(value: DateInput, options: DateFormatOptions = {}): string {
  if (typeof value === "string" && ISO_DATE_ONLY.test(value)) return formatDisplayDate(value) || EMPTY_VALUE;
  if (typeof value === "string") {
    const midnight = ISO_MIDNIGHT.exec(value);
    if (midnight) return formatDisplayDate(midnight[1]) || EMPTY_VALUE;
  }
  const date = toDate(value);
  if (!date) return EMPTY_VALUE;
  const p = partsOf(date, options.timeZone);
  return `${p.day}.${p.month}.${p.year}`;
}

export function formatTime(value: DateInput, options: DateFormatOptions & { seconds?: boolean } = {}): string {
  const date = toDate(value);
  if (!date) return EMPTY_VALUE;
  const p = partsOf(date, options.timeZone);
  return options.seconds ? `${p.hour}:${p.minute}:${p.second}` : `${p.hour}:${p.minute}`;
}

export function formatDateTime(value: DateInput, options: DateFormatOptions = {}): string {
  if (typeof value === "string" && ISO_DATE_ONLY.test(value)) return formatDate(value);
  const date = toDate(value);
  if (!date) return EMPTY_VALUE;
  const p = partsOf(date, options.timeZone);
  return `${p.day}.${p.month}.${p.year} ${p.hour}:${p.minute}`;
}

export function formatDateRange(from: DateInput, to: DateInput): string {
  return `${from ? formatDate(from) : "…"} – ${to ? formatDate(to) : "…"}`;
}

export function formatFileSize(bytes: number): string {
  if (bytes < 1024) return `${formatInteger(bytes)} B`;
  if (bytes < 1024 * 1024) return `${formatNumber(bytes / 1024, { minFractionDigits: 1, maxFractionDigits: 1 })} KB`;
  return `${formatNumber(bytes / (1024 * 1024), { minFractionDigits: 1, maxFractionDigits: 1 })} MB`;
}

const ISO_DATE_PREFIX = /^\d{4}-\d{2}-\d{2}(?:[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?)?$/;

export function formatIfIsoDate(value: unknown): string | undefined {
  if (typeof value !== "string" || !ISO_DATE_PREFIX.test(value)) return undefined;
  if (ISO_DATE_ONLY.test(value) || ISO_MIDNIGHT.test(value)) return formatDate(value);
  return formatDateTime(value);
}
