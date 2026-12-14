import { promises as nodeFs } from 'node:fs'
import nodePath from 'node:path'
import { fileURLToPath } from 'node:url'
import type { DesktopPrinter, ReceiptPrintJob, ReceiptPrintResult } from '@pako/shared'

// Receipts are printed here, not with window.print(): window.print() leaves the page size to the
// printer driver, and thermal drivers default to a roll-long page (80 × 3276 mm on many), so a
// receipt fed metres of blank paper, and an iframe print in Electron came out blank. Here the page
// is exactly as wide as the roll and as long as the receipt, sent silently to one printer.

export const MIN_WIDTH_MM = 40
export const MAX_WIDTH_MM = 120
export const MIN_HEIGHT_MM = 20
// About 2 m: a long receipt is fine, a runaway page is refused.
export const MAX_HEIGHT_MM = 2000
export const MAX_HTML_BYTES = 8 * 1024 * 1024

export function validateReceiptJob(input: unknown): ReceiptPrintJob | null {
  if (!input || typeof input !== 'object') return null
  const { html, widthMm, heightMm } = input as Record<string, unknown>
  if (typeof html !== 'string' || html.length === 0 || Buffer.byteLength(html, 'utf8') > MAX_HTML_BYTES) return null
  if (typeof widthMm !== 'number' || !Number.isFinite(widthMm) || widthMm < MIN_WIDTH_MM || widthMm > MAX_WIDTH_MM) return null
  if (typeof heightMm !== 'number' || !Number.isFinite(heightMm) || heightMm < MIN_HEIGHT_MM || heightMm > MAX_HEIGHT_MM) return null
  return { html, widthMm, heightMm }
}

// Electron takes the page size in microns.
export function pageSizeMicrons(job: Pick<ReceiptPrintJob, 'widthMm' | 'heightMm'>): { width: number; height: number } {
  return { width: Math.round(job.widthMm * 1000), height: Math.ceil(job.heightMm) * 1000 }
}

// The saved receipt printer when it is still installed; with none saved, null: Electron then
// prints on the Windows default printer (it no longer reports which one that is).
export function choosePrinter(
  printers: DesktopPrinter[],
  saved: string | null,
): { ok: true; name: string | null } | { ok: false; error: 'no-printer' | 'saved-missing' } {
  if (printers.length === 0) return { ok: false, error: 'no-printer' }
  if (!saved) return { ok: true, name: null }
  const found = printers.find((p) => p.name === saved)
  return found ? { ok: true, name: found.name } : { ok: false, error: 'saved-missing' }
}

// The print window may load its own receipt file, data: images and the PAKO server (logo); nothing else.
export function isAllowedPrintRequest(url: string, receiptFile: string, origin: string): boolean {
  try {
    const u = new URL(url)
    if (u.protocol === 'data:') return true
    if (u.protocol === 'file:') {
      const same = (a: string, b: string) => nodePath.normalize(a).toLowerCase() === nodePath.normalize(b).toLowerCase()
      return same(fileURLToPath(u), receiptFile)
    }
    return (u.protocol === 'http:' || u.protocol === 'https:') && u.origin === new URL(origin).origin
  } catch {
    return false
  }
}

const SETTINGS_FILE = 'receipt-printer.json'

export interface PrinterSettingsFs {
  readFile(path: string): Promise<string>
  writeFile(path: string, data: string): Promise<void>
}

const realFs: PrinterSettingsFs = {
  readFile: (p) => nodeFs.readFile(p, 'utf8'),
  writeFile: (p, d) => nodeFs.writeFile(p, d, 'utf8'),
}

export async function readReceiptPrinter(dataDir: string, fs: PrinterSettingsFs = realFs): Promise<string | null> {
  try {
    const stored = JSON.parse(await fs.readFile(nodePath.join(dataDir, SETTINGS_FILE))) as { printer?: unknown }
    return typeof stored.printer === 'string' && stored.printer.length > 0 ? stored.printer : null
  } catch {
    return null
  }
}

export async function writeReceiptPrinter(dataDir: string, name: string | null, fs: PrinterSettingsFs = realFs): Promise<void> {
  await fs.writeFile(nodePath.join(dataDir, SETTINGS_FILE), `${JSON.stringify({ printer: name }, null, 2)}\n`)
}

export function validPrinterName(value: unknown): value is string | null {
  return value === null || (typeof value === 'string' && value.length > 0 && value.length <= 256)
}

export type { ReceiptPrintResult }
