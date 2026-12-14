import nodePath from 'node:path'
import { pathToFileURL } from 'node:url'
import { describe, expect, it } from 'vitest'
import {
  choosePrinter,
  isAllowedPrintRequest,
  pageSizeMicrons,
  readReceiptPrinter,
  validPrinterName,
  validateReceiptJob,
  writeReceiptPrinter,
} from './receiptPrint'

const job = { html: '<!DOCTYPE html><p>x</p>', widthMm: 80, heightMm: 140 }

describe('validateReceiptJob', () => {
  it('accepts an 80 mm receipt', () => {
    expect(validateReceiptJob(job)).toEqual(job)
  })

  it('refuses a page that would feed the roll: too long, zero, or not a number', () => {
    expect(validateReceiptJob({ ...job, heightMm: 3276 })).toBeNull()
    expect(validateReceiptJob({ ...job, heightMm: 0 })).toBeNull()
    expect(validateReceiptJob({ ...job, heightMm: Number.NaN })).toBeNull()
    expect(validateReceiptJob({ ...job, widthMm: '80' })).toBeNull()
  })

  it('refuses empty html and anything that is not a job', () => {
    expect(validateReceiptJob({ ...job, html: '' })).toBeNull()
    expect(validateReceiptJob(null)).toBeNull()
    expect(validateReceiptJob('print')).toBeNull()
  })
})

describe('pageSizeMicrons', () => {
  it('is the receipt size in microns, height rounded up to a whole mm', () => {
    expect(pageSizeMicrons({ widthMm: 80, heightMm: 140.2 })).toEqual({ width: 80_000, height: 141_000 })
  })
})

describe('choosePrinter', () => {
  const printers = [
    { name: 'EPSON TM-T20III', displayName: 'EPSON TM-T20III' },
    { name: 'Microsoft Print to PDF', displayName: 'Microsoft Print to PDF' },
  ]

  it('uses the saved printer when it is installed', () => {
    expect(choosePrinter(printers, 'EPSON TM-T20III')).toEqual({ ok: true, name: 'EPSON TM-T20III' })
  })

  it('uses the Windows default when none is saved', () => {
    expect(choosePrinter(printers, null)).toEqual({ ok: true, name: null })
  })

  it('refuses rather than print elsewhere when the saved printer is gone', () => {
    expect(choosePrinter(printers, 'POS-80')).toEqual({ ok: false, error: 'saved-missing' })
  })

  it('refuses when no printer is installed', () => {
    expect(choosePrinter([], null)).toEqual({ ok: false, error: 'no-printer' })
  })
})

describe('isAllowedPrintRequest', () => {
  const file = nodePath.resolve('/tmp/pako-receipt-abc.html')
  const origin = 'http://127.0.0.1:5123'

  it('allows the receipt file, data: images and the PAKO server', () => {
    expect(isAllowedPrintRequest(pathToFileURL(file).href, file, origin)).toBe(true)
    expect(isAllowedPrintRequest('data:image/png;base64,AAAA', file, origin)).toBe(true)
    expect(isAllowedPrintRequest('http://127.0.0.1:5123/uploads/logo.png', file, origin)).toBe(true)
  })

  it('blocks other files and other hosts', () => {
    expect(isAllowedPrintRequest(pathToFileURL(nodePath.resolve('/etc/passwd')).href, file, origin)).toBe(false)
    expect(isAllowedPrintRequest('http://127.0.0.1:9999/x', file, origin)).toBe(false)
    expect(isAllowedPrintRequest('https://example.com/logo.png', file, origin)).toBe(false)
    expect(isAllowedPrintRequest('not a url', file, origin)).toBe(false)
  })
})

describe('receipt printer setting', () => {
  function memoryFs() {
    const files = new Map<string, string>()
    return {
      files,
      readFile: async (p: string) => {
        const v = files.get(p)
        if (v === undefined) throw new Error('ENOENT')
        return v
      },
      writeFile: async (p: string, d: string) => {
        files.set(p, d)
      },
    }
  }

  it('is null until saved, then round-trips, and clears back to null', async () => {
    const fs = memoryFs()
    expect(await readReceiptPrinter('/data', fs)).toBeNull()
    await writeReceiptPrinter('/data', 'EPSON TM-T20III', fs)
    expect(await readReceiptPrinter('/data', fs)).toBe('EPSON TM-T20III')
    await writeReceiptPrinter('/data', null, fs)
    expect(await readReceiptPrinter('/data', fs)).toBeNull()
  })

  it('reads a broken file as no setting', async () => {
    const fs = memoryFs()
    fs.files.set(nodePath.join('/data', 'receipt-printer.json'), '{oops')
    expect(await readReceiptPrinter('/data', fs)).toBeNull()
  })

  it('accepts a name or null only', () => {
    expect(validPrinterName('EPSON')).toBe(true)
    expect(validPrinterName(null)).toBe(true)
    expect(validPrinterName('')).toBe(false)
    expect(validPrinterName(42)).toBe(false)
  })
})
