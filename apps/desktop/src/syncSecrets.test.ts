import { describe, expect, it } from 'vitest'
import type { SafeStorageLike } from './config'
import { resolvePaths } from './paths'
import { deleteSyncSecrets, loadSyncSecrets, saveSyncSecrets, type SyncSecrets, type SyncSecretsFs } from './syncSecrets'

function memFs(): SyncSecretsFs & { files: Map<string, string> } {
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
const token = `pkh_${'a'.repeat(32)}_${'B'.repeat(43)}`
const secrets: SyncSecrets = {
  homeId: '5e7f0000-0000-4000-8000-000000000001',
  cloudUrl: 'https://app.pako.example/',
  cloudCompanyId: '66660000-0000-4000-8000-000000000001',
  localCompanyId: '77770000-0000-4000-8000-000000000001',
  pairedAt: '2026-12-09T10:00:00.000Z',
  token,
}

describe('syncSecrets', () => {
  it('syncSecrets: sealed, no plain token', async () => {
    const fs = memFs()
    await saveSyncSecrets(paths, secrets, { safeStorage: reversing, fs })
    const raw = fs.files.get(paths.syncSecretsFile)!
    expect(raw).not.toContain(token)
    const stored = JSON.parse(raw)
    expect(stored.version).toBe(1)
    expect(Object.keys(stored).sort()).toEqual(
      ['cloudCompanyId', 'cloudUrl', 'homeId', 'localCompanyId', 'pairedAt', 'sealedToken', 'version'].sort(),
    )
    expect([...fs.files.keys()].filter((k) => k.endsWith('.tmp'))).toEqual([])
    expect(await loadSyncSecrets(paths, { safeStorage: reversing, fs })).toEqual({ ok: true, ...secrets })
  })

  it('syncSecrets: absent when no file', async () => {
    expect(await loadSyncSecrets(paths, { safeStorage: reversing, fs: memFs() })).toEqual({ ok: false, reason: 'absent' })
  })

  it('syncSecrets: encryption unavailable writes nothing', async () => {
    const fs = memFs()
    const off = { ...reversing, isEncryptionAvailable: () => false }
    await expect(saveSyncSecrets(paths, secrets, { safeStorage: off, fs })).rejects.toThrow()
    expect(fs.files.size).toBe(0)
    await saveSyncSecrets(paths, secrets, { safeStorage: reversing, fs })
    expect(await loadSyncSecrets(paths, { safeStorage: off, fs })).toEqual({ ok: false, reason: 'encryption-unavailable' })
    expect(fs.files.has(paths.syncSecretsFile)).toBe(true)
  })

  it('syncSecrets: unreadable set aside', async () => {
    const fs = memFs()
    await saveSyncSecrets(paths, secrets, { safeStorage: reversing, fs })
    const original = fs.files.get(paths.syncSecretsFile)!
    const broken: SafeStorageLike = {
      ...reversing,
      decryptString: () => {
        throw new Error('cannot decrypt')
      },
    }
    const now = () => new Date('2026-12-09T10:20:30.123Z')
    expect(await loadSyncSecrets(paths, { safeStorage: broken, fs, now })).toEqual({ ok: false, reason: 'unreadable' })
    expect(fs.files.has(paths.syncSecretsFile)).toBe(false)
    const aside = [...fs.files.keys()].filter((k) => k.includes('sync-secrets.unreadable-'))
    expect(aside).toHaveLength(1)
    expect(fs.files.get(aside[0]!)).toBe(original)

    fs.files.set(paths.syncSecretsFile, '{not json')
    expect(await loadSyncSecrets(paths, { safeStorage: reversing, fs, now })).toEqual({ ok: false, reason: 'unreadable' })
    const both = [...fs.files.keys()].filter((k) => k.includes('sync-secrets.unreadable-'))
    expect(both).toHaveLength(2)
    expect(fs.files.get(aside[0]!)).toBe(original)
  })

  it('syncSecrets: malformed token refused, error does not echo it', async () => {
    const fs = memFs()
    const bad = `pkh_${'a'.repeat(32)}_short`
    const err = await saveSyncSecrets(paths, { ...secrets, token: bad }, { safeStorage: reversing, fs }).catch((e: Error) => e)
    expect(err).toBeInstanceOf(Error)
    expect((err as Error).message).not.toContain(bad)
    expect(fs.files.size).toBe(0)
  })

  it('syncSecrets: delete removes the file', async () => {
    const fs = memFs()
    await saveSyncSecrets(paths, secrets, { safeStorage: reversing, fs })
    await deleteSyncSecrets(paths, { fs })
    expect(fs.files.size).toBe(0)
  })

  it('syncSecrets: a file the API would refuse loads as unreadable and is set aside', async () => {
    const zero = '00000000-0000-0000-0000-000000000000'
    for (const bad of [{ cloudUrl: 'http://app.pako.example/' }, { localCompanyId: zero }, { homeId: zero }, { cloudCompanyId: zero }]) {
      const fs = memFs()
      const raw = JSON.stringify({ version: 1, ...secrets, token: undefined, sealedToken: reversing.encryptString(token).toString('base64'), ...bad })
      fs.files.set(paths.syncSecretsFile, raw)
      expect(await loadSyncSecrets(paths, { safeStorage: reversing, fs })).toEqual({ ok: false, reason: 'unreadable' })
      expect(fs.files.has(paths.syncSecretsFile)).toBe(false)
      const aside = [...fs.files.keys()].filter((k) => k.includes('sync-secrets.unreadable-'))
      expect(fs.files.get(aside[0]!)).toBe(raw)
    }
  })

  it('syncSecrets: loopback http only when allowed, never saved otherwise', async () => {
    const local = { ...secrets, cloudUrl: 'http://127.0.0.1:5248/' }
    const fs = memFs()
    await expect(saveSyncSecrets(paths, local, { safeStorage: reversing, fs })).rejects.toThrow()
    expect(fs.files.size).toBe(0)
    await saveSyncSecrets(paths, local, { safeStorage: reversing, fs, allowLoopbackHttp: true })
    expect(await loadSyncSecrets(paths, { safeStorage: reversing, fs, allowLoopbackHttp: true })).toEqual({ ok: true, ...local })
  })

  it('syncSecrets: peek never moves a bad file', async () => {
    const fs = memFs()
    fs.files.set(paths.syncSecretsFile, '{not json')
    expect(await loadSyncSecrets(paths, { safeStorage: reversing, fs, peek: true })).toEqual({ ok: false, reason: 'unreadable' })
    expect([...fs.files.keys()]).toEqual([paths.syncSecretsFile])
  })
})
