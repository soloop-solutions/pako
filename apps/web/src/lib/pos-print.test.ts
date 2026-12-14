import { afterEach, describe, expect, it, vi } from "vitest";
import { COUPON_PRINT_CSS, COUPON_PRINT_LEFT_MM, COUPON_PRINT_WIDTH_MM, printCoupon } from "@/lib/pos-print";
import * as print from "@/lib/print";

describe("coupon print CSS", () => {
  it("sets no page size, so the driver's roll is used and the coupon is not scaled or centred", () => {
    expect(COUPON_PRINT_CSS).not.toMatch(/size\s*:/);
  });

  it("puts the coupon at the very top of the paper", () => {
    expect(COUPON_PRINT_CSS).toContain("@page { margin: 0; }");
    expect(COUPON_PRINT_CSS).toMatch(/html, body \{ margin: 0; padding: 0;/);
  });
});

describe("coupon print width", () => {
  // The head of an 80 mm printer reaches 4-76 mm of the paper. Drivers put x = 0 either at the
  // paper's edge or at the head's first dot (4 mm in); the coupon must fit the head both ways.
  const HEAD_FROM = 4;
  const HEAD_TO = 76;

  it("fits the head when x = 0 is the paper's edge", () => {
    expect(COUPON_PRINT_LEFT_MM).toBeGreaterThanOrEqual(HEAD_FROM);
    expect(COUPON_PRINT_LEFT_MM + COUPON_PRINT_WIDTH_MM).toBeLessThanOrEqual(HEAD_TO);
  });

  it("fits the head when x = 0 is the head's first dot, 4 mm in", () => {
    expect(HEAD_FROM + COUPON_PRINT_LEFT_MM + COUPON_PRINT_WIDTH_MM).toBeLessThanOrEqual(HEAD_TO);
  });

  it("is applied to the printed coupon, left-aligned, not centred", () => {
    expect(COUPON_PRINT_CSS).toContain(`width: ${COUPON_PRINT_WIDTH_MM}mm !important;`);
    expect(COUPON_PRINT_CSS).toContain(`margin: 0 0 0 ${COUPON_PRINT_LEFT_MM}mm !important;`);
  });
});

describe("printCoupon", () => {
  afterEach(() => vi.restoreAllMocks());

  it("prints the coupon with the roll CSS", () => {
    const spy = vi.spyOn(print, "printElement").mockImplementation(() => {});
    const el = document.createElement("div");
    printCoupon(el);
    expect(spy).toHaveBeenCalledWith(el, { extraCss: COUPON_PRINT_CSS });
  });

  it("does nothing without a coupon", () => {
    const spy = vi.spyOn(print, "printElement").mockImplementation(() => {});
    printCoupon(null);
    expect(spy).not.toHaveBeenCalled();
  });
});
