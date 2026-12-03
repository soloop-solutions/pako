import type { IntlShape } from "react-intl";

import { formatMoney } from "@/lib/amount";
import type { Format } from "@/pages/dashboard/charts";
import { parseIso } from "@/pages/dashboard/period";
import { formatCompact, formatDateRange, formatInteger, formatPercent } from "@/lib/format";

// Display formatting for the dashboard. Numbers render exactly as the API sent them.

export interface Formatters {
  money: Format;
  compact: Format;
  count: Format;
  percent: Format;
}

export function useFormatters(): Formatters {
  return {
    money: (v) => formatMoney(v),
    compact: (v) => formatCompact(v),
    count: (v) => formatInteger(v),
    percent: (v) => formatPercent(v, 1),
  };
}

export function bucketLabel(_intl: IntlShape, start: string, granularity: string): string {
  const date = parseIso(start) ?? new Date(start);
  const y = date.getFullYear();
  const m = date.getMonth() + 1;
  const pad = (n: number) => String(n).padStart(2, "0");
  if (granularity === "month") return `${pad(m)}.${y}`;
  if (granularity === "quarter") return `Q${Math.floor((m - 1) / 3) + 1} ${String(y).slice(2)}`;
  return `${pad(date.getDate())}.${pad(m)}`;
}

export function rangeLabel(intl: IntlShape, from: string, to: string): string {
  const parse = (s: string) => parseIso(s) ?? new Date(s);
  const a = parse(from);
  const b = parse(to);
  const lastOfMonth = new Date(b.getFullYear(), b.getMonth() + 1, 0).getDate() === b.getDate();
  if (a.getDate() === 1 && lastOfMonth) {
    if (a.getFullYear() === b.getFullYear() && a.getMonth() === b.getMonth()) {
      return intl.formatDate(a, { month: "long", year: "numeric" });
    }
    if (a.getMonth() === 0 && b.getMonth() === 11 && a.getFullYear() === b.getFullYear()) return String(a.getFullYear());
    if (a.getFullYear() === b.getFullYear() && a.getMonth() % 3 === 0 && b.getMonth() === a.getMonth() + 2) {
      return `Q${a.getMonth() / 3 + 1} ${a.getFullYear()}`;
    }
  }
  return formatDateRange(a, b);
}
