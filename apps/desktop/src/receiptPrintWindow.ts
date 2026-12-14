import { promises as nodeFs } from 'node:fs'
import { randomBytes } from 'node:crypto'
import { tmpdir } from 'node:os'
import nodePath from 'node:path'
import { BrowserWindow, ipcMain, type IpcMainInvokeEvent, type WebContents } from 'electron'
import type { DesktopPrinter, ReceiptPrintResult } from '@pako/shared'
import { IPC } from './ipcChannels'
import { isTrustedSender } from './ipcGuard'
import {
  choosePrinter,
  isAllowedPrintRequest,
  pageSizeMicrons,
  readReceiptPrinter,
  validPrinterName,
  validateReceiptJob,
  writeReceiptPrinter,
} from './receiptPrint'

const PRINT_PARTITION = 'pako-receipt-print'
const LOAD_TIMEOUT_MS = 15_000

let origin = ''
let dataDir = ''
let registered = false
let queue: Promise<unknown> = Promise.resolve()

async function listPrinters(wc: WebContents): Promise<DesktopPrinter[]> {
  const printers = await wc.getPrintersAsync()
  return printers.map((p) => ({ name: p.name, displayName: p.displayName || p.name }))
}

// Loads the receipt in an off-screen window with no script and only the PAKO server reachable,
// then prints it silently on a page of exactly the receipt's size.
async function printOnce(sender: WebContents, input: unknown): Promise<ReceiptPrintResult> {
  const job = validateReceiptJob(input)
  if (!job) return { ok: false, error: 'invalid-job' }
  const chosen = choosePrinter(await listPrinters(sender), await readReceiptPrinter(dataDir))
  if (!chosen.ok) return { ok: false, error: chosen.error }

  const file = nodePath.join(tmpdir(), `pako-receipt-${randomBytes(6).toString('hex')}.html`)
  await nodeFs.writeFile(file, job.html, 'utf8')
  const win = new BrowserWindow({
    show: false,
    width: 600,
    height: 800,
    webPreferences: { partition: PRINT_PARTITION, javascript: false, sandbox: true, contextIsolation: true, nodeIntegration: false },
  })
  const allowed = origin
  win.webContents.session.webRequest.onBeforeRequest((details, callback) => {
    callback({ cancel: !isAllowedPrintRequest(details.url, file, allowed) })
  })
  win.webContents.setWindowOpenHandler(() => ({ action: 'deny' }))
  win.webContents.on('will-navigate', (event) => event.preventDefault())
  try {
    await Promise.race([
      win.loadFile(file),
      new Promise((_, reject) => setTimeout(() => reject(new Error('load-timeout')), LOAD_TIMEOUT_MS)),
    ])
    return await new Promise<ReceiptPrintResult>((resolve) => {
      win.webContents.print(
        {
          silent: true,
          ...(chosen.name ? { deviceName: chosen.name } : {}),
          printBackground: true,
          landscape: false,
          scaleFactor: 100,
          margins: { marginType: 'none' },
          pageSize: pageSizeMicrons(job),
        },
        (success, failureReason) => resolve(success ? { ok: true, printer: chosen.name } : { ok: false, error: failureReason || 'print-failed' }),
      )
    })
  } catch (err) {
    return { ok: false, error: err instanceof Error ? err.message : String(err) }
  } finally {
    if (!win.isDestroyed()) win.destroy()
    await nodeFs.rm(file, { force: true })
  }
}

// One handler set per process. The main PC passes its API origin; a till PC passes the main PC it
// shows, and calls again when that changes. Only pages from that origin may print.
export function registerReceiptPrintIpc(options: { origin: string; dataDir: string }): void {
  origin = new URL(options.origin).origin
  dataDir = options.dataDir
  if (registered) return
  registered = true
  const guard =
    <A extends unknown[], T>(fn: (event: IpcMainInvokeEvent, ...args: A) => Promise<T>) =>
    async (event: IpcMainInvokeEvent, ...args: A): Promise<T> => {
      if (!isTrustedSender(event.senderFrame?.url, origin)) throw new Error('Untrusted sender')
      return fn(event, ...args)
    }
  ipcMain.handle(
    IPC.printReceipt,
    guard((event, job: unknown) => {
      // One receipt at a time, so two quick clicks never interleave on the printer.
      const run = queue.then(() => printOnce(event.sender, job))
      queue = run.catch(() => undefined)
      return run
    }),
  )
  ipcMain.handle(IPC.listPrinters, guard((event) => listPrinters(event.sender)))
  ipcMain.handle(IPC.getReceiptPrinter, guard(async () => readReceiptPrinter(dataDir)))
  ipcMain.handle(
    IPC.setReceiptPrinter,
    guard(async (_event, name: unknown) => {
      if (!validPrinterName(name)) throw new Error('Invalid printer name')
      await writeReceiptPrinter(dataDir, name)
    }),
  )
}
