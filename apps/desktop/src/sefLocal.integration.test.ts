import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import nodePath from 'node:path'
import { afterEach, describe, expect, it } from 'vitest'
import { resolvePaths } from './paths'
import { getFreePort } from './ports'
import { placeSefDb } from './backup'
import { markSefRestored, SefCliError, SefLocalProcess, snapshotSef } from './sefLocal'
import { createLoggedSpawn } from './spawn'
import { prepareSefLocal } from './sefStartup'
import { loadOrCreateSefSecrets } from './sefSecrets'
import { Supervisor, type SefDownEvent } from './supervisor'
import { ChildExitError } from './types'

const exe = process.env.PAKO_SEF_LOCAL_EXE
const run = exe ? describe : describe.skip

const fakeSafeStorage = {
  isEncryptionAvailable: () => true,
  encryptString: (s: string) => Buffer.from(s, 'utf8'),
  decryptString: (b: Buffer) => b.toString('utf8'),
}

run('Sef.Local real executable', () => {
  const roots: string[] = []
  const live: SefLocalProcess[] = []

  afterEach(async () => {
    for (const p of live.splice(0)) await p.stop().catch(() => {})
    for (const r of roots.splice(0)) rmSync(r, { recursive: true, force: true })
  })

  async function plan(root: string) {
    const paths = resolvePaths(root)
    const result = await prepareSefLocal(paths, {
      atkFile: 'atk.json',
      readAtk: async () => ({ applicationId: '1234', baseUrl: 'https://fiskalizimi-test.atk-ks.org' }),
      loadSecrets: () => loadOrCreateSefSecrets(paths, { safeStorage: fakeSafeStorage }),
      pathExists: async () => false,
      getFreePort,
      reservedPorts: [],
      onKeysUnreadable: () => {},
      onConfigError: () => {},
      log: () => {},
    })
    if (!result) throw new Error('no plan')
    return result
  }

  function process_(p: Awaited<ReturnType<typeof plan>>) {
    const proc = new SefLocalProcess({ exePath: exe!, port: p.port, env: p.env! })
    live.push(proc)
    return proc
  }

  it('starts healthy, stops, releases the lock and starts again', async () => {
    const root = mkdtempSync(nodePath.join(tmpdir(), 'pako-sef-it-'))
    roots.push(root)
    const p = await plan(root)
    const first = process_(p)
    await first.start()
    await first.waitHealthy(30000)
    expect((await fetch(`${p.url}/healthz`)).status).toBe(200)
    await first.stop()
    const second = process_(p)
    await second.start()
    await second.waitHealthy(30000)
    await second.stop()
  }, 90000)

  it('a second instance on the same data dir reports exit 75 and the supervisor says lock', async () => {
    const root = mkdtempSync(nodePath.join(tmpdir(), 'pako-sef-it-'))
    roots.push(root)
    const p = await plan(root)
    const first = process_(p)
    await first.start()
    await first.waitHealthy(30000)
    const other = await plan(root)
    const second = process_(other)
    await second.start()
    const err = await second.waitHealthy(30000).catch((e) => e)
    expect(err).toBeInstanceOf(ChildExitError)
    expect((err as ChildExitError).code).toBe(75)

    const third = process_(await plan(root))
    const down: SefDownEvent[] = []
    const noop = {
      start: async () => {},
      stop: async () => {},
      onExit: () => {},
      url: 'http://127.0.0.1:1',
      waitHealthy: async () => {},
    }
    const s = new Supervisor({ pg: noop, api: noop, sef: third })
    s.on('sef-down', (e) => down.push(e))
    await s.startAll()
    expect(down.map((d) => d.reason)).toEqual(['lock'])
    await s.stopAll()
  }, 120000)

  it('snapshot while running, then a lost fiscal store is placed frozen and starts healthy', async () => {
    const root = mkdtempSync(nodePath.join(tmpdir(), 'pako sef it '))
    roots.push(root)
    const paths = resolvePaths(root)
    const spawn = createLoggedSpawn(nodePath.join(root, 'logs'))
    const p = await plan(root)
    const first = process_(p)
    await first.start()
    await first.waitHealthy(30000)

    const backupDir = nodePath.join(root, 'kopje rezervë')
    mkdirSync(backupDir)
    const snap = nodePath.join(backupDir, 'sef snapshot.db')
    await snapshotSef({ exe: exe!, dataDir: paths.sefDir, to: snap, spawn })
    expect(readFileSync(snap).subarray(0, 16).toString('latin1')).toBe('SQLite format 3\u0000')
    const again = await snapshotSef({ exe: exe!, dataDir: paths.sefDir, to: snap, spawn }).catch((e) => e)
    expect(again).toBeInstanceOf(SefCliError)
    expect(again).toMatchObject({ code: 1, reason: 'failed' })

    const locked = await markSefRestored({ exe: exe!, dataDir: paths.sefDir, spawn }).catch((e) => e)
    expect(locked).toBeInstanceOf(SefCliError)
    expect(locked).toMatchObject({ code: 75, reason: 'running' })
    expect((locked as Error).message).toMatch(/sef\.lock/)

    await first.stop()
    for (const name of ['sef.db', 'sef.db-wal', 'sef.db-shm']) rmSync(nodePath.join(paths.sefDir, name), { force: true })

    const staging = nodePath.join(root, 'staging dir')
    mkdirSync(staging)
    await placeSefDb(snap, staging, new Date())
    await markSefRestored({ exe: exe!, dataDir: staging, spawn })
    expect(existsSync(nodePath.join(staging, 'sef.db-wal'))).toBe(false)
    expect(existsSync(nodePath.join(staging, 'sef.db-journal'))).toBe(false)
    await placeSefDb(nodePath.join(staging, 'sef.db'), paths.sefDir, new Date())
    expect(readdirSync(paths.sefDir)).toContain('sef.db')

    const second = process_(p)
    await second.start()
    await second.waitHealthy(30000)
    expect((await fetch(`${p.url}/healthz`)).status).toBe(200)
    await second.stop()
  }, 120000)
})
