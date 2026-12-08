import { describe, expect, it } from 'vitest'
import type { SafeStorageLike } from './config'
import { resolvePaths } from './paths'
import { loadOrCreateSefSecrets, type SefSecretsFs } from './sefSecrets'

function memFs(): SefSecretsFs & { files: Map<string, string> } {
  const files = new Map<string, string>()
  return {
    files,
    exists: async (p) => files.has(p),
    readFile: async (p) => files.get(p)!,
    writeFile: async (p, d) => {
      files.set(p, d)
    },
    mkdir: async () => {},
    rename: async (from, to) => {
      files.set(to, files.get(from)!)
      files.delete(from)
    },
  }
}

const reversing: SafeStorageLike = {
  isEncryptionAvailable: () => true,
  encryptString: (s) => Buffer.from([...s].reverse().join('')),
  decryptString: (b) => [...b.toString()].reverse().join(''),
}

const paths = resolvePaths('/data/app')
const tokenShape = /^sef_[0-9a-f]{32}_[A-Za-z0-9_-]{43}$/

describe('secrets', () => {
  it('secrets: created sealed, file holds no plain value', async () => {
    const fs = memFs()
    const r = await loadOrCreateSefSecrets(paths, { safeStorage: reversing, fs })
    if (!r.ok) throw new Error('expected ok')
    expect(r.created).toBe(true)
    expect(Buffer.from(r.masterKey, 'base64')).toHaveLength(32)
    expect(r.token).toMatch(tokenShape)
    const raw = fs.files.get(paths.sefSecretsFile)!
    expect(raw).not.toContain(r.masterKey)
    expect(raw).not.toContain(r.token)
    const stored = JSON.parse(raw)
    expect(stored.version).toBe(1)
    expect(Object.keys(stored).sort()).toEqual(['sealedMasterKey', 'sealedToken', 'version'])
  })

  it('secrets: second load returns the same values', async () => {
    const fs = memFs()
    const first = await loadOrCreateSefSecrets(paths, { safeStorage: reversing, fs })
    const second = await loadOrCreateSefSecrets(paths, { safeStorage: reversing, fs })
    if (!first.ok || !second.ok) throw new Error('expected ok')
    expect(second.masterKey).toBe(first.masterKey)
    expect(second.token).toBe(first.token)
    expect(second.created).toBe(false)
  })

  it('secrets: encryption unavailable writes nothing', async () => {
    const fs = memFs()
    const r = await loadOrCreateSefSecrets(paths, { safeStorage: { ...reversing, isEncryptionAvailable: () => false }, fs })
    expect(r).toEqual({ ok: false, reason: 'encryption-unavailable' })
    expect(fs.files.size).toBe(0)
  })

  it('secrets: unreadable are set aside, never overwritten', async () => {
    const fs = memFs()
    const first = await loadOrCreateSefSecrets(paths, { safeStorage: reversing, fs })
    if (!first.ok) throw new Error('expected ok')
    const original = fs.files.get(paths.sefSecretsFile)!
    const broken: SafeStorageLike = {
      ...reversing,
      decryptString: () => {
        throw new Error('cannot decrypt')
      },
    }
    const r = await loadOrCreateSefSecrets(paths, { safeStorage: broken, fs, now: () => new Date('2026-12-09T10:20:30.123Z') })
    if (!r.ok) throw new Error('expected ok')
    expect(r.created).toBe(true)
    expect(r.masterKey).not.toBe(first.masterKey)
    const aside = [...fs.files.keys()].filter((k) => k.includes('sef-secrets.unreadable-'))
    expect(aside).toHaveLength(1)
    expect(aside[0]).toMatch(/sef-secrets\.unreadable-.+\.json$/)
    expect(fs.files.get(aside[0]!)).toBe(original)
    expect(fs.files.get(paths.sefSecretsFile)).not.toBe(original)
  })
})
