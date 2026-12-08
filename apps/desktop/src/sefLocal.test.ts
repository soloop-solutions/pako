import { describe, expect, it } from 'vitest'
import { buildApiEnv } from './api'
import { buildSefLocalEnv, checkSefPristine, isAtkTestHost, markSefRestored, SefCliError, SefLocalProcess, snapshotSef } from './sefLocal'
import { buildChildEnv } from './spawn'
import { ChildExitError } from './types'
import type { ChildLike } from './types'

const token = `sef_${'a'.repeat(32)}_${'B'.repeat(43)}`
const masterKey = Buffer.alloc(32, 7).toString('base64')
const atk = { applicationId: '12345', baseUrl: 'https://fiskalizimi.atk-ks.org' }

describe('sefEnv', () => {
  it('sefEnv: loopback url, test host -> Staging, real host -> Production', () => {
    const real = buildSefLocalEnv({ port: 6100, dataDir: '/d/sef', token, masterKey, atk })
    expect(real.ASPNETCORE_URLS).toBe('http://127.0.0.1:6100')
    expect(real.ASPNETCORE_ENVIRONMENT).toBe('Production')
    expect(real.SEF_LOCAL_DATA).toBe('/d/sef')
    expect(real.SEF_ATK_APPLICATION_ID).toBe('12345')
    expect(real.SEF_ATK_BASE_URL).toBe('https://fiskalizimi.atk-ks.org')
    expect('SEF_ATK_CA_ROOT_PEM' in real).toBe(false)
    const test = buildSefLocalEnv({
      port: 6100,
      dataDir: '/d/sef',
      token,
      masterKey,
      atk: { applicationId: '7', baseUrl: 'https://fiskalizimi-test.atk-ks.org/api', caRootPem: '-----BEGIN CERTIFICATE-----\nX' },
    })
    expect(test.ASPNETCORE_ENVIRONMENT).toBe('Staging')
    expect(test.SEF_ATK_CA_ROOT_PEM).toBe('-----BEGIN CERTIFICATE-----\nX')
  })

  it.each([
    'https://FISKALIZIMI-TEST.ATK-KS.ORG/api',
    'https://user:pass@fiskalizimi-test.atk-ks.org/api',
    'https://fiskalizimi-test.atk-ks.org:8443/api',
    'https://fiskalizimi-test.atk-ks.org./api',
    'https://fiskalizimi-test.atk-ks.org../api',
  ])('sefEnv: test host spelled %s -> Staging', (baseUrl) => {
    expect(isAtkTestHost(baseUrl)).toBe(true)
    expect(buildSefLocalEnv({ port: 6100, dataDir: '/d/sef', token, masterKey, atk: { applicationId: '7', baseUrl } }).ASPNETCORE_ENVIRONMENT).toBe('Staging')
  })

  it.each(['https://fiskalizimi.atk-ks.org', 'https://fiskalizimi-test.atk-ks.org.evil.example', 'https://xfiskalizimi-test.atk-ks.org'])(
    'sefEnv: %s is not the test host',
    (baseUrl) => {
      expect(isAtkTestHost(baseUrl)).toBe(false)
    },
  )

  it('sefEnv: key and token only in the sef child env, never in buildApiEnv\'s master key', () => {
    const sefEnv = buildSefLocalEnv({ port: 6100, dataDir: '/d/sef', token, masterKey, atk })
    expect(sefEnv.SEF_KEY).toBe(masterKey)
    expect(sefEnv.SEF_LOCAL_TOKEN).toBe(token)
    expect(Object.keys(sefEnv).sort()).toEqual(
      ['ASPNETCORE_ENVIRONMENT', 'ASPNETCORE_URLS', 'SEF_ATK_APPLICATION_ID', 'SEF_ATK_BASE_URL', 'SEF_KEY', 'SEF_LOCAL_DATA', 'SEF_LOCAL_TOKEN'],
    )
    const apiEnv = buildApiEnv({
      port: 6001,
      pgPort: 6002,
      pgPassword: 'pw',
      jwtKey: 'jwt',
      launchSecret: 's',
      dataDir: '/d',
      sef: { url: 'http://127.0.0.1:6100', token },
    })
    expect(Object.values(apiEnv)).not.toContain(masterKey)
    expect(Object.keys(apiEnv)).not.toContain('SEF_KEY')
  })
})

describe('SefLocalProcess', () => {
  it('move: the next spawn listens on the new port and health checks follow it', async () => {
    const envs: (Record<string, string> | undefined)[] = []
    const urls: string[] = []
    const sef = new SefLocalProcess({
      exePath: '/r/sef/Sef.Local',
      port: 6100,
      env: { SEF_LOCAL_TOKEN: token, ASPNETCORE_URLS: 'http://127.0.0.1:6100' },
      spawn: (_cmd, _args, o) => {
        envs.push(o?.env)
        return { pid: 1, on() {}, kill() {} }
      },
      fetch: async (u) => {
        urls.push(u)
        return { status: 200 }
      },
      now: () => 0,
      sleep: async () => {},
    })
    sef.move(6200)
    await sef.start()
    await sef.waitHealthy(1000)
    expect(envs[0]).toEqual({ SEF_LOCAL_TOKEN: token, ASPNETCORE_URLS: 'http://127.0.0.1:6200' })
    expect(urls).toEqual(['http://127.0.0.1:6200/healthz'])
    expect(sef.url).toBe('http://127.0.0.1:6200')
  })

  it('SefLocalProcess: health wait, exit 75 is a ChildExitError', async () => {
    const calls: { cmd: string; args: string[]; env?: Record<string, string> }[] = []
    let n = 0
    const urls: string[] = []
    const ok = new SefLocalProcess({
      exePath: '/r/sef/Sef.Local',
      port: 6100,
      env: { SEF_LOCAL_TOKEN: token },
      spawn: (cmd, args, o) => {
        calls.push({ cmd, args, env: o?.env })
        return { pid: 1, on() {}, kill() {} }
      },
      fetch: async (u) => {
        urls.push(u)
        return { status: ++n < 3 ? 503 : 200 }
      },
      now: () => 0,
      sleep: async () => {},
    })
    await ok.start()
    await ok.waitHealthy(1000)
    expect(urls[0]).toBe('http://127.0.0.1:6100/healthz')
    expect(ok.url).toBe('http://127.0.0.1:6100')
    expect(calls[0]!.args).toEqual([])
    expect(calls[0]!.env?.SEF_LOCAL_TOKEN).toBe(token)

    const locked = new SefLocalProcess({
      exePath: '/r/sef/Sef.Local',
      port: 6100,
      env: {},
      spawn: (): ChildLike => ({
        pid: 1,
        on(event, cb) {
          if (event === 'exit') queueMicrotask(() => (cb as (code: number | null) => void)(75))
        },
        kill() {},
      }),
      fetch: async () => {
        throw new Error('refused')
      },
      now: () => 0,
      sleep: () => new Promise((r) => setTimeout(r, 1)),
    })
    await locked.start()
    const err = await locked.waitHealthy(5000).catch((e) => e)
    expect(err).toBeInstanceOf(ChildExitError)
    expect(err).toMatchObject({ code: 75 })
  })
})

describe('sefChildEnv', () => {
  const parent = {
    PATH: '/bin',
    SystemRoot: 'C:\\Windows',
    HTTP_PORTS: '80',
    HTTPS_PORTS: '443',
    ASPNETCORE_HTTP_PORTS: '80',
    ASPNETCORE_HTTPS_PORTS: '443',
    DOTNET_HTTP_PORTS: '80',
    DOTNET_HTTPS_PORTS: '443',
    Kestrel__Endpoints__Http__Url: 'http://0.0.0.0:80',
    URLS: 'http://0.0.0.0:80',
    ASPNETCORE_URLS: 'http://0.0.0.0:80',
    SEF_KEY_OLD: 'k',
    Sef__AllowDevKey: 'true',
    Jwt__Key: 'secret',
  }

  it('sefChildEnv: refused variables never reach the sef child, allowlisted do', () => {
    const env = buildChildEnv(parent, { env: { SEF_KEY: 'k' }, inheritEnv: false })
    expect(Object.keys(env).sort()).toEqual(['PATH', 'SEF_KEY', 'SystemRoot'])
  })

  it('sefChildEnv: default spawn still inherits the parent env', () => {
    const env = buildChildEnv(parent, { env: { A: '1' } })
    expect(env.Jwt__Key).toBe('secret')
    expect(env.A).toBe('1')
  })

  it('sefChildEnv: SefLocalProcess asks for an isolated env, ApiProcess does not', async () => {
    const seen: (boolean | undefined)[] = []
    const mk = (): ChildLike => ({ pid: 1, on() {}, kill() {} })
    const sef = new SefLocalProcess({ exePath: '/r/Sef.Local', port: 1, env: {}, spawn: (_c, _a, o) => (seen.push(o?.inheritEnv), mk()) })
    await sef.start()
    const { ApiProcess } = await import('./api')
    const api = new ApiProcess({ exePath: '/r/Pako.Api', port: 1, env: {}, spawn: (_c, _a, o) => (seen.push(o?.inheritEnv), mk()) })
    await api.start()
    expect(seen).toEqual([false, undefined])
  })
})

describe('sef cli wrappers', () => {
  function cliSpawn(code: number | null, stderr = '', error?: Error) {
    const calls: { cmd: string; args: string[]; env?: Record<string, string>; cwd?: string; inheritEnv?: boolean }[] = []
    const spawn = (cmd: string, args: string[], o?: { env?: Record<string, string>; cwd?: string; inheritEnv?: boolean }): ChildLike => {
      calls.push({ cmd, args, env: o?.env, cwd: o?.cwd, inheritEnv: o?.inheritEnv })
      const dataCbs: ((chunk: Buffer) => void)[] = []
      return {
        pid: 1,
        stderr: { on: (_e: 'data', cb: (chunk: Buffer) => void) => void dataCbs.push(cb) },
        on(event: 'exit' | 'error', cb: ((code: number | null) => void) | ((err: Error) => void)) {
          if (event === 'exit' && !error)
            queueMicrotask(() => {
              for (const d of dataCbs) d(Buffer.from(stderr))
              ;(cb as (code: number | null) => void)(code)
            })
          if (event === 'error' && error) queueMicrotask(() => (cb as (err: Error) => void)(error))
        },
        kill() {},
      }
    }
    return { calls, spawn }
  }

  const exe = '/Program Files/PAKO/resources/sef/Sef.Local'
  const dataDir = '/Users/A B/AppData/PAKO/sef'

  it('snapshotSef: args as an array, paths with spaces intact, isolated env with no key or token', async () => {
    const { calls, spawn } = cliSpawn(0)
    await snapshotSef({ exe, dataDir, to: '/Backups/My Folder/.pako-tmp-1.sef.db', spawn })
    expect(calls).toEqual([
      {
        cmd: exe,
        args: ['snapshot', '--data', dataDir, '--to', '/Backups/My Folder/.pako-tmp-1.sef.db'],
        env: {},
        cwd: '/Program Files/PAKO/resources/sef',
        inheritEnv: false,
      },
    ])
  })

  it('markSefRestored: runs mark-restored against the given data dir', async () => {
    const { calls, spawn } = cliSpawn(0)
    await markSefRestored({ exe, dataDir, spawn })
    expect(calls[0]!.args).toEqual(['mark-restored', '--data', dataDir])
    expect(calls[0]!.env).toEqual({})
  })

  it.each([
    [75, 'running'],
    [78, 'newer-schema'],
    [64, 'usage'],
    [1, 'failed'],
  ] as const)('exit %i maps to SefCliError %s with the stderr text', async (code, reason) => {
    const { spawn } = cliSpawn(code, 'Another Sef.Local instance holds sef.lock\n')
    const err = await markSefRestored({ exe, dataDir, spawn }).catch((e) => e)
    expect(err).toBeInstanceOf(SefCliError)
    expect(err).toMatchObject({ code, reason })
    expect((err as Error).message).toContain('Another Sef.Local instance holds sef.lock')
  })

  it('checkSefPristine: 0 is pristine, 1 with no stderr is not, anything else throws', async () => {
    const run = (code: number, stderr = '') => {
      const { calls, spawn } = cliSpawn(code, stderr)
      return { calls, result: checkSefPristine({ exe, dataDir, spawn }) }
    }
    const pristine = run(0)
    expect(await pristine.result).toBe(true)
    expect(pristine.calls[0]!.args).toEqual(['is-pristine', '--data', dataDir])
    expect(await run(1).result).toBe(false)
    await expect(run(1, 'is-pristine failed: disk I/O error').result).rejects.toThrow(/disk I\/O error/)
    await expect(run(78, 'newer schema').result).rejects.toMatchObject({ code: 78, reason: 'newer-schema' })
    await expect(run(75).result).rejects.toBeInstanceOf(SefCliError)
  })

  it('checkSefPristine --exclusive: passes the flag, 75 is a running error', async () => {
    const { calls, spawn } = cliSpawn(75, 'Another Sef.Local instance holds sef.lock')
    const err = await checkSefPristine({ exe, dataDir, spawn, exclusive: true }).catch((e) => e)
    expect(calls[0]!.args).toEqual(['is-pristine', '--data', dataDir, '--exclusive'])
    expect(err).toMatchObject({ code: 75, reason: 'running' })
  })

  it('a spawn error rejects', async () => {
    const { spawn } = cliSpawn(null, '', new Error('spawn ENOENT'))
    await expect(snapshotSef({ exe, dataDir, to: '/t/x.db', spawn })).rejects.toThrow('spawn ENOENT')
  })
})
