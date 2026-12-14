import { afterEach, describe, expect, it, vi } from "vitest";
import { getPrintBridge } from "@/lib/desktopBridge";
import { couponDocument, couponPageHeightMm, couponPrintCss, printCoupon } from "@/lib/pos-print";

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

describe("desktop receipt printing", () => {
  function coupon(): HTMLElement {
    const el = document.createElement("div");
    el.className = "w-[72mm]";
    el.innerHTML = '<p>Total 1,00 €</p><img src="/uploads/logo.png" alt="">';
    document.body.appendChild(el);
    return el;
  }

  afterEach(() => {
    delete (window as unknown as { pakoDesktop?: unknown }).pakoDesktop;
    delete (window as unknown as { pakoPrint?: unknown }).pakoPrint;
    document.body.innerHTML = "";
  });

  it("builds a standalone document with no page margin and absolute image URLs", () => {
    const html = couponDocument(coupon(), 120);
    expect(html).toContain("size: 80mm 120mm; margin: 0;");
    expect(html).toContain("Total 1,00 €");
    expect(html).toContain(`src="${window.location.origin}/uploads/logo.png"`);
  });

  it("sends the coupon to the desktop instead of window.print()", async () => {
    const printReceipt = vi.fn().mockResolvedValue({ ok: true, printer: null });
    (window as unknown as { pakoPrint: unknown }).pakoPrint = {
      printReceipt,
      listPrinters: vi.fn(),
      getReceiptPrinter: vi.fn(),
      setReceiptPrinter: vi.fn(),
    };
    const print = vi.spyOn(window, "print").mockImplementation(() => {});
    const el = coupon();
    // 100 mm of receipt (jsdom has no layout).
    vi.spyOn(el, "getBoundingClientRect").mockReturnValue({ height: (100 * 96) / 25.4 } as DOMRect);
    const result = await printCoupon(el);
    expect(result).toEqual({ ok: true, printer: null });
    expect(printReceipt).toHaveBeenCalledOnce();
    const job = printReceipt.mock.calls[0][0];
    expect(job.widthMm).toBe(80);
    expect(job.heightMm).toBe(110);
    expect(job.html).toContain("size: 80mm 110mm; margin: 0;");
    expect(print).not.toHaveBeenCalled();
  });

  it("reports a desktop failure instead of throwing", async () => {
    (window as unknown as { pakoDesktop: unknown }).pakoDesktop = {
      printReceipt: vi.fn().mockRejectedValue(new Error("Untrusted sender")),
      listPrinters: vi.fn(),
      getReceiptPrinter: vi.fn(),
      setReceiptPrinter: vi.fn(),
    };
    expect(await printCoupon(coupon())).toEqual({ ok: false, error: "Untrusted sender" });
  });

  it("finds no print bridge in a browser or an older desktop build", () => {
    expect(getPrintBridge()).toBeNull();
    (window as unknown as { pakoDesktop: unknown }).pakoDesktop = { isDesktop: true, backupNow: vi.fn() };
    expect(getPrintBridge()).toBeNull();
  });
});
