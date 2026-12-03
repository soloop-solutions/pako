import { formatMoney } from "@/lib/format";

export const NegativeNumberStyle = { Parentheses: 0, MinusSign: 1 } as const;

let currentStyle: number = NegativeNumberStyle.Parentheses;

export function setNegativeNumberStyle(style: number | undefined): void {
  currentStyle = style === NegativeNumberStyle.MinusSign ? NegativeNumberStyle.MinusSign : NegativeNumberStyle.Parentheses;
}

export { formatMoney, formatPrice } from "@/lib/format";

export function formatReportAmount(value: number): string {
  const text = formatMoney(Math.abs(value));
  if (value >= 0 || text === formatMoney(0)) return text;
  return currentStyle === NegativeNumberStyle.MinusSign ? `-${text}` : `(${text})`;
}

/** formatMoney, with a placeholder (e.g. "..." while a balance loads) when there is no value. */
export function formatMoneyOr(value: number | null | undefined, fallback: string): string {
  return value === null || value === undefined ? fallback : formatMoney(value);
}
