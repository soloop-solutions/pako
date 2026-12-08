import { promises as nodeFs } from 'node:fs'
import { randomBytes as nodeRandomBytes } from 'node:crypto'
import nodePath from 'node:path'
import type { ConfigFs, SafeStorageLike } from './config'
import type { DesktopPaths } from './paths'

export interface SefSecretsFs extends ConfigFs {
  rename(from: string, to: string): Promise<void>
  rm(path: string): Promise<void>
}

export interface SefSecretsDeps {
  safeStorage: SafeStorageLike
  fs?: SefSecretsFs
  randomBytes?: (n: number) => Buffer
  now?: () => Date
}

export type SefSecretsResult =
  | { ok: true; masterKey: string; token: string; created: boolean }
  | { ok: false; reason: 'encryption-unavailable' | 'unreadable' }

interface StoredSefSecrets {
  version: 1
  sealedMasterKey: string
  sealedToken: string
}

export const realFs: SefSecretsFs = {
  exists: async (p) => {
    try {
      await nodeFs.access(p)
      return true
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code === 'ENOENT') return false
      throw error
    }
  },
  readFile: (p) => nodeFs.readFile(p, 'utf8'),
  writeFile: async (p, d) => {
    const handle = await nodeFs.open(p, 'w', 0o600)
    try {
      await handle.writeFile(d, 'utf8')
      await handle.sync()
    } finally {
      await handle.close()
    }
  },
  mkdir: async (p) => {
    await nodeFs.mkdir(p, { recursive: true })
  },
  rename: (from, to) => nodeFs.rename(from, to),
  rm: (p) => nodeFs.rm(p, { force: true }),
}

const TOKEN_SHAPE = /^sef_[0-9a-f]{32}_[A-Za-z0-9_-]{43}$/

export async function loadOrCreateSefSecrets(paths: DesktopPaths, deps: SefSecretsDeps): Promise<SefSecretsResult> {
  const safe = deps.safeStorage
  if (!safe.isEncryptionAvailable()) return { ok: false, reason: 'encryption-unavailable' }
  const fs = deps.fs ?? realFs
  const randomBytes = deps.randomBytes ?? nodeRandomBytes
  const now = deps.now ?? (() => new Date())

  if (await fs.exists(paths.sefSecretsFile)) {
    const opened = await tryOpen(paths.sefSecretsFile, fs, safe)
    if (opened) return { ok: true, ...opened, created: false }
    const stamp = now().toISOString().replace(/[:.]/g, '-')
    const dir = nodePath.dirname(paths.sefSecretsFile)
    let aside = nodePath.join(dir, `sef-secrets.unreadable-${stamp}.json`)
    for (let n = 1; await fs.exists(aside); n++) aside = nodePath.join(dir, `sef-secrets.unreadable-${stamp}-${n}.json`)
    await fs.rename(paths.sefSecretsFile, aside)
  }

  const masterKey = randomBytes(32).toString('base64')
  const token = `sef_${randomBytes(16).toString('hex')}_${randomBytes(32).toString('base64url')}`
  const stored: StoredSefSecrets = {
    version: 1,
    sealedMasterKey: safe.encryptString(masterKey).toString('base64'),
    sealedToken: safe.encryptString(token).toString('base64'),
  }
  await fs.mkdir(paths.dataDir)
  const tmp = `${paths.sefSecretsFile}.${randomBytes(6).toString('hex')}.tmp`
  try {
    await fs.writeFile(tmp, JSON.stringify(stored, null, 2))
    await fs.rename(tmp, paths.sefSecretsFile)
  } catch (error) {
    await fs.rm(tmp).catch(() => {})
    throw error
  }
  return { ok: true, masterKey, token, created: true }
}

async function tryOpen(
  file: string,
  fs: SefSecretsFs,
  safe: SafeStorageLike,
): Promise<{ masterKey: string; token: string } | null> {
  const text = await fs.readFile(file)
  try {
    const stored = JSON.parse(text) as Partial<StoredSefSecrets>
    if (stored.version !== 1 || typeof stored.sealedMasterKey !== 'string' || typeof stored.sealedToken !== 'string') return null
    const masterKey = safe.decryptString(Buffer.from(stored.sealedMasterKey, 'base64'))
    const token = safe.decryptString(Buffer.from(stored.sealedToken, 'base64'))
    if (Buffer.from(masterKey, 'base64').length !== 32 || !TOKEN_SHAPE.test(token)) return null
    return { masterKey, token }
  } catch {
    return null
  }
}
