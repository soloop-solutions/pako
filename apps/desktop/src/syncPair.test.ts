import { describe, expect, it } from 'vitest'
import type { SafeStorageLike } from './config'
import { resolvePaths } from './paths'
import {
  createApiRestarter,
  normalizeCloudUrl,
  pairHome,
  readSyncStatus,
  unpairHome,
  type SyncFetch,
  type SyncLinkDeps,
} from './syncPair'
import { loadSyncSecrets, saveSyncSecrets, type SyncSecrets, type SyncSecretsFs } from './syncSecrets'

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
const token = `pkh_${'c'.repeat(32)}_${'D'.repeat(43)}`
const homeId = '5e7f0000-0000-4000-8000-000000000001'
const cloudCompanyId = '66660000-0000-4000-8000-000000000001'
const localCompanyId = '77770000-0000-4000-8000-000000000001'
const code = 'K7QX2M9P'

function setup(answer: { status: number; body: unknown } | Error = { status: 200, body: { homeId, cloudCompanyId, token } }) {
  const fs = memFs()
  const calls: { url: string; init: RequestInit }[] = []
  const restarts: (SyncSecrets | undefined)[] = []
  const fetch: SyncFetch = async (url, init) => {
    calls.push({ url, init })
    if (answer instanceof Error) throw answer
    return { status: answer.status, json: async () => answer.body }
  }
  const deps: SyncLinkDeps = {
    paths,
    safeStorage: reversing,
    fs,
    fetch,
    machineName: 'SHOP-PC',
    allowLoopbackHttp: false,
    isBusy: () => false,
    restartApi: async (sync) => {
      restarts.push(sync)
    },
    now: () => new Date('2026-12-09T10:00:00.000Z'),
  }
  return { fs, calls, restarts, deps }
}

describe('syncPair', () => {
  it('syncPair: posts code, seals token, writes file with cloudCompanyId, restarts api', async () => {
    const { fs, calls, restarts, deps } = setup()
    const r = await pairHome({ cloudUrl: ' https://app.pako.example ', code, localCompanyId }, deps)
    expect(r).toEqual({
      ok: true,
      status: { paired: true, homeId, cloudUrl: 'https://app.pako.example/', cloudCompanyId, localCompanyId },
    })
    expect(JSON.stringify(r)).not.toContain(token)
    expect(calls).toHaveLength(1)
    expect(calls[0]!.url).toBe('https://app.pako.example/api/sync/pair')
    expect(calls[0]!.init.method).toBe('POST')
    expect(calls[0]!.init.redirect).toBe('error')
    expect(JSON.parse(calls[0]!.init.body as string)).toEqual({ code, machineName: 'SHOP-PC' })
    const raw = fs.files.get(paths.syncSecretsFile)!
    expect(raw).not.toContain(token)
    expect(JSON.parse(raw).cloudCompanyId).toBe(cloudCompanyId)
    const loaded = await loadSyncSecrets(paths, { safeStorage: reversing, fs })
    expect(loaded).toEqual({
      ok: true,
      homeId,
      cloudUrl: 'https://app.pako.example/',
      cloudCompanyId,
      localCompanyId,
      pairedAt: '2026-12-09T10:00:00.000Z',
      token,
    })
    expect(restarts).toHaveLength(1)
    expect(restarts[0]).toMatchObject({ homeId, token, cloudCompanyId, localCompanyId })
  })

  it('syncPair: cloud 400 surfaces message, writes nothing', async () => {
    const { fs, restarts, deps } = setup({
      status: 400,
      body: { title: `The pairing code ${code} is invalid\u0007 or has expired.`, code: 'SyncPairingCodeInvalid' },
    })
    const r = await pairHome({ cloudUrl: 'https://app.pako.example/', code, localCompanyId }, deps)
    expect(r.ok).toBe(false)
    if (r.ok) return
    expect(r.error).toContain('invalid')
    expect(r.error).not.toContain(code)
    expect(r.error).not.toContain('\u0007')
    expect(fs.files.size).toBe(0)
    expect(restarts).toEqual([])
  })

  it('syncPair: unreachable cloud or redirect writes nothing and does not echo the code', async () => {
    const { fs, restarts, deps } = setup(new TypeError(`fetch failed for ${code}`))
    const r = await pairHome({ cloudUrl: 'https://app.pako.example/', code, localCompanyId }, deps)
    expect(r.ok).toBe(false)
    expect(JSON.stringify(r)).not.toContain(code)
    expect(fs.files.size).toBe(0)
    expect(restarts).toEqual([])
  })

  it('syncPair: malformed token in the answer writes nothing', async () => {
    const { fs, restarts, deps } = setup({ status: 200, body: { homeId, cloudCompanyId, token: 'pkh_bad' } })
    const r = await pairHome({ cloudUrl: 'https://app.pako.example/', code, localCompanyId }, deps)
    expect(r.ok).toBe(false)
    expect(JSON.stringify(r)).not.toContain('pkh_bad')
    expect(fs.files.size).toBe(0)
    expect(restarts).toEqual([])
  })

  it('syncPair: refused before any call when input is bad, encryption is off or a restore runs', async () => {
    const bad = [
      { cloudUrl: 'http://app.pako.example/', code, localCompanyId },
      { cloudUrl: 'https://app.pako.example/', code: '', localCompanyId },
      { cloudUrl: 'https://app.pako.example/', code, localCompanyId: 'nope' },
      { cloudUrl: 'https://app.pako.example/', code, localCompanyId: '00000000-0000-0000-0000-000000000000' },
    ]
    for (const input of bad) {
      const { calls, deps } = setup()
      expect((await pairHome(input, deps)).ok).toBe(false)
      expect(calls).toEqual([])
    }
    const off = setup()
    off.deps.safeStorage = { ...reversing, isEncryptionAvailable: () => false }
    expect((await pairHome({ cloudUrl: 'https://app.pako.example/', code, localCompanyId }, off.deps)).ok).toBe(false)
    expect(off.calls).toEqual([])
    const busy = setup()
    busy.deps.isBusy = () => true
    expect((await pairHome({ cloudUrl: 'https://app.pako.example/', code, localCompanyId }, busy.deps)).ok).toBe(false)
    expect(busy.calls).toEqual([])
  })

  it('syncUnpair: deletes file, restarts api with current till setting', async () => {
    const { fs, restarts, deps } = setup()
    await saveSyncSecrets(
      paths,
      { homeId, cloudUrl: 'https://app.pako.example/', cloudCompanyId, localCompanyId, pairedAt: '2026-12-09T10:00:00.000Z', token },
      { safeStorage: reversing, fs },
    )
    const log: string[] = []
    deps.restartApi = createApiRestarter({
      exclusive: async (fn) => {
        log.push('exclusive')
        return fn()
      },
      stopApi: async () => {
        log.push('stop')
      },
      startApi: async () => {
        log.push('start')
      },
      setEnv: (env) => {
        log.push(`env:${env.till}:${env.sync}`)
      },
      apiEnv: (till, sync) => ({ till: String(till), sync: sync ? sync.homeId : 'none' }),
      currentTill: () => 5300,
    })
    const r = await unpairHome(deps)
    expect(r).toEqual({ ok: true, status: { paired: false } })
    expect(fs.files.size).toBe(0)
    expect(log).toEqual(['exclusive', 'stop', 'env:5300:none', 'start'])
    expect(restarts).toEqual([])
  })

  it('syncStatus: from the file, never the token', async () => {
    const { fs, deps } = setup()
    expect(await readSyncStatus(deps)).toEqual({ paired: false })
    await saveSyncSecrets(
      paths,
      { homeId, cloudUrl: 'https://app.pako.example/', cloudCompanyId, localCompanyId, pairedAt: '2026-12-09T10:00:00.000Z', token },
      { safeStorage: reversing, fs },
    )
    const status = await readSyncStatus(deps)
    expect(status).toEqual({ paired: true, homeId, cloudUrl: 'https://app.pako.example/', cloudCompanyId, localCompanyId })
  })

  it('cloudUrl: https only, loopback http in a dev build, trailing slash, no credentials', () => {
    expect(normalizeCloudUrl('https://app.pako.example', false)).toBe('https://app.pako.example/')
    expect(normalizeCloudUrl('https://app.pako.example/pako', false)).toBe('https://app.pako.example/pako/')
    expect(normalizeCloudUrl('http://app.pako.example/', false)).toBeNull()
    expect(normalizeCloudUrl('http://localhost:5248', false)).toBeNull()
    expect(normalizeCloudUrl('http://localhost:5248', true)).toBe('http://localhost:5248/')
    expect(normalizeCloudUrl('http://127.0.0.1:5248/', true)).toBe('http://127.0.0.1:5248/')
    expect(normalizeCloudUrl('http://app.pako.example/', true)).toBeNull()
    expect(normalizeCloudUrl('https://user:pw@app.pako.example/', false)).toBeNull()
    expect(normalizeCloudUrl('https://app.pako.example/?x=1', false)).toBeNull()
    expect(normalizeCloudUrl('ftp://app.pako.example/', true)).toBeNull()
    expect(normalizeCloudUrl(42, true)).toBeNull()
  })

  it('syncPair: zero GUID in the cloud answer writes nothing', async () => {
    const zero = '00000000-0000-0000-0000-000000000000'
    for (const body of [{ homeId: zero, cloudCompanyId, token }, { homeId, cloudCompanyId: zero, token }]) {
      const { fs, restarts, deps } = setup({ status: 200, body })
      expect((await pairHome({ cloudUrl: 'https://app.pako.example/', code, localCompanyId }, deps)).ok).toBe(false)
      expect(fs.files.size).toBe(0)
      expect(restarts).toEqual([])
    }
  })

  it('syncStatus: a corrupt file stays in place', async () => {
    const { fs, deps } = setup()
    fs.files.set(paths.syncSecretsFile, '{not json')
    expect(await readSyncStatus(deps)).toEqual({ paired: false, reason: 'unreadable' })
    expect([...fs.files.keys()]).toEqual([paths.syncSecretsFile])
    expect(fs.files.get(paths.syncSecretsFile)).toBe('{not json')
  })
})
