// ---------------------------------------------------------------------------
// Isolated iframe printing — prints the outerHTML of a DOM element in a clean
// iframe with all current stylesheets copied, so the printed output contains
// only the target element (no sidebar, navigation, or app chrome).
//
// Shared by InvoicePreviewDialog, report Print buttons, journal entry print,
// and any other printable document in PAKO.
// ---------------------------------------------------------------------------

export interface PrintOptions {
  /** CSS to inject into the print iframe (page size, margins, etc.) */
  extraCss?: string;
  /** Callback after print dialog closes */
  onAfterPrint?: () => void;
}

const DEFAULT_PRINT_CSS = `
  @page {
    size: A4 portrait;
    margin: 15mm;
  }
  body {
    margin: 0;
    padding: 0;
    background: white;
    -webkit-print-color-adjust: exact;
    print-color-adjust: exact;
  }
  /* Prevent row breaks inside table rows */
  table tr {
    break-inside: avoid;
  }
  /* Repeat table headers on every printed page */
  thead {
    display: table-header-group;
  }
`;

const LANDSCAPE_PRINT_CSS = `
  @page {
    size: A4 landscape;
    margin: 10mm 15mm;
  }
  body {
    margin: 0;
    padding: 0;
    background: white;
    -webkit-print-color-adjust: exact;
    print-color-adjust: exact;
  }
  table tr {
    break-inside: avoid;
  }
  thead {
    display: table-header-group;
  }
`;

/**
 * Prints the given HTML element in an isolated iframe.
 * Copies all stylesheets from the main document so Tailwind classes render correctly.
 */
export function printElement(element: HTMLElement, options?: PrintOptions): void {
  const iframe = document.createElement("iframe");
  // Off screen but with a real size: the desktop app (Electron) printed a 0×0 frame as a blank page.
  iframe.setAttribute("aria-hidden", "true");
  iframe.style.position = "fixed";
  iframe.style.left = "-10000px";
  iframe.style.top = "0";
  iframe.style.width = "210mm";
  iframe.style.height = "297mm";
  iframe.style.border = "none";
  document.body.appendChild(iframe);

  const iframeDoc = iframe.contentDocument ?? iframe.contentWindow?.document;
  if (!iframeDoc) {
    document.body.removeChild(iframe);
    return;
  }

  // Copy all stylesheets from the main document
  const stylesheets = Array.from(document.querySelectorAll('link[rel="stylesheet"], style'));
  const styleHTML = stylesheets.map((s) => s.outerHTML).join("\n");
  const extraCss = options?.extraCss ?? DEFAULT_PRINT_CSS;

  iframeDoc.open();
  iframeDoc.write(`<!DOCTYPE html>
<html>
<head>
  <meta charset="utf-8" />
  ${styleHTML}
  <style>${extraCss}</style>
</head>
<body>${element.outerHTML}</body>
</html>`);
  iframeDoc.close();

  function cleanup() {
    if (iframe.parentNode) document.body.removeChild(iframe);
    options?.onAfterPrint?.();
  }

  iframe.contentWindow?.addEventListener("afterprint", cleanup);
  // Print only once the copied stylesheets, images (logo, QR) and fonts are in: printing after a
  // fixed delay could send an unstyled or empty page to the printer.
  void whenReady(iframeDoc).then(() => {
    iframe.contentWindow?.focus();
    iframe.contentWindow?.print();
    // Fallback cleanup after 5s if afterprint doesn't fire
    setTimeout(() => {
      if (iframe.parentNode) cleanup();
    }, 5000);
  });
}

const READY_TIMEOUT_MS = 3000;

function loaded(el: HTMLLinkElement | HTMLImageElement): Promise<void> {
  const done = el instanceof HTMLImageElement ? el.complete : el.sheet !== null;
  if (done) return Promise.resolve();
  return new Promise((resolve) => {
    el.addEventListener("load", () => resolve(), { once: true });
    el.addEventListener("error", () => resolve(), { once: true });
  });
}

/** Resolves when the frame's stylesheets, images and fonts have loaded, or after 3 s at most. */
export function whenReady(doc: Document): Promise<void> {
  const pending = [
    ...Array.from(doc.querySelectorAll<HTMLLinkElement>('link[rel="stylesheet"]')),
    ...Array.from(doc.images),
  ].map(loaded);
  const fonts = doc.fonts?.ready.then(() => undefined) ?? Promise.resolve();
  const ready = Promise.all([...pending, fonts]).then(() => undefined);
  const timeout = new Promise<void>((resolve) => setTimeout(resolve, READY_TIMEOUT_MS));
  // One frame more so layout has run before the print snapshot.
  return Promise.race([ready, timeout]).then(() => new Promise<void>((resolve) => setTimeout(resolve, 50)));
}

/** Shorthand for landscape reports (trial balance, ledger, etc.) */
export function printElementLandscape(element: HTMLElement, options?: Omit<PrintOptions, "extraCss">): void {
  printElement(element, { ...options, extraCss: LANDSCAPE_PRINT_CSS });
}
