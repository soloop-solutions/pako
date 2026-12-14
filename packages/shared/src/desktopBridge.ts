export interface BackupInfo {
  file: string
  createdAt: string
  appVersion: string
  schemaVersion: string
  sizeBytes: number
}

export type BackupResult = { ok: true; info: BackupInfo } | { ok: false; error: string }

export type RestoreResult =
  | {
      ok: true
      verify: { ok: boolean; failures: { companyId: string; reason: string }[] }
      sef?: 'kept' | 'restored-frozen' | 'none' | 'failed'
      sefError?: string
      sefWarning?: string
      sefReason?: 'has-data' | 'running' | 'unchecked'
    }
  | { ok: false; error: string }

export interface DesktopBridge {
  isDesktop: true
  version: string
  backupNow(): Promise<BackupResult>
  listBackups(): Promise<BackupInfo[]>
  restoreFromFile(): Promise<RestoreResult>
  chooseBackupDir(): Promise<string | null>
  getBackupSettings(): Promise<{
    dir: string
    retentionDays: number
    lastBackupAt: string | null
    lastAutoBackupFailure?: { at: string; error: string } | null
  }>
  openLogFolder(): Promise<void>
}

// "Allow tills on this network" (desktop): this PC serves the till and the KDS to tablets on the
// shop network, all on this PC's one database. Off by default.
export interface TillNetworkStatus {
  enabled: boolean
  port: number
  // Listening on the network now (false when on but the port was taken, see error).
  running: boolean
  // http://<address>:<port> for each network this PC is on; the first is the one links use.
  urls: string[]
  error: string | null
}

export type TillNetworkResult = { ok: true; status: TillNetworkStatus } | { ok: false; error: string }

// Optional on the bridge: older desktop builds don't have them.
export interface DesktopTillNetworkBridge {
  getTillNetwork(): Promise<TillNetworkStatus>
  setTillNetwork(settings: { enabled: boolean; port: number }): Promise<TillNetworkResult>
}

export type DesktopSyncStatus =
  | { paired: false; reason?: 'encryption-unavailable' | 'unreadable' }
  | { paired: true; homeId: string; cloudUrl: string; cloudCompanyId: string; localCompanyId: string }

export type DesktopSyncResult = { ok: true; status: DesktopSyncStatus } | { ok: false; error: string }

export interface DesktopSyncBridge {
  syncPair(cloudUrl: string, code: string, localCompanyId: string): Promise<DesktopSyncResult>
  syncUnpair(): Promise<DesktopSyncResult>
  syncStatus(): Promise<DesktopSyncStatus>
}

// Receipts on the desktop app: printed by the desktop shell, silently, on a page exactly as wide
// as the roll and as long as the receipt (window.print() let the printer driver pick the page,
// which on thermal printers fed the whole roll blank). Optional: older builds don't have it, and a
// till PC exposes it as window.pakoPrint because it has no pakoDesktop bridge.
export interface ReceiptPrintJob {
  // A complete HTML document with its CSS inlined; images by absolute URL or data: URL.
  html: string
  widthMm: number
  heightMm: number
}

// printer: the name used, or null for the Windows default printer.
export type ReceiptPrintResult = { ok: true; printer: string | null } | { ok: false; error: string }

export interface DesktopPrinter {
  name: string
  displayName: string
}

export interface DesktopPrintBridge {
  printReceipt(job: ReceiptPrintJob): Promise<ReceiptPrintResult>
  listPrinters(): Promise<DesktopPrinter[]>
  // null: the Windows default printer.
  getReceiptPrinter(): Promise<string | null>
  setReceiptPrinter(name: string | null): Promise<void>
}
