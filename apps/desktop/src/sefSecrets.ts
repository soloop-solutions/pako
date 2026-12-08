import { promises as nodeFs } from 'node:fs'
import { randomBytes as nodeRandomBytes } from 'node:crypto'
import nodePath from 'node:path'
import type { ConfigFs, SafeStorageLike } from './config'
import type { DesktopPaths } from './paths'

export interface SefSecretsFs extends ConfigFs {
  rename(from: string, to: string): Promise<void>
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

const realFs: SefSecretsFs = {
  exists: async (p) => {
    try {
      await nodeFs.access(p)
      return true
    } catch {
      return false
    }
  },
  readFile: (p) => nodeFs.readFile(p, 'utf8'),
  writeFile: (p, d) => nodeFs.writeFile(p, d, { encoding: 'utf8', mode: 0o600 }),
  mkdir: async (p) => {
    await nodeFs.mkdir(p, { recursive: true })
  },
  rename: (from, to) => nodeFs.rename(from, to),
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
    const aside = nodePath.join(nodePath.dirname(paths.sefSecretsFile), `sef-secrets.unreadable-${stamp}.json`)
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
  await fs.writeFile(paths.sefSecretsFile, JSON.stringify(stored, null, 2))
  return { ok: true, masterKey, token, created: true }
}

async function tryOpen(
  file: string,
  fs: SefSecretsFs,
  safe: SafeStorageLike,
): Promise<{ masterKey: string; token: string } | null> {
  try {
    const stored = JSON.parse(await fs.readFile(file)) as Partial<StoredSefSecrets>
    if (stored.version !== 1 || typeof stored.sealedMasterKey !== 'string' || typeof stored.sealedToken !== 'string') return null
    const masterKey = safe.decryptString(Buffer.from(stored.sealedMasterKey, 'base64'))
    const token = safe.decryptString(Buffer.from(stored.sealedToken, 'base64'))
    if (Buffer.from(masterKey, 'base64').length !== 32 || !TOKEN_SHAPE.test(token)) return null
    return { masterKey, token }
  } catch {
    return null
  }
}
