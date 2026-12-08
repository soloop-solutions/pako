import { describe, expect, it } from 'vitest'
import { ApiProcess } from './api'
import { ChildExitError } from './types'
import { NEWER_SCHEMA_EXIT_CODE, StartError, Supervisor, type HealthyChild, type ManagedChild, type SefDownEvent } from './supervisor'
import type { ChildLike } from './types'
import { decideAfterStartFailure } from './upgrade'

type FakeChild = ManagedChild & { crash(code: number): void; starts: number }

function fakeChild(name: string, log: string[]): FakeChild {
  let exitCb: ((code: number | null) => void) | undefined
  const child: FakeChild = {
    starts: 0,
    async start() {
      child.starts++
      log.push(`start:${name}`)
    },
    async stop() {
      log.push(`stop:${name}`)
    },
    onExit(cb) {
      exitCb = cb
    },
    crash(code) {
      exitCb?.(code)
    },
  }
  return child
}

function apiChild(log: string[]) {
  return Object.assign(fakeChild('api', log), {
    url: 'http://127.0.0.1:6000',
    async waitHealthy(_timeoutMs: number) {
      log.push('healthy:api')
    },
  })
}

const tick = () => new Promise((r) => setTimeout(r, 0))

describe('supervisor', () => {
  it('Supervisor_StartsPostgresBeforeApi', async () => {
    const log: string[] = []
    const s = new Supervisor({ pg: fakeChild('pg', log), api: apiChild(log) })
    const r = await s.startAll()
    expect(log).toEqual(['start:pg', 'start:api', 'healthy:api'])
    expect(r.apiUrl).toBe('http://127.0.0.1:6000')
  })

  it('Supervisor_StopsPostgresEvenWhenApiStopThrows', async () => {
    const log: string[] = []
    const api = apiChild(log)
    api.stop = async () => {
      throw new Error('api stop failed')
    }
    const s = new Supervisor({ pg: fakeChild('pg', log), api })
    await s.startAll()
    log.length = 0
    await expect(s.stopAll()).rejects.toThrow('api stop failed')
    expect(log).toEqual(['stop:pg'])
  })

  it('Supervisor_StopsApiBeforePostgres', async () => {
    const log: string[] = []
    const s = new Supervisor({ pg: fakeChild('pg', log), api: apiChild(log) })
    await s.startAll()
    log.length = 0
    await s.stopAll()
    expect(log).toEqual(['stop:api', 'stop:pg'])
  })

  it('Supervisor_RestartsCrashedChildOnce_ThenReports', async () => {
    const log: string[] = []
    const api = apiChild(log)
    const s = new Supervisor({ pg: fakeChild('pg', log), api })
    const events: { name: string; code: number | null }[] = []
    s.on('child-exited', (e) => events.push(e))
    await s.startAll()

    api.crash(1)
    await tick()
    expect(api.starts).toBe(2)
    expect(events).toEqual([])

    api.crash(137)
    await tick()
    expect(api.starts).toBe(2)
    expect(events).toEqual([{ name: 'api', code: 137 }])
  })

  it('Supervisor_DoesNotReportExitDuringStop', async () => {
    const log: string[] = []
    const api = apiChild(log)
    const pg = fakeChild('pg', log)
    const s = new Supervisor({ pg, api })
    const events: unknown[] = []
    s.on('child-exited', (e) => events.push(e))
    await s.startAll()
    await s.stopAll()
    api.crash(0)
    pg.crash(0)
    await tick()
    expect(events).toEqual([])
    expect(api.starts).toBe(1)
  })

  it('Supervisor_StartAll_TagsTheFailingStage', async () => {
    const log: string[] = []
    const pg = fakeChild('pg', log)
    pg.start = async () => {
      throw new Error('Postgres did not become ready in time')
    }
    await expect(new Supervisor({ pg, api: apiChild(log) }).startAll()).rejects.toMatchObject({ stage: 'pg' })

    const api = apiChild(log)
    api.start = async () => {
      throw new Error('spawn ENOENT')
    }
    await expect(new Supervisor({ pg: fakeChild('pg', log), api }).startAll()).rejects.toMatchObject({ stage: 'api-start' })

    const sick = apiChild(log)
    sick.waitHealthy = async () => {
      throw new Error('API did not become healthy in time')
    }
    const err = await new Supervisor({ pg: fakeChild('pg', log), api: sick }).startAll().catch((e) => e)
    expect(err).toBeInstanceOf(StartError)
    expect(err).toMatchObject({ stage: 'api-health', message: 'API did not become healthy in time' })
  })

  it('Supervisor_StopApi_ForMaintenance_DoesNotRestartOrReport', async () => {
    const log: string[] = []
    const api = apiChild(log)
    const s = new Supervisor({ pg: fakeChild('pg', log), api })
    const events: unknown[] = []
    s.on('child-exited', (e) => events.push(e))
    await s.startAll()
    log.length = 0

    await s.stopApi()
    api.crash(0)
    await tick()
    expect(log).toEqual(['stop:api'])
    expect(events).toEqual([])

    await s.startApi()
    expect(log).toEqual(['stop:api', 'start:api', 'healthy:api'])
    api.crash(1)
    await tick()
    expect(api.starts).toBe(3)
  })

  it('Supervisor_ApiExitsDuringStartAll_RejectsApiHealth_WithoutRestartOrEvent', async () => {
    const log: string[] = []
    let spawns = 0
    const api = new ApiProcess({
      exePath: '/opt/api/Pako.Api',
      port: 6001,
      env: {},
      spawn: (): ChildLike => {
        spawns++
        return {
          pid: 1,
          on(event, cb) {
            if (event === 'exit') queueMicrotask(() => (cb as (code: number | null) => void)(1))
          },
          kill() {},
        }
      },
      fetch: async () => {
        throw new Error('refused')
      },
      now: () => 0,
      sleep: () => new Promise((r) => setTimeout(r, 1)),
    })
    const s = new Supervisor({ pg: fakeChild('pg', log), api })
    const events: unknown[] = []
    s.on('child-exited', (e) => events.push(e))

    const err = await s.startAll().catch((e) => e)
    await tick()

    expect(err).toBeInstanceOf(StartError)
    expect(err).toMatchObject({ stage: 'api-health' })
    expect(spawns).toBe(1)
    expect(events).toEqual([])
    const backup = { file: '/b/pre.pako-backup', createdAt: '', appVersion: '1', schemaVersion: '1', sizeBytes: 1 }
    expect(decideAfterStartFailure({ upgraded: true, safetyBackup: backup }, err)).toEqual({
      action: 'offer-restore',
      backup,
    })
  })

  it('Supervisor_ApiExitsWithTheNewerSchemaCode_RejectsApiNewerSchema', async () => {
    const log: string[] = []
    const api = new ApiProcess({
      exePath: '/opt/api/Pako.Api',
      port: 6001,
      env: {},
      spawn: (): ChildLike => ({
        pid: 1,
        on(event, cb) {
          if (event === 'exit') queueMicrotask(() => (cb as (code: number | null) => void)(NEWER_SCHEMA_EXIT_CODE))
        },
        kill() {},
      }),
      fetch: async () => {
        throw new Error('refused')
      },
      now: () => 0,
      sleep: () => new Promise((r) => setTimeout(r, 1)),
    })
    const s = new Supervisor({ pg: fakeChild('pg', log), api })
    const events: unknown[] = []
    s.on('child-exited', (e) => events.push(e))

    const err = await s.startAll().catch((e) => e)
    await tick()

    expect(NEWER_SCHEMA_EXIT_CODE).toBe(78)
    expect(err).toBeInstanceOf(StartError)
    expect(err).toMatchObject({ stage: 'api-newer-schema' })
    expect(events).toEqual([])
    const backup = { file: '/b/pre.pako-backup', createdAt: '', appVersion: '1', schemaVersion: '1', sizeBytes: 1 }
    expect(decideAfterStartFailure({ upgraded: true, safetyBackup: backup }, err)).toEqual({ action: 'newer-schema' })
  })

  it('Supervisor_PgExitsDuringStartAll_IsNotRestarted', async () => {
    const log: string[] = []
    const pg = fakeChild('pg', log)
    pg.start = async () => {
      pg.starts++
      pg.crash(1)
      throw new Error('Postgres exited with code 1 before it became ready')
    }
    const s = new Supervisor({ pg, api: apiChild(log) })
    const events: unknown[] = []
    s.on('child-exited', (e) => events.push(e))
    await expect(s.startAll()).rejects.toMatchObject({ stage: 'pg' })
    await tick()
    expect(pg.starts).toBe(1)
    expect(events).toEqual([])
  })
})

type FakeSef = HealthyChild & { crash(code: number): void; starts: number }

function sefChild(log: string[]): FakeSef {
  const base = fakeChild('sef', log)
  return Object.assign(base, {
    url: 'http://127.0.0.1:6100',
    async waitHealthy(_timeoutMs: number) {
      log.push('healthy:sef')
    },
  })
}

function sefHarness(opts?: { sef?: FakeSef; beforeSefRestart?: () => Promise<void> }) {
  const log: string[] = []
  const sef = opts?.sef ?? sefChild(log)
  const sleeps: number[] = []
  let clock = 0
  const s = new Supervisor({
    pg: fakeChild('pg', log),
    api: apiChild(log),
    sef,
    beforeSefRestart: opts?.beforeSefRestart,
    sleep: async (ms) => {
      sleeps.push(ms)
      clock += ms
    },
    now: () => clock,
  })
  const down: SefDownEvent[] = []
  const exited: unknown[] = []
  s.on('sef-down', (e) => down.push(e))
  s.on('child-exited', (e) => exited.push(e))
  return { log, sef, s, sleeps, down, exited, advance: (ms: number) => (clock += ms) }
}

describe('supervisor with sef', () => {
  it('startAll: sef started between pg and api', async () => {
    const { log, s } = sefHarness()
    await s.startAll()
    expect(log).toEqual(['start:pg', 'start:sef', 'healthy:sef', 'start:api', 'healthy:api'])
  })

  it('startAll: sef health failure emits sef-down, api still started', async () => {
    const log: string[] = []
    const sef = sefChild(log)
    sef.waitHealthy = async () => {
      throw new Error('SEF did not become healthy in time')
    }
    const h = sefHarness({ sef })
    const r = await h.s.startAll()
    expect(r.apiUrl).toBe('http://127.0.0.1:6000')
    expect(h.log).toContain('start:api')
    expect(h.down).toEqual([{ reason: 'unhealthy', message: 'SEF did not become healthy in time' }])
    expect(h.exited).toEqual([])
  })

  it('startAll: sef start throwing emits sef-down, api still started', async () => {
    const log: string[] = []
    const sef = sefChild(log)
    sef.start = async () => {
      throw new Error('spawn ENOENT')
    }
    const h = sefHarness({ sef })
    await h.s.startAll()
    expect(h.log).toContain('start:api')
    expect(h.down).toEqual([{ reason: 'unhealthy', message: 'spawn ENOENT' }])
  })

  it.each([
    [75, 'lock'],
    [78, 'newer-schema'],
    [64, 'config'],
  ])('startAll: sef exit code %i emits sef-down %s immediately', async (code, reason) => {
    const log: string[] = []
    const sef = sefChild(log)
    sef.waitHealthy = async () => {
      throw new ChildExitError(`SEF exited with code ${code} before it became healthy`, code)
    }
    const h = sefHarness({ sef })
    await h.s.startAll()
    expect(h.down.map((d) => d.reason)).toEqual([reason])
    expect(sef.starts).toBe(1)
  })

  it.each([
    [75, 'lock'],
    [78, 'newer-schema'],
    [64, 'config'],
  ])('sef exit %i while running: sef-down %s, no restart', async (code, reason) => {
    const h = sefHarness()
    await h.s.startAll()
    h.sef.crash(code)
    await tick()
    expect(h.down.map((d) => d.reason)).toEqual([reason])
    expect(h.sef.starts).toBe(1)
    expect(h.sleeps).toEqual([])
  })

  it('sef exit: restarts with 2/4/8/16/32 s, then sef-down', async () => {
    const h = sefHarness()
    await h.s.startAll()
    for (let i = 0; i < 5; i++) {
      h.sef.crash(1)
      await tick()
      expect(h.sef.starts).toBe(i + 2)
      expect(h.down).toEqual([])
    }
    expect(h.sleeps).toEqual([2000, 4000, 8000, 16000, 32000])
    h.sef.crash(1)
    await tick()
    expect(h.sef.starts).toBe(6)
    expect(h.down).toHaveLength(1)
    expect(h.down[0]?.reason).toBe('crashed')
    expect(h.exited).toEqual([])
  })

  it('sef exit: port taken by another program, the next attempt moves to a fresh port', async () => {
    const log: string[] = []
    const sef = sefChild(log)
    const taken = new Set([6100])
    let port = 6100
    const ports: number[] = []
    sef.start = async () => {
      sef.starts++
      ports.push(port)
    }
    sef.waitHealthy = async () => {
      if (taken.has(port)) throw new ChildExitError(`SEF exited with code 1 before it became healthy`, 1)
    }
    const h = sefHarness({
      sef,
      beforeSefRestart: async () => {
        if (taken.has(port)) port = 6200
      },
    })
    taken.clear()
    await h.s.startAll()
    taken.add(6100)
    h.sef.crash(1)
    await tick()
    await tick()
    expect(ports).toEqual([6100, 6200])
    expect(h.down).toEqual([])
  })

  it('sef exit: a failing restart hook counts as a failed attempt', async () => {
    let hooks = 0
    const h = sefHarness({
      beforeSefRestart: async () => {
        hooks++
        throw new Error('no free port')
      },
    })
    await h.s.startAll()
    h.sef.crash(1)
    await tick()
    await tick()
    expect(hooks).toBe(5)
    expect(h.sef.starts).toBe(1)
    expect(h.down.map((d) => d.reason)).toEqual(['crashed'])
  })

  it('sef exit: counter resets after 10 min healthy', async () => {
    const h = sefHarness()
    await h.s.startAll()
    h.sef.crash(1)
    await tick()
    h.sef.crash(1)
    await tick()
    expect(h.sleeps).toEqual([2000, 4000])
    h.advance(10 * 60 * 1000)
    h.sef.crash(1)
    await tick()
    expect(h.sleeps).toEqual([2000, 4000, 2000])
    expect(h.down).toEqual([])
  })

  it('sef exit: restart that fails health counts as a failure and continues', async () => {
    const h = sefHarness()
    await h.s.startAll()
    let calls = 0
    h.sef.waitHealthy = async () => {
      calls++
      throw new Error('SEF did not become healthy in time')
    }
    h.sef.crash(1)
    await tick()
    await tick()
    expect(calls).toBe(5)
    expect(h.sleeps).toEqual([2000, 4000, 8000, 16000, 32000])
    expect(h.down.map((d) => d.reason)).toEqual(['crashed'])
  })

  it('stopAll: api, sef, pg', async () => {
    const h = sefHarness()
    await h.s.startAll()
    h.log.length = 0
    await h.s.stopAll()
    expect(h.log).toEqual(['stop:api', 'stop:sef', 'stop:pg'])
  })

  it('stopAll: stops pg even when sef stop throws', async () => {
    const h = sefHarness()
    h.sef.stop = async () => {
      throw new Error('sef stop failed')
    }
    await h.s.startAll()
    h.log.length = 0
    await expect(h.s.stopAll()).rejects.toThrow('sef stop failed')
    expect(h.log).toEqual(['stop:api', 'stop:pg'])
  })

  it('stopAll: sef exit during stop does not restart or report', async () => {
    const h = sefHarness()
    await h.s.startAll()
    await h.s.stopAll()
    h.sef.crash(0)
    await tick()
    expect(h.sef.starts).toBe(1)
    expect(h.down).toEqual([])
  })

  it('sef exit between sef healthy and api healthy is restarted', async () => {
    const h = sefHarness()
    h.s.on('child-exited', () => {})
    const api = (h.s as unknown as { deps: { api: HealthyChild } }).deps.api
    api.waitHealthy = async () => {
      h.sef.crash(1)
      await tick()
    }
    await h.s.startAll()
    expect(h.sef.starts).toBe(2)
    expect(h.sleeps).toEqual([2000])
  })

  it('stopAll during pending restart backoff: no restart after release', async () => {
    const log: string[] = []
    const sef = sefChild(log)
    let release: () => void = () => {}
    const s = new Supervisor({
      pg: fakeChild('pg', log),
      api: apiChild(log),
      sef,
      sleep: () => new Promise<void>((r) => (release = r)),
    })
    await s.startAll()
    sef.crash(1)
    await tick()
    await s.stopAll()
    release()
    await tick()
    expect(sef.starts).toBe(1)
  })

  it('stopAll: sef stop completes before pg stop starts', async () => {
    const log: string[] = []
    const sef = sefChild(log)
    sef.stop = async () => {
      log.push('stop:sef:begin')
      await new Promise((r) => setTimeout(r, 20))
      log.push('stop:sef:end')
    }
    const s = new Supervisor({ pg: fakeChild('pg', log), api: apiChild(log), sef })
    await s.startAll()
    log.length = 0
    await s.stopAll()
    expect(log).toEqual(['stop:api', 'stop:sef:begin', 'stop:sef:end', 'stop:pg'])
  })

  it('pauseSef: a deliberate stop is not a crash, no restart or sef-down; resumeSef starts it again', async () => {
    const h = sefHarness()
    await h.s.startAll()
    h.log.length = 0
    await h.s.pauseSef()
    h.sef.crash(0)
    await tick()
    h.sef.crash(1)
    await tick()
    expect(h.sleeps).toEqual([])
    expect(h.down).toEqual([])
    expect(h.sef.starts).toBe(1)
    await h.s.resumeSef()
    expect(h.log).toEqual(['stop:sef', 'start:sef', 'healthy:sef'])
    h.sef.crash(1)
    await tick()
    expect(h.sleeps).toEqual([2000])
    expect(h.sef.starts).toBe(3)
  })

  it('pauseSef during pending restart backoff: no restart after release', async () => {
    const log: string[] = []
    const sef = sefChild(log)
    let release: () => void = () => {}
    const s = new Supervisor({
      pg: fakeChild('pg', log),
      api: apiChild(log),
      sef,
      sleep: () => new Promise<void>((r) => (release = r)),
    })
    await s.startAll()
    sef.crash(1)
    await tick()
    await s.pauseSef()
    release()
    await tick()
    expect(sef.starts).toBe(1)
  })

  it('resumeSef: a start failure emits sef-down once', async () => {
    const h = sefHarness()
    await h.s.startAll()
    await h.s.pauseSef()
    h.sef.waitHealthy = async () => {
      throw new ChildExitError('SEF exited with code 78 before it became healthy', 78)
    }
    await h.s.resumeSef()
    expect(h.down.map((d) => d.reason)).toEqual(['newer-schema'])
  })

  it('pauseSef during the last restart attempt: no spurious crashed', async () => {
    const h = sefHarness()
    await h.s.startAll()
    let calls = 0
    h.sef.waitHealthy = async () => {
      if (++calls === 5) void h.s.pauseSef()
      throw new Error('SEF did not become healthy in time')
    }
    h.sef.crash(1)
    await tick()
    await tick()
    expect(calls).toBe(5)
    expect(h.down).toEqual([])
  })

  it('resumeSef reports whether Sef.Local came back healthy', async () => {
    const h = sefHarness()
    await h.s.startAll()
    await h.s.pauseSef()
    expect(await h.s.resumeSef()).toBe(true)
    await h.s.pauseSef()
    h.sef.waitHealthy = async () => {
      throw new Error('SEF did not become healthy in time')
    }
    expect(await h.s.resumeSef()).toBe(false)
  })

  it('pauseSef and resumeSef without a sef dep do nothing', async () => {
    const log: string[] = []
    const s = new Supervisor({ pg: fakeChild('pg', log), api: apiChild(log) })
    await s.startAll()
    log.length = 0
    await s.pauseSef()
    await s.resumeSef()
    expect(log).toEqual([])
  })

  it('no sef dep: behaviour unchanged', async () => {
    const log: string[] = []
    const s = new Supervisor({ pg: fakeChild('pg', log), api: apiChild(log) })
    await s.startAll()
    await s.stopAll()
    expect(log).toEqual(['start:pg', 'start:api', 'healthy:api', 'stop:api', 'stop:pg'])
  })
})
