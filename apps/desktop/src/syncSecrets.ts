import { randomBytes as nodeRandomBytes } from 'node:crypto'
import nodePath from 'node:path'
import type { SafeStorageLike } from './config'
import type { DesktopPaths } from './paths'
import { realFs, type SefSecretsFs } from './sefSecrets'

export type SyncSecretsFs = SefSecretsFs

export interface SyncSecrets {
  homeId: string
  cloudUrl: string
  cloudCompanyId: string
  localCompanyId: string
  pairedAt: string
  token: string
}

export interface SyncSecretsDeps {
  safeStorage: SafeStorageLike
  fs?: SyncSecretsFs
  randomBytes?: (n: number) => Buffer
  now?: () => Date
  allowLoopbackHttp?: boolean
  peek?: boolean
}

export type SyncSecretsResult =
  | ({ ok: true } & SyncSecrets)
  | { ok: false; reason: 'absent' | 'encryption-unavailable' | 'unreadable' }

interface StoredSyncSecrets {
  version: 1
  homeId: string
  cloudUrl: string
  cloudCompanyId: string
  localCompanyId: string
  pairedAt: string
  sealedToken: string
}

export const HOME_TOKEN_SHAPE = /^pkh_[0-9a-f]{32}_[A-Za-z0-9_-]{43}$/
const GUID_SHAPE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const EMPTY_GUID = /^[0-]+$/
const LOOPBACK = new Set(['localhost', '127.0.0.1', '[::1]'])

export function isGuid(value: unknown): value is string {
  return typeof value === 'string' && GUID_SHAPE.test(value) && !EMPTY_GUID.test(value)
}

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

function wellFormed(s: Omit<SyncSecrets, 'token'>, allowLoopbackHttp: boolean): boolean {
  return (
    isGuid(s.homeId) &&
    isGuid(s.cloudCompanyId) &&
    isGuid(s.localCompanyId) &&
    normalizeCloudUrl(s.cloudUrl, allowLoopbackHttp) === s.cloudUrl &&
    typeof s.pairedAt === 'string' &&
    !Number.isNaN(Date.parse(s.pairedAt))
  )
}

export async function loadSyncSecrets(paths: DesktopPaths, deps: SyncSecretsDeps): Promise<SyncSecretsResult> {
  const fs = deps.fs ?? realFs
  const now = deps.now ?? (() => new Date())
  if (!(await fs.exists(paths.syncSecretsFile))) return { ok: false, reason: 'absent' }
  if (!deps.safeStorage.isEncryptionAvailable()) return { ok: false, reason: 'encryption-unavailable' }
  const opened = await tryOpen(paths.syncSecretsFile, fs, deps.safeStorage, deps.allowLoopbackHttp ?? false)
  if (opened) return { ok: true, ...opened }
  if (deps.peek) return { ok: false, reason: 'unreadable' }
  const stamp = now().toISOString().replace(/[:.]/g, '-')
  const dir = nodePath.dirname(paths.syncSecretsFile)
  let aside = nodePath.join(dir, `sync-secrets.unreadable-${stamp}.json`)
  for (let n = 1; await fs.exists(aside); n++) aside = nodePath.join(dir, `sync-secrets.unreadable-${stamp}-${n}.json`)
  await fs.rename(paths.syncSecretsFile, aside)
  return { ok: false, reason: 'unreadable' }
}

export async function saveSyncSecrets(paths: DesktopPaths, secrets: SyncSecrets, deps: SyncSecretsDeps): Promise<void> {
  const safe = deps.safeStorage
  if (!safe.isEncryptionAvailable()) throw new Error('Windows cannot protect the cloud credential on this PC.')
  if (!HOME_TOKEN_SHAPE.test(secrets.token) || !wellFormed(secrets, deps.allowLoopbackHttp ?? false)) throw new Error('The pairing answer is not valid.')
  const fs = deps.fs ?? realFs
  const randomBytes = deps.randomBytes ?? nodeRandomBytes
  const stored: StoredSyncSecrets = {
    version: 1,
    homeId: secrets.homeId,
    cloudUrl: secrets.cloudUrl,
    cloudCompanyId: secrets.cloudCompanyId,
    localCompanyId: secrets.localCompanyId,
    pairedAt: secrets.pairedAt,
    sealedToken: safe.encryptString(secrets.token).toString('base64'),
  }
  await fs.mkdir(paths.dataDir)
  const tmp = `${paths.syncSecretsFile}.${randomBytes(6).toString('hex')}.tmp`
  try {
    await fs.writeFile(tmp, JSON.stringify(stored, null, 2))
    await fs.rename(tmp, paths.syncSecretsFile)
  } catch (error) {
    await fs.rm(tmp).catch(() => {})
    throw error
  }
}

export async function deleteSyncSecrets(paths: DesktopPaths, deps: { fs?: SyncSecretsFs }): Promise<void> {
  await (deps.fs ?? realFs).rm(paths.syncSecretsFile)
}

async function tryOpen(file: string, fs: SyncSecretsFs, safe: SafeStorageLike, allowLoopbackHttp: boolean): Promise<SyncSecrets | null> {
  const text = await fs.readFile(file)
  try {
    const stored = JSON.parse(text) as Partial<StoredSyncSecrets>
    if (stored.version !== 1 || typeof stored.sealedToken !== 'string') return null
    const fields = {
      homeId: stored.homeId as string,
      cloudUrl: stored.cloudUrl as string,
      cloudCompanyId: stored.cloudCompanyId as string,
      localCompanyId: stored.localCompanyId as string,
      pairedAt: stored.pairedAt as string,
    }
    if (!wellFormed(fields, allowLoopbackHttp)) return null
    const token = safe.decryptString(Buffer.from(stored.sealedToken, 'base64'))
    if (!HOME_TOKEN_SHAPE.test(token)) return null
    return { ...fields, token }
  } catch {
    return null
  }
}
