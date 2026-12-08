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
    rm: async (p) => {
      files.delete(p)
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

  it('secrets: failed rename leaves the old file and no temp', async () => {
    const fs = memFs()
    const first = await loadOrCreateSefSecrets(paths, { safeStorage: reversing, fs })
    if (!first.ok) throw new Error('expected ok')
    const original = fs.files.get(paths.sefSecretsFile)!
    const failing = { ...fs, rename: async () => { throw new Error('rename failed') } }
    await rm(fs, paths.sefSecretsFile)
    fs.files.set(paths.sefSecretsFile, original)
    const broken: SafeStorageLike = { ...reversing, decryptString: () => { throw new Error('x') } }
    await expect(loadOrCreateSefSecrets(paths, { safeStorage: broken, fs: failing })).rejects.toThrow('rename failed')
    expect(fs.files.get(paths.sefSecretsFile)).toBe(original)
    expect([...fs.files.keys()].filter((k) => k.endsWith('.tmp'))).toEqual([])
  })

  it('secrets: a crash between temp write and rename keeps the old file', async () => {
    const fs = memFs()
    const crashing = { ...fs, rename: async () => { throw new Error('crash') }, rm: async () => {} }
    await expect(loadOrCreateSefSecrets(paths, { safeStorage: reversing, fs: crashing })).rejects.toThrow('crash')
    expect(fs.files.has(paths.sefSecretsFile)).toBe(false)
    const again = await loadOrCreateSefSecrets(paths, { safeStorage: reversing, fs })
    expect(again.ok && again.created).toBe(true)
  })

  it('secrets: a read error propagates and the file is not set aside', async () => {
    const fs = memFs()
    await loadOrCreateSefSecrets(paths, { safeStorage: reversing, fs })
    const locked = { ...fs, readFile: async () => { throw Object.assign(new Error('busy'), { code: 'EBUSY' }) } }
    await expect(loadOrCreateSefSecrets(paths, { safeStorage: reversing, fs: locked })).rejects.toThrow('busy')
    expect(fs.files.has(paths.sefSecretsFile)).toBe(true)
    expect([...fs.files.keys()].some((k) => k.includes('unreadable'))).toBe(false)
  })

  it('secrets: set-aside never overwrites an existing aside file', async () => {
    const fs = memFs()
    const now = () => new Date('2026-12-09T10:20:30.123Z')
    const broken: SafeStorageLike = { ...reversing, decryptString: () => { throw new Error('x') } }
    await loadOrCreateSefSecrets(paths, { safeStorage: reversing, fs })
    await loadOrCreateSefSecrets(paths, { safeStorage: broken, fs, now })
    const firstAside = [...fs.files.keys()].find((k) => k.includes('unreadable'))!
    const firstContent = fs.files.get(firstAside)
    await loadOrCreateSefSecrets(paths, { safeStorage: broken, fs, now })
    const asides = [...fs.files.keys()].filter((k) => k.includes('unreadable'))
    expect(asides).toHaveLength(2)
    expect(fs.files.get(firstAside)).toBe(firstContent)
  })

  it('secrets: deterministic bytes give exact values and no raw segment on disk', async () => {
    const fs = memFs()
    const seq = [Buffer.alloc(32, 1), Buffer.alloc(16, 0xab), Buffer.alloc(32, 0xfb), Buffer.alloc(6, 2)]
    let i = 0
    const r = await loadOrCreateSefSecrets(paths, { safeStorage: reversing, fs, randomBytes: () => seq[i++]! })
    if (!r.ok) throw new Error('expected ok')
    expect(r.masterKey).toBe(Buffer.alloc(32, 1).toString('base64'))
    expect(r.token).toBe(`sef_${'ab'.repeat(16)}_${Buffer.alloc(32, 0xfb).toString('base64url')}`)
    const raw = fs.files.get(paths.sefSecretsFile)!
    expect(raw).not.toContain('ab'.repeat(16))
    expect(raw).not.toContain(Buffer.alloc(32, 0xfb).toString('base64url'))
    expect(raw).not.toContain(r.masterKey)
  })
})

async function rm(fs: { files: Map<string, string> }, p: string) {
  fs.files.delete(p)
}
