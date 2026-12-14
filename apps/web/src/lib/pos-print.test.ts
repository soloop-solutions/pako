import { describe, expect, it } from "vitest";
import { couponPageHeightMm, couponPrintCss } from "@/lib/pos-print";

describe("coupon page size", () => {
  it("is as long as the coupon, not an A4 page", () => {
    // 100 mm of content (96 dpi) + 2 × 3 mm margin + 4 mm slack.
    expect(couponPageHeightMm((100 * 96) / 25.4)).toBe(110);
  });

  it("falls back to A4 height when the coupon has no measured height", () => {
    expect(couponPageHeightMm(0)).toBe(297);
    expect(couponPageHeightMm(Number.NaN)).toBe(297);
  });

  it("writes a valid two-length @page size", () => {
    expect(couponPrintCss(120)).toContain("size: 80mm 120mm;");
  });
});
