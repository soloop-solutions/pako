import { afterEach, describe, expect, it, vi } from "vitest";
import { COUPON_PRINT_CSS, printCoupon } from "@/lib/pos-print";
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
