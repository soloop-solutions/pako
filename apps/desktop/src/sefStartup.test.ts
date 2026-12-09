import { describe, expect, it, vi } from 'vitest'
import type { AtkConfig } from './atkConfig'
import { resolvePaths } from './paths'
import { prepareSefLocal, sefPortForRestart, type SefStartupDeps } from './sefStartup'

const paths = resolvePaths('/data')
const atk: AtkConfig = { applicationId: '5', baseUrl: 'https://fiskalizimi-test.atk-ks.org' }

function deps(over: Partial<SefStartupDeps> = {}): SefStartupDeps {
  return {
    atkFile: '/res/sef/atk.json',
    readAtk: async () => atk,
    loadSecrets: async () => ({ ok: true, masterKey: 'mk', token: 'tok', created: false }),
    pathExists: async () => false,
    getFreePort: async () => 7001,
    reservedPorts: [6000, 6001],
    onKeysUnreadable: vi.fn(),
    onConfigError: vi.fn(),
    log: vi.fn(),
    ensureDir: async () => {},
    randomBytes: (n: number) => Buffer.alloc(n, 7),
    ...over,
  }
}

describe('prepareSefLocal', () => {
  it('no atk config: no sef, in-process behaviour', async () => {
    const d = deps({ readAtk: async () => null })
    expect(await prepareSefLocal(paths, d)).toBeNull()
  })

  it('invalid atk config: attempted-but-dead on an unreachable port with a session-only token, no secrets read', async () => {
    const loadSecrets = vi.fn(async () => ({ ok: true as const, masterKey: 'mk', token: 'tok', created: false }))
    const getFreePort = vi.fn(async () => 7001)
    const d = deps({
      readAtk: async () => {
        throw new Error('ATK config baseUrl must be an https URL')
      },
      loadSecrets,
      getFreePort,
    })
    const plan = await prepareSefLocal(paths, d)
    expect(plan).toMatchObject({ port: 1, url: 'http://127.0.0.1:1', env: null, dead: 'config' })
    expect(plan?.token).toMatch(/^sef_[0-9a-f]{32}_[A-Za-z0-9_-]{43}$/)
    expect(plan?.token).not.toBe('tok')
    expect(loadSecrets).not.toHaveBeenCalled()
    expect(getFreePort).not.toHaveBeenCalled()
    expect(d.onConfigError).toHaveBeenCalledWith('ATK config baseUrl must be an https URL')
  })

  it.each([
    ['sef.db', `${paths.sefDir}/sef.db`],
    ['sef-secrets.json', paths.sefSecretsFile],
  ])('no atk config but an existing %s: fiscal intent, dead config plan and notice', async (_name, existing) => {
    const loadSecrets = vi.fn(async () => ({ ok: true as const, masterKey: 'mk', token: 'tok', created: false }))
    const d = deps({
      readAtk: async () => null,
      loadSecrets,
      pathExists: async (p) => p.replace(/\\/g, '/') === existing.replace(/\\/g, '/'),
    })
    const plan = await prepareSefLocal(paths, d)
    expect(plan).toMatchObject({ port: 1, url: 'http://127.0.0.1:1', env: null, dead: 'config' })
    expect(plan?.token).not.toBe('tok')
    expect(loadSecrets).not.toHaveBeenCalled()
    expect(d.onConfigError).toHaveBeenCalledTimes(1)
    expect((d.onConfigError as ReturnType<typeof vi.fn>).mock.calls[0]?.[0]).toContain('atk.json is missing')
  })

  it('encryption unavailable with atk.json: dead plan with an in-memory token and no secrets file', async () => {
    const loadSecrets = vi.fn(async () => ({ ok: false as const, reason: 'encryption-unavailable' as const }))
    const plan = await prepareSefLocal(paths, deps({ loadSecrets }))
    expect(plan?.env).toBeNull()
    expect(plan?.dead).toBe('encryption')
    expect(plan?.token).toMatch(/^sef_[0-9a-f]{32}_[A-Za-z0-9_-]{43}$/)
    expect(plan?.token).not.toBe('tok')
  })

  it.each(['loadSecrets', 'ensureDir', 'getFreePort'] as const)('%s throwing: dead plan, never throws', async (which) => {
    const d = deps({
      [which]: async () => {
        throw new Error('EACCES')
      },
    })
    const plan = await prepareSefLocal(paths, d)
    expect(plan?.env).toBeNull()
    expect(plan?.dead).toBe('unhealthy')
    expect(plan?.url).toBe('http://127.0.0.1:1')
    expect(plan?.token).toMatch(/^sef_[0-9a-f]{32}_[A-Za-z0-9_-]{43}$/)
    expect(plan?.token).not.toBe('tok')
  })

  it('enabled: free port in env, api sef url and token', async () => {
    const d = deps()
    const plan = await prepareSefLocal(paths, d)
    expect(plan?.url).toBe('http://127.0.0.1:7001')
    expect(plan?.token).toBe('tok')
    expect(plan?.port).toBe(7001)
    expect(plan?.env?.ASPNETCORE_URLS).toBe('http://127.0.0.1:7001')
    expect(plan?.env?.SEF_LOCAL_DATA).toBe(paths.sefDir)
    expect(plan?.env?.SEF_KEY).toBe('mk')
    expect(plan?.env?.ASPNETCORE_ENVIRONMENT).toBe('Staging')
    expect(d.onKeysUnreadable).not.toHaveBeenCalled()
  })

  it('skips ports other children use', async () => {
    const ports = [6000, 6001, 7002]
    const d = deps({ getFreePort: async () => ports.shift()! })
    expect((await prepareSefLocal(paths, d))?.port).toBe(7002)
  })

  it('secrets regenerated while a sef.db exists: keys-unreadable notice, still starts', async () => {
    const d = deps({
      loadSecrets: async () => ({ ok: true, masterKey: 'mk', token: 'tok', created: true }),
      pathExists: async (p) => p.endsWith('sef.db'),
    })
    const plan = await prepareSefLocal(paths, d)
    expect(plan).not.toBeNull()
    expect(d.onKeysUnreadable).toHaveBeenCalledTimes(1)
  })

  it('secrets created on a fresh install: no notice', async () => {
    const d = deps({ loadSecrets: async () => ({ ok: true, masterKey: 'mk', token: 'tok', created: true }) })
    await prepareSefLocal(paths, d)
    expect(d.onKeysUnreadable).not.toHaveBeenCalled()
  })

  it('never logs the token or master key', async () => {
    const d = deps()
    await prepareSefLocal(paths, d)
    expect(JSON.stringify((d.log as ReturnType<typeof vi.fn>).mock.calls)).not.toMatch(/tok|mk/)
  })
})

describe('sefPortForRestart', () => {
  it('keeps the port while it is free', async () => {
    const getFreePort = vi.fn(async () => 7100)
    expect(await sefPortForRestart(7001, { isPortFree: async () => true, getFreePort, reservedPorts: [6000] })).toBe(7001)
    expect(getFreePort).not.toHaveBeenCalled()
  })

  it('port taken: a fresh port that is neither reserved nor the old one', async () => {
    const offered = [6000, 7001, 7200]
    const port = await sefPortForRestart(7001, {
      isPortFree: async () => false,
      getFreePort: async () => offered.shift()!,
      reservedPorts: [6000],
    })
    expect(port).toBe(7200)
  })
})
