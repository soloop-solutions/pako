import { printElement } from "@/lib/print";

// 80 mm thermal roll, in the browser and in the desktop app alike.
//
// No page size on purpose. A thermal driver's paper is the roll itself (80 × 3276 mm on most),
// and the driver's paper wins over any CSS size. When the CSS size differs from it, the print
// engine fits the CSS page onto the driver's paper and centres it: the coupon then sat metres down
// the roll, after a long run of blank paper. Without a size the coupon is laid out from the top of
// the driver's own paper, unscaled, and the driver stops after the last printed line, the same way
// a few lines from Notepad print on a roll.
//
// Width: the head of an 80 mm printer reaches only the middle 72 mm (about 4 mm blank each side).
// Drivers disagree on where x = 0 is: some at the paper's edge, many at the head's first dot, 4 mm
// in. A 72 mm coupon centred on the 80 mm page therefore landed at 8-80 mm on the till's printer
// and lost its right 4 mm. Printed 66 mm wide, 4 mm from the left, it lands at 4-70 mm with the
// first kind and 8-74 mm with the second: inside the 4-76 mm the head reaches either way.
export const COUPON_PRINT_WIDTH_MM = 66;
export const COUPON_PRINT_LEFT_MM = 4;

export const COUPON_PRINT_CSS = `
  @page { margin: 0; }
  html, body { margin: 0; padding: 0; background: white; height: auto; }
  body { -webkit-print-color-adjust: exact; print-color-adjust: exact; }
  body > * {
    box-sizing: border-box !important;
    width: ${COUPON_PRINT_WIDTH_MM}mm !important;
    max-width: ${COUPON_PRINT_WIDTH_MM}mm !important;
    margin: 0 0 0 ${COUPON_PRINT_LEFT_MM}mm !important;
  }
`;

export function printCoupon(element: HTMLElement | null) {
  if (element) printElement(element, { extraCss: COUPON_PRINT_CSS });
}
