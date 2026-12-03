import { afterEach, describe, expect, it } from "vitest";

import {
  formatCompact,
  formatDate,
  formatDateTime,
  formatFileSize,
  formatIfIsoDate,
  formatMoney,
  formatNumber,
  formatPercent,
  formatPrice,
  formatQuantity,
  formatRate,
  formatTime,
  setFormatLocale,
} from "@/lib/format";

afterEach(() => setFormatLocale("en"));

describe("formatMoney", () => {
  it("uses comma thousands and point decimals in English", () => {
    expect(formatMoney(1150)).toBe("1,150.00");
    expect(formatMoney(1234567.891)).toBe("1,234,567.89");
    expect(formatMoney(22680)).toBe("22,680.00");
  });

  it("uses the same comma thousands and point decimals in Albanian", () => {
    setFormatLocale("sq");
    expect(formatMoney(1150)).toBe("1,150.00");
    expect(formatMoney(1234567.891)).toBe("1,234,567.89");
    expect(formatMoney(0.5)).toBe("0.50");
  });

  it("handles zero, negatives and negative zero", () => {
    expect(formatMoney(0)).toBe("0.00");
    expect(formatMoney(-1150.5)).toBe("-1,150.50");
    expect(formatMoney(-0.004)).toBe("0.00");
  });

  it("rounds half up", () => {
    expect(formatMoney(1.005)).toBe("1.01");
    expect(formatMoney(2.675)).toBe("2.68");
    expect(formatMoney(0.125)).toBe("0.13");
    expect(formatMoney(-2.675)).toBe("-2.68");
  });

  it("returns the placeholder for missing values", () => {
    expect(formatMoney(null)).toBe("—");
    expect(formatMoney(undefined)).toBe("—");
    expect(formatMoney(Number.NaN)).toBe("—");
  });

  it("handles large values", () => {
    expect(formatMoney(1234567890123.45)).toBe("1,234,567,890,123.45");
  });
});

describe("numbers", () => {
  it("trims trailing zeros for quantities", () => {
    expect(formatQuantity(5)).toBe("5");
    expect(formatQuantity(2.5)).toBe("2.5");
    expect(formatQuantity(1000.125)).toBe("1,000.125");
    setFormatLocale("sq");
    expect(formatQuantity(1000.125)).toBe("1,000.125");
  });

  it("prices keep two to four decimals", () => {
    expect(formatPrice(12)).toBe("12.00");
    expect(formatPrice(1234.5678)).toBe("1,234.5678");
    expect(formatPrice(1.23456)).toBe("1.2346");
  });

  it("formats percentages and rates", () => {
    expect(formatPercent(18)).toBe("18%");
    expect(formatPercent(12.5)).toBe("12.5%");
    expect(formatRate(0.18)).toBe("18%");
    expect(formatRate(0.085)).toBe("8.5%");
    setFormatLocale("sq");
    expect(formatPercent(12.5)).toBe("12.5%");
    expect(formatPercent(null)).toBe("—");
  });

  it("compacts large values", () => {
    expect(formatCompact(1500)).toBe("1.5K");
    expect(formatCompact(2_300_000)).toBe("2.3M");
    expect(formatCompact(-1500)).toBe("-1.5K");
    expect(formatCompact(12)).toBe("12");
  });

  it("formats file sizes", () => {
    expect(formatFileSize(512)).toBe("512 B");
    expect(formatFileSize(2048)).toBe("2.0 KB");
    expect(formatFileSize(1.5 * 1024 * 1024)).toBe("1.5 MB");
  });
});

describe("dates", () => {
  it("formats date-only values as dd.mm.yyyy in both languages", () => {
    expect(formatDate("2026-11-26")).toBe("26.11.2026");
    setFormatLocale("sq");
    expect(formatDate("2026-11-26")).toBe("26.11.2026");
  });

  it("formats Date objects and midnight timestamps without a timezone shift", () => {
    expect(formatDate(new Date(2026, 0, 5))).toBe("05.01.2026");
    expect(formatDate("2026-01-05T00:00")).toBe("05.01.2026");
  });

  it("formats date-times in 24 hour time", () => {
    expect(formatDateTime(new Date(2026, 10, 26, 22, 6))).toBe("26.11.2026 22:06");
    expect(formatDateTime(new Date(2026, 10, 26, 9, 5))).toBe("26.11.2026 09:05");
    expect(formatTime(new Date(2026, 10, 26, 0, 30))).toBe("00:30");
  });

  it("honours an explicit time zone", () => {
    expect(formatDateTime("2026-06-01T22:30:00Z", { timeZone: "Europe/Belgrade" })).toBe("02.06.2026 00:30");
  });

  it("returns the placeholder for missing or invalid dates", () => {
    expect(formatDate(null)).toBe("—");
    expect(formatDate("")).toBe("—");
    expect(formatDateTime("not a date")).toBe("—");
  });

  it("detects ISO strings for grid cells", () => {
    expect(formatIfIsoDate("2026-11-26")).toBe("26.11.2026");
    expect(formatIfIsoDate("INV-2026-11-26")).toBeUndefined();
    expect(formatIfIsoDate(12)).toBeUndefined();
  });
});

describe("numbers use their own separators when Intl data is absent", () => {
  it("does not depend on Intl locale data", () => {
    setFormatLocale("sq-XK");
    expect(formatNumber(1234.5, { minFractionDigits: 2 })).toBe("1,234.50");
  });
});
