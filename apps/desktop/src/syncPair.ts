import type { DesktopSyncResult, DesktopSyncStatus } from '@pako/shared'
import type { SafeStorageLike } from './config'
import type { DesktopPaths } from './paths'
import {
  deleteSyncSecrets,
  GUID_SHAPE,
  HOME_TOKEN_SHAPE,
  loadSyncSecrets,
  saveSyncSecrets,
  type SyncSecrets,
  type SyncSecretsFs,
} from './syncSecrets'

export type SyncFetch = (url: string, init: RequestInit) => Promise<{ status: number; json(): Promise<unknown> }>

export type SyncStatus = DesktopSyncStatus
export type SyncLinkResult = DesktopSyncResult

export interface SyncLinkDeps {
  paths: DesktopPaths
  safeStorage: SafeStorageLike
  fs?: SyncSecretsFs
  fetch?: SyncFetch
  machineName: string
  allowLoopbackHttp: boolean
  isBusy: () => boolean
  restartApi: (sync: SyncSecrets | undefined) => Promise<void>
  now?: () => Date
}

const PAIR_TIMEOUT_MS = 20000
const BUSY = 'PAKO is restoring a backup. Try again when it has finished.'
const LOOPBACK = new Set(['localhost', '127.0.0.1', '[::1]'])

export function normalizeCloudUrl(raw: unknown, allowLoopbackHttp: boolean): string | null {
  if (typeof raw !== 'string') return null
  let url: URL
  try {
    url = new URL(raw.trim())
  } catch {
    return null
  }
  const httpOk = url.protocol === 'http:' && allowLoopbackHttp && LOOPBACK.has(url.hostname)
  if (url.protocol !== 'https:' && !httpOk) return null
  if (url.username || url.password || url.search || url.hash) return null
  const path = url.pathname.endsWith('/') ? url.pathname : `${url.pathname}/`
  return `${url.origin}${path}`
}

function statusOf(s: SyncSecrets): SyncStatus {
  return { paired: true, homeId: s.homeId, cloudUrl: s.cloudUrl, cloudCompanyId: s.cloudCompanyId, localCompanyId: s.localCompanyId }
}

function sanitize(message: string, code: string): string {
  let text = message.replace(/[\u0000-\u001f\u007f]/g, '')
  if (code) text = text.split(code).join('…')
  text = text.trim()
  return text.length > 200 ? `${text.slice(0, 200)}…` : text
}

async function cloudError(res: { status: number; json(): Promise<unknown> }, code: string): Promise<string> {
  if (res.status === 429) return 'Too many pairing attempts. Wait a minute and try again.'
  const body = (await res.json().catch(() => null)) as { title?: unknown; detail?: unknown } | null
  const message = typeof body?.title === 'string' ? body.title : typeof body?.detail === 'string' ? body.detail : ''
  const clean = sanitize(message, code)
  return clean || `The cloud refused the pairing (HTTP ${res.status}).`
}

export async function pairHome(
  input: { cloudUrl: unknown; code: unknown; localCompanyId: unknown },
  deps: SyncLinkDeps,
): Promise<SyncLinkResult> {
  if (deps.isBusy()) return { ok: false, error: BUSY }
  const cloudUrl = normalizeCloudUrl(input.cloudUrl, deps.allowLoopbackHttp)
  if (!cloudUrl) return { ok: false, error: 'Enter the cloud address, starting with https://.' }
  const code = typeof input.code === 'string' ? input.code.trim() : ''
  if (code.length === 0 || code.length > 64) return { ok: false, error: 'Enter the pairing code from the cloud Homes page.' }
  if (typeof input.localCompanyId !== 'string' || !GUID_SHAPE.test(input.localCompanyId)) {
    return { ok: false, error: 'Choose the company on this PC to pair.' }
  }
  const localCompanyId = input.localCompanyId
  if (!deps.safeStorage.isEncryptionAvailable()) {
    return { ok: false, error: 'Windows cannot protect the cloud credential on this PC, so it cannot be paired.' }
  }

  const fetchFn: SyncFetch = deps.fetch ?? ((url, init) => fetch(url, init))
  let res: { status: number; json(): Promise<unknown> }
  try {
    res = await fetchFn(`${cloudUrl}api/sync/pair`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Accept: 'application/json' },
      body: JSON.stringify({ code, machineName: deps.machineName }),
      redirect: 'error',
      signal: AbortSignal.timeout(PAIR_TIMEOUT_MS),
    })
  } catch {
    return { ok: false, error: `PAKO could not reach ${new URL(cloudUrl).host}. Check the address and the internet connection.` }
  }
  if (res.status !== 200) return { ok: false, error: await cloudError(res, code) }

  const body = (await res.json().catch(() => null)) as { homeId?: unknown; cloudCompanyId?: unknown; token?: unknown } | null
  if (
    typeof body?.homeId !== 'string' ||
    !GUID_SHAPE.test(body.homeId) ||
    typeof body.cloudCompanyId !== 'string' ||
    !GUID_SHAPE.test(body.cloudCompanyId) ||
    typeof body.token !== 'string' ||
    !HOME_TOKEN_SHAPE.test(body.token)
  ) {
    return { ok: false, error: 'The cloud returned an invalid pairing answer.' }
  }

  const secrets: SyncSecrets = {
    homeId: body.homeId,
    cloudUrl,
    cloudCompanyId: body.cloudCompanyId,
    localCompanyId,
    pairedAt: (deps.now ?? (() => new Date()))().toISOString(),
    token: body.token,
  }
  await saveSyncSecrets(deps.paths, secrets, { safeStorage: deps.safeStorage, fs: deps.fs })
  await deps.restartApi(secrets)
  return { ok: true, status: statusOf(secrets) }
}

export async function unpairHome(deps: SyncLinkDeps): Promise<SyncLinkResult> {
  if (deps.isBusy()) return { ok: false, error: BUSY }
  await deleteSyncSecrets(deps.paths, { fs: deps.fs })
  await deps.restartApi(undefined)
  return { ok: true, status: { paired: false } }
}

export async function readSyncStatus(deps: Pick<SyncLinkDeps, 'paths' | 'safeStorage' | 'fs' | 'now'>): Promise<SyncStatus> {
  const loaded = await loadSyncSecrets(deps.paths, { safeStorage: deps.safeStorage, fs: deps.fs, now: deps.now })
  if (loaded.ok) return statusOf(loaded)
  return loaded.reason === 'absent' ? { paired: false } : { paired: false, reason: loaded.reason }
}

export interface ApiRestarterDeps {
  exclusive<T>(fn: () => Promise<T>): Promise<T>
  stopApi(): Promise<void>
  startApi(): Promise<void>
  setEnv(env: Record<string, string>): void
  apiEnv(till: number | undefined, sync: SyncSecrets | undefined): Record<string, string>
  currentTill(): number | undefined
}

export function createApiRestarter(deps: ApiRestarterDeps): (sync: SyncSecrets | undefined) => Promise<void> {
  return (sync) =>
    deps.exclusive(async () => {
      await deps.stopApi()
      deps.setEnv(deps.apiEnv(deps.currentTill(), sync))
      await deps.startApi()
    })
}
