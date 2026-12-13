import { describe, expect, it } from 'vitest'
import { ApiProcess, buildApiEnv } from './api'
import { buildSefLocalEnv } from './sefLocal'
import { buildChildEnv } from './spawn'
import { ChildExitError } from './types'
import type { ChildLike } from './types'

function make(fetchImpl: (url: string) => Promise<{ status: number }>, now: () => number) {
  const calls: { cmd: string; args: string[]; env?: Record<string, string> }[] = []
  const api = new ApiProcess({
    exePath: 'C:\\Program Files\\Pako\\api\\Pako.Api.exe',
    port: 6001,
    env: { Desktop__Enabled: 'true' },
    spawn: (cmd, args, o) => {
      calls.push({ cmd, args, env: o?.env })
      const c: ChildLike = { pid: 1, on() {}, kill() {} }
      return c
    },
    fetch: fetchImpl,
    now,
    sleep: async () => {},
  })
  return { api, calls }
}

describe('api', () => {
  it('Api_WaitHealthy_PollsUntil200', async () => {
    let n = 0
    const urls: string[] = []
    const { api } = make(
      async (u) => {
        urls.push(u)
        return { status: ++n < 3 ? 503 : 200 }
      },
      () => 0,
    )
    await api.start()
    await api.waitHealthy(1000)
    expect(n).toBe(3)
    expect(urls[0]).toBe('http://127.0.0.1:6001/healthz')
  })

  it('Api_WaitHealthy_TimesOut', async () => {
    let t = 0
    const { api } = make(
      async () => {
        throw new Error('refused')
      },
      () => (t += 400),
    )
    await api.start()
    await expect(api.waitHealthy(1000)).rejects.toThrow(/healthy/i)
  })

  it('Api_Start_SpawnsExeWithEmptyArgsAndEnv', async () => {
    const { api, calls } = make(async () => ({ status: 200 }), () => 0)
    await api.start()
    expect(calls[0]!.cmd).toBe('C:\\Program Files\\Pako\\api\\Pako.Api.exe')
    expect(calls[0]!.args).toEqual([])
    expect(calls[0]!.env?.Desktop__Enabled).toBe('true')
  })

  it('Api_Start_RunsFromTheExeFolder_SoWwwrootIsFound', async () => {
    const calls: { cwd?: string }[] = []
    const api = new ApiProcess({
      exePath: '/opt/PAKO/resources/api/Pako.Api',
      port: 6001,
      env: {},
      spawn: (_cmd, _args, o) => {
        calls.push({ cwd: o?.cwd })
        return { pid: 1, on() {}, kill() {} }
      },
    })
    await api.start()
    expect(calls[0]!.cwd).toBe('/opt/PAKO/resources/api')
  })

  it('Api_Env_PassesTheDataDirectory', () => {
    const env = buildApiEnv({
      port: 6001,
      pgPort: 6002,
      pgPassword: 'pw',
      jwtKey: 'k',
      launchSecret: 's',
      dataDir: 'C:\\Users\\Çelik Ëndrra\\AppData\\Roaming\\PAKO',
    })
    expect(env.Desktop__DataDirectory).toBe('C:\\Users\\Çelik Ëndrra\\AppData\\Roaming\\PAKO')
    expect(env.Desktop__Enabled).toBe('true')
    expect(env.ASPNETCORE_ENVIRONMENT).toBe('Production')
  })

  it('Api_Env_PointsInvitationAndResetLinksAtTheWindowOrigin', () => {
    const env = buildApiEnv({ port: 6001, pgPort: 6002, pgPassword: 'pw', jwtKey: 'k', launchSecret: 's', dataDir: '/d' })
    expect(env.Email__AppBaseUrl).toBe('http://127.0.0.1:6001')
    expect(env.Email__AppBaseUrl).toBe(env.ASPNETCORE_URLS)
  })

  it('Api_WaitHealthy_RejectsWithTheExitCode_WhenTheChildExits', async () => {
    const api = new ApiProcess({
      exePath: '/opt/api/Pako.Api',
      port: 6001,
      env: {},
      spawn: (): ChildLike => ({
        pid: 1,
        on(event, cb) {
          if (event === 'exit') queueMicrotask(() => (cb as (code: number | null) => void)(78))
        },
        kill() {},
      }),
      fetch: async () => {
        throw new Error('refused')
      },
      now: () => 0,
      sleep: () => new Promise((r) => setTimeout(r, 1)),
    })
    await api.start()
    const err = await api.waitHealthy(5000).catch((e) => e)
    expect(err).toBeInstanceOf(ChildExitError)
    expect(err).toMatchObject({ code: 78, message: 'API exited with code 78 before it became healthy' })
  })

  it('Api_WaitHealthy_RejectsPromptly_WhenTheChildExits', async () => {
    let exit: ((code: number | null) => void) | undefined
    let fetches = 0
    const api = new ApiProcess({
      exePath: '/opt/api/Pako.Api',
      port: 6001,
      env: {},
      spawn: (): ChildLike => ({
        pid: 1,
        on(event, cb) {
          if (event === 'exit') exit = cb as (code: number | null) => void
        },
        kill() {},
      }),
      fetch: async () => {
        fetches++
        throw new Error('refused')
      },
      now: () => 0,
      sleep: () => new Promise((r) => setTimeout(r, 1)),
    })
    await api.start()
    exit!(3)
    await expect(api.waitHealthy(60000)).rejects.toThrow(/exited with code 3/)
    expect(fetches).toBeLessThanOrEqual(1)
  })

  it('Api_WaitHealthy_KillsTheChild_OnTimeout', async () => {
    const kills: (string | undefined)[] = []
    let t = 0
    const api = new ApiProcess({
      exePath: '/opt/api/Pako.Api',
      port: 6001,
      env: {},
      spawn: () => ({ pid: 1, on() {}, kill: (signal?: string) => void kills.push(signal) }),
      fetch: async () => ({ status: 503 }),
      now: () => (t += 400),
      sleep: async () => {},
    })
    await api.start()
    await expect(api.waitHealthy(1000)).rejects.toThrow(/healthy/i)
    expect(kills).toHaveLength(1)
  })
})

describe('apiEnv', () => {
  const base = { port: 6001, pgPort: 6002, pgPassword: 'pw', jwtKey: 'k', launchSecret: 's', dataDir: '/d' }

  it('apiEnv: sef given -> Local mode vars; absent -> no Sef vars', () => {
    const token = `sef_${'a'.repeat(32)}_${'B'.repeat(43)}`
    const withSef = buildApiEnv({ ...base, sef: { url: 'http://127.0.0.1:6100', token } })
    expect(withSef.Sef__Mode).toBe('Local')
    expect(withSef.Sef__BaseUrl).toBe('http://127.0.0.1:6100')
    expect(withSef.Sef__LocalToken).toBe(token)
    expect(withSef.Desktop__Enabled).toBe('true')
    expect(withSef.ATK_APPLICATION_ID).toBeUndefined()
    const without = buildApiEnv(base)
    expect(Object.keys(without).filter((k) => k.startsWith('Sef__'))).toEqual([])
  })

  it('apiEnv: sef with an ATK application id hands it to the API as ATK_APPLICATION_ID', () => {
    const token = `sef_${'a'.repeat(32)}_${'B'.repeat(43)}`
    const env = buildApiEnv({ ...base, sef: { url: 'http://127.0.0.1:6100', token, atkApplicationId: '4242' } })
    expect(env.ATK_APPLICATION_ID).toBe('4242')
  })

  it('apiEnv: paired adds Sync vars', () => {
    const base = { port: 6001, pgPort: 6002, pgPassword: 'pw', jwtKey: 'k', launchSecret: 's', dataDir: '/d' }
    const token = `pkh_${'e'.repeat(32)}_${'F'.repeat(43)}`
    const sync = {
      homeId: '5e7f0000-0000-4000-8000-000000000001',
      cloudUrl: 'https://app.pako.example/',
      cloudCompanyId: '66660000-0000-4000-8000-000000000001',
      localCompanyId: '77770000-0000-4000-8000-000000000001',
      pairedAt: '2026-12-09T10:00:00.000Z',
      token,
    }
    const env = buildApiEnv({ ...base, sync })
    expect(env.Sync__CloudUrl).toBe('https://app.pako.example/')
    expect(env.Sync__HomeId).toBe(sync.homeId)
    expect(env.Sync__HomeToken).toBe(token)
    expect(env.Sync__LocalCompanyId).toBe(sync.localCompanyId)
    expect(env.Sync__CloudCompanyId).toBe(sync.cloudCompanyId)
    expect(env.Sync__PairedAt).toBe(sync.pairedAt)
    expect(Object.keys(buildApiEnv(base)).filter((k) => k.startsWith('Sync__'))).toEqual([])

    const sefEnv = buildSefLocalEnv({
      port: 6100,
      dataDir: '/d/sef',
      token: 'sef-token',
      masterKey: 'mk',
      atk: { applicationId: '1', baseUrl: 'https://fiskalizimi.atk-ks.org' },
    })
    const sefChild = buildChildEnv({ ...env, PATH: '/bin' }, { inheritEnv: false, env: sefEnv })
    expect(Object.keys(sefChild).filter((k) => k.toLowerCase().startsWith('sync__'))).toEqual([])
    expect(Object.values(sefChild)).not.toContain(token)
  })
})
