import { printElement } from "@/lib/print";

// 80 mm thermal roll, in the browser and in the desktop app alike.
//
// No page size on purpose. A thermal driver's paper is the roll itself (80 × 3276 mm on most),
// and the driver's paper wins over any CSS size. When the CSS size differs from it, the print
// engine fits the CSS page onto the driver's paper and centres it: the coupon then sat metres down
// the roll, after a long run of blank paper. Without a size the coupon is laid out from the top of
// the driver's own paper, unscaled, and the driver stops after the last printed line, the same way
// a few lines from Notepad print on a roll. The coupon itself is 72 mm wide, the printable width
// of an 80 mm roll; narrower paper shrinks it to fit.
export const COUPON_PRINT_CSS = `
  @page { margin: 0; }
  html, body { margin: 0; padding: 0; background: white; height: auto; }
  body { -webkit-print-color-adjust: exact; print-color-adjust: exact; }
`;

export function printCoupon(element: HTMLElement | null) {
  if (element) printElement(element, { extraCss: COUPON_PRINT_CSS });
}
