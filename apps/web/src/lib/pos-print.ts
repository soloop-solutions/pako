import { printElement } from "@/lib/print";

// 80 mm thermal roll. `size` takes one or two lengths (or a keyword) — "80mm auto" is invalid
// and browsers drop the whole rule, falling back to A4. So the page is exactly as long as the
// coupon: many roll printer drivers feed the whole page length, so a fixed A4 height ran ~30 cm
// of blank paper after every coupon.
const PAGE_WIDTH_MM = 80;
const PAGE_MARGIN_MM = 3;
const FALLBACK_HEIGHT_MM = 297;
const PX_PER_MM = 96 / 25.4;

export function couponPageHeightMm(contentHeightPx: number): number {
  if (!Number.isFinite(contentHeightPx) || contentHeightPx <= 0) return FALLBACK_HEIGHT_MM;
  // Margins top and bottom, plus a little slack so rounding never spills onto a second page.
  return Math.ceil(contentHeightPx / PX_PER_MM + 2 * PAGE_MARGIN_MM + 4);
}

export function couponPrintCss(heightMm: number = FALLBACK_HEIGHT_MM): string {
  return `
  @page { size: ${PAGE_WIDTH_MM}mm ${heightMm}mm; margin: ${PAGE_MARGIN_MM}mm; }
  html, body { margin: 0; padding: 0; background: white; }
`;
}

export const COUPON_PRINT_CSS = couponPrintCss();

export function printCoupon(element: HTMLElement | null) {
  if (!element) return;
  const height = couponPageHeightMm(element.getBoundingClientRect().height);
  printElement(element, { extraCss: couponPrintCss(height) });
}
