import { useCallback } from "react";
import { useIntl } from "react-intl";
import { toast } from "sonner";
import type { ReceiptPrintResult } from "@pako/shared";

import { getPrintBridge } from "@/lib/desktopBridge";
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

function escapeStyle(css: string): string {
  return css.replace(/<\/style/gi, "<\\/style");
}

// Every CSS rule the page has, as text: the desktop prints the receipt in its own window, which
// has none of the app's stylesheets.
function pageCss(doc: Document): string {
  const rules: string[] = [];
  for (const sheet of Array.from(doc.styleSheets)) {
    try {
      for (const rule of Array.from(sheet.cssRules)) rules.push(rule.cssText);
    } catch {
      // A cross-origin sheet can't be read; the receipt does not depend on one.
    }
  }
  return rules.join("\n");
}

/**
 * The receipt as a standalone HTML document for the desktop print window: inlined CSS, images
 * by absolute URL, page margins in the body (the desktop prints with no page margin).
 */
export function couponDocument(element: HTMLElement, heightMm: number, doc: Document = element.ownerDocument): string {
  const clone = element.cloneNode(true) as HTMLElement;
  const originals = Array.from(element.querySelectorAll("img"));
  Array.from(clone.querySelectorAll("img")).forEach((img, i) => {
    const src = originals[i]?.src;
    if (src) img.setAttribute("src", src);
  });
  return `<!DOCTYPE html>
<html>
<head>
<meta charset="utf-8" />
<style>${escapeStyle(pageCss(doc))}</style>
<style>
  @page { size: ${PAGE_WIDTH_MM}mm ${heightMm}mm; margin: 0; }
  html, body { margin: 0; padding: 0; background: white; }
  body { padding: ${PAGE_MARGIN_MM}mm 0; -webkit-print-color-adjust: exact; print-color-adjust: exact; }
</style>
</head>
<body>${clone.outerHTML}</body>
</html>`;
}

/**
 * Prints a coupon. In the desktop app the desktop shell prints it silently on the receipt printer,
 * on a page exactly 80 mm wide and as long as the coupon. In a browser, the print dialog.
 */
export async function printCoupon(element: HTMLElement | null): Promise<ReceiptPrintResult | null> {
  if (!element) return null;
  const height = couponPageHeightMm(element.getBoundingClientRect().height);
  const bridge = getPrintBridge();
  if (bridge) {
    try {
      return await bridge.printReceipt({ html: couponDocument(element, height), widthMm: PAGE_WIDTH_MM, heightMm: height });
    } catch (err) {
      return { ok: false, error: err instanceof Error ? err.message : String(err) };
    }
  }
  printElement(element, { extraCss: couponPrintCss(height) });
  return null;
}

const ERROR_IDS: Record<string, string> = {
  "saved-missing": "pos.print.printerMissing",
  "no-printer": "pos.print.noPrinter",
};

/** printCoupon with a message when the desktop could not print. */
export function usePrintCoupon(): (element: HTMLElement | null) => void {
  const intl = useIntl();
  return useCallback(
    (element: HTMLElement | null) => {
      void printCoupon(element).then((result) => {
        if (!result || result.ok) return;
        const id = ERROR_IDS[result.error];
        toast.error(id ? intl.formatMessage({ id }) : intl.formatMessage({ id: "pos.print.failed" }, { error: result.error }));
      });
    },
    [intl],
  );
}
