import { execFileSync } from 'node:child_process'
import { existsSync, promises as fs } from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest'
import {
  applyRetention,
  createBackup,
  dropPreviousDatabase,
  listBackups,
  newestBackupAt,
  putBackPrevious,
  readSchemaVersion,
  placeSefDb,
  restoreBackup,
  setAsidePristineSefDb,
  settleVerify,
  sweepStaleTemp,
  type RestoreSef,
} from './backup'
import { canRestore, readManifest } from './manifest'
import { getFreePort } from './ports'
import { resolvePaths } from './paths'
import { checkSefPristine, markSefRestored, SefCliError, SefLocalProcess, snapshotSef } from './sefLocal'
import { prepareSefLocal } from './sefStartup'
import { loadOrCreateSefSecrets } from './sefSecrets'
import { createLoggedSpawn } from './spawn'
import { PostgresProcess } from './postgres'
import { defaultSpawn } from './spawn'
import type { SpawnFn } from './types'
import yauzl from 'yauzl'

const pgBin = process.env.PAKO_TEST_PG_BIN ?? '/opt/homebrew/bin'
const hasPg = existsSync(path.join(pgBin, 'initdb')) || existsSync(path.join(pgBin, 'initdb.exe'))
const password = 'test-pw-ë'
const APP_SCHEMA = '20261116000000_Current'
const now = new Date(2026, 10, 18, 14, 30, 5)

let root = ''
let port = 0
let pg: PostgresProcess | undefined

function sql(database: string, query: string): string {
  return execFileSync(
    path.join(pgBin, 'psql'),
    ['-h', '127.0.0.1', '-p', String(port), '-U', 'postgres', '-d', database, '-X', '-q', '-tA', '-v', 'ON_ERROR_STOP=1', '-c', query],
    { env: { ...process.env, PGPASSWORD: password, PGOPTIONS: '-c client_min_messages=warning' }, encoding: 'utf8' },
  ).trim()
}

function killing(tool: string, afterMs = 0, killed?: { at: number }): SpawnFn {
  return (command, args, options) => {
    const child = defaultSpawn(command, args, options)
    if (path.basename(command).replace(/\.exe$/i, '') !== tool) return child
    let exited = false
    child.on('exit', () => {
      exited = true
    })
    const kill = () => {
      if (exited) return
      if (killed) killed.at = Date.now()
      child.kill('SIGKILL')
    }
    if (afterMs === 0) kill()
    else setTimeout(kill, afterMs)
    return child
  }
}

const ok = { ok: true, failures: [] }

function zipEntries(file: string): Promise<string[]> {
  return new Promise((resolve, reject) => {
    yauzl.open(file, { lazyEntries: true }, (err, zip) => {
      if (err) return reject(err)
      const names: string[] = []
      zip.on('entry', (e: yauzl.Entry) => {
        names.push(e.fileName)
        zip.readEntry()
      })
      zip.on('end', () => resolve(names.sort()))
      zip.on('error', reject)
      zip.readEntry()
    })
  })
}

const SEF_DB = Buffer.from('SQLite format 3\u0000 backup fiscal store')
const LIVE_SEF_DB = Buffer.from('SQLite format 3\u0000 live fiscal store')
const PRISTINE_SEF_DB = Buffer.from('SQLite format 3\u0000 pristine fiscal store')
const MARK = Buffer.from(' marked-restored')

describe.skipIf(!hasPg)('backup and restore against real Postgres', () => {
  let db = ''
  let dir = ''
  let work = ''
  let calls: string[] = []

  beforeAll(async () => {
    root = await fs.mkdtemp(path.join(os.tmpdir(), 'pako-backup-test-'))
    port = await getFreePort()
    pg = new PostgresProcess({ binDir: pgBin, dataDir: path.join(root, 'pgdata'), port, password, database: 'postgres' })
    await pg.initIfNeeded()
    await pg.start()
  }, 120000)

  afterAll(async () => {
    if (pg) await pg.stop()
    await new Promise((r) => setTimeout(r, 500))
    await fs.rm(root, { recursive: true, force: true })
  }, 60000)

  beforeEach(async () => {
    db = `t_${Math.random().toString(36).slice(2, 10)}`
    sql('postgres', `CREATE DATABASE ${db} ENCODING 'UTF8' TEMPLATE template0`)
    sql(db, 'CREATE TABLE ledger (id int PRIMARY KEY, memo text NOT NULL)')
    sql(db, "INSERT INTO ledger VALUES (1, 'Fatura Çelik'), (2, 'Ëndrra sh.p.k.')")
    sql(db, 'CREATE TABLE "__EFMigrationsHistory" ("MigrationId" varchar(150) PRIMARY KEY, "ProductVersion" varchar(32) NOT NULL)')
    sql(db, `INSERT INTO "__EFMigrationsHistory" VALUES ('20261001000000_First', '10.0'), ('${APP_SCHEMA}', '10.0')`)
    dir = path.join(root, `backups-${db}`)
    work = path.join(root, `work-${db}`)
    await fs.mkdir(work, { recursive: true })
    calls = []
  })

  afterEach(() => {
    for (const name of [db, `${db}_restore`, `${db}_previous`, `${db}_failed`]) {
      sql('postgres', `DROP DATABASE IF EXISTS ${name} WITH (FORCE)`)
    }
  })

  const connection = () => ({ port, password, database: db })
  const rows = () => sql(db, "SELECT string_agg(id || ':' || memo, ',' ORDER BY id) FROM ledger")
  const databases = () => sql('postgres', `SELECT string_agg(datname, ',' ORDER BY datname) FROM pg_database WHERE datname LIKE '${db}%'`)

  const backup = (schemaVersion = APP_SCHEMA, at = now, destDir = dir, spawn?: SpawnFn) =>
    createBackup({ pgBinDir: pgBin, connection: connection(), destDir, appVersion: '1.0.0', schemaVersion, now: at, spawn })

  const restore = (file: string, over: Partial<Parameters<typeof restoreBackup>[0]> = {}) =>
    restoreBackup({
      file,
      pgBinDir: pgBin,
      connection: connection(),
      backupDir: dir,
      workDir: work,
      appVersion: '1.0.0',
      schemaVersion: APP_SCHEMA,
      now: new Date(2026, 10, 18, 15, 0, 0),
      stopApi: async () => {
        calls.push('stopApi')
      },
      startApi: async () => {
        calls.push('startApi')
      },
      verifyChain: async () => {
        calls.push('verify')
        return ok
      },
      ...over,
    })

  it('Backup_Then_Restore_RoundTripsData', async () => {
    const info = await backup()
    expect(path.basename(info.file)).toBe('pako-20261118-143005.pako-backup')
    expect(info.schemaVersion).toBe(APP_SCHEMA)
    expect(info.sizeBytes).toBeGreaterThan(0)
    const manifest = await readManifest(info.file)
    expect(manifest).toEqual({ appVersion: '1.0.0', schemaVersion: APP_SCHEMA, createdAt: now.toISOString() })

    sql(db, "DELETE FROM ledger WHERE id = 1; INSERT INTO ledger VALUES (3, 'later')")
    const result = await restore(info.file)

    expect(result).toEqual({ ok: true, verify: ok })
    expect(rows()).toBe('1:Fatura Çelik,2:Ëndrra sh.p.k.')
    expect(calls).toEqual(['stopApi', 'startApi', 'verify'])
    expect(databases()).toBe(db)
    const files = await listBackups(dir)
    expect(files).toHaveLength(2)
    const safety = files.find((f) => f.file !== info.file)!
    expect(path.basename(safety.file)).toBe('pako-20261118-150000.pako-backup')
    expect(await fs.readdir(work)).toEqual([])
  }, 60000)

  it('Restore_KeepsPreviousDatabase_WhenVerifyReportsBrokenChain', async () => {
    const info = await backup()
    const broken = { ok: false, failures: [{ companyId: 'c1', reason: 'EntryHashMismatch' }] }
    const result = await restore(info.file, { verifyChain: async () => broken })
    expect(result).toEqual({ ok: true, verify: broken })
    expect(databases()).toBe(`${db},${db}_previous`)
  }, 60000)

  const brokenChain = { ok: false, failures: [{ companyId: 'c1', reason: 'EntryHashMismatch' }] }

  it('Restore_BrokenChain_PutBack_RestoresPreviousData_AndRestartsApi', async () => {
    const info = await backup()
    sql(db, "UPDATE ledger SET memo = 'current' WHERE id = 1")
    const result = await restore(info.file, { verifyChain: async () => brokenChain })
    calls = []

    const settled = await settleVerify(result, {
      confirmKeep: async (count) => {
        calls.push(`ask:${count}`)
        return false
      },
      keep: () => dropPreviousDatabase({ pgBinDir: pgBin, connection: connection() }),
      putBack: () =>
        putBackPrevious({
          pgBinDir: pgBin,
          connection: connection(),
          stopApi: async () => void calls.push('stopApi'),
          startApi: async () => void calls.push(`startApi:${rows()}`),
        }),
    })

    expect(settled.ok).toBe(false)
    expect(rows()).toBe('1:current,2:Ëndrra sh.p.k.')
    expect(calls).toEqual(['ask:1', 'stopApi', 'startApi:1:current,2:Ëndrra sh.p.k.'])
    expect(databases()).toBe(db)
  }, 60000)

  it('Restore_BrokenChain_Keep_DropsPreviousOnlyAfterTheChoice', async () => {
    const info = await backup()
    sql(db, "UPDATE ledger SET memo = 'current' WHERE id = 1")
    const result = await restore(info.file, { verifyChain: async () => brokenChain })

    const settled = await settleVerify(result, {
      confirmKeep: async () => {
        expect(databases()).toBe(`${db},${db}_previous`)
        return true
      },
      keep: () => dropPreviousDatabase({ pgBinDir: pgBin, connection: connection() }),
      putBack: async () => {
        throw new Error('not expected')
      },
    })

    expect(settled).toEqual({ ok: true, verify: brokenChain })
    expect(rows()).toBe('1:Fatura Çelik,2:Ëndrra sh.p.k.')
    expect(databases()).toBe(db)
  }, 60000)

  it('Backup_Aborted_KillsPgDump_AndLeavesNoTempFiles', async () => {
    const controller = new AbortController()
    const exits: (number | null)[] = []
    const spawn: SpawnFn = (command, args, options) => {
      const child = defaultSpawn(command, args, options)
      if (path.basename(command).startsWith('pg_dump')) {
        child.on('exit', (code) => exits.push(code))
        queueMicrotask(() => controller.abort())
      }
      return child
    }

    await expect(
      createBackup({
        pgBinDir: pgBin,
        connection: connection(),
        destDir: dir,
        appVersion: '1.0.0',
        schemaVersion: APP_SCHEMA,
        now,
        spawn,
        signal: controller.signal,
      }),
    ).rejects.toThrow(/abort/i)

    expect(exits).toEqual([null])
    expect(await fs.readdir(dir)).toEqual([])
  }, 60000)

  it('Backup_IsAtomic_PartialFileNeverReplacesGoodOne', async () => {
    const good = await backup()
    const before = await fs.readFile(good.file)

    await expect(backup(APP_SCHEMA, now, dir, killing('pg_dump'))).rejects.toThrow(/pg_dump/)

    expect(await fs.readdir(dir)).toEqual([path.basename(good.file)])
    expect((await fs.readFile(good.file)).equals(before)).toBe(true)

    const second = await backup()
    expect(path.basename(second.file)).toBe('pako-20261118-143005-1.pako-backup')
    expect((await fs.readFile(good.file)).equals(before)).toBe(true)
  }, 60000)

  it('Restore_FailureLeavesOriginalDatabaseIntact', async () => {
    const info = await backup()
    sql(db, "UPDATE ledger SET memo = 'current' WHERE id = 1")

    const killed = await restore(info.file, { spawn: killing('pg_restore') })

    expect(killed.ok).toBe(false)
    expect(rows()).toBe('1:current,2:Ëndrra sh.p.k.')
    expect(calls).toEqual(['stopApi', 'startApi'])
    expect(databases()).toBe(db)
    expect(await fs.readdir(work)).toEqual([])
  }, 60000)

  it('Restore_SafetyBackupFails_ChangesNothing', async () => {
    const info = await backup()
    sql(db, "UPDATE ledger SET memo = 'current' WHERE id = 1")

    const result = await restore(info.file, { spawn: killing('pg_dump') })

    expect(result.ok).toBe(false)
    if (!result.ok) expect(result.error).toMatch(/safety backup/)
    expect(rows()).toBe('1:current,2:Ëndrra sh.p.k.')
    expect(calls).toEqual(['stopApi', 'startApi'])
    expect(databases()).toBe(db)
    expect(await fs.readdir(dir)).toEqual([path.basename(info.file)])
  }, 60000)

  it('Restore_KilledMidway_LeavesOriginalIntact', async () => {
    sql(db, "INSERT INTO ledger SELECT g, repeat('x', 200) || g FROM generate_series(10, 400000) g")
    const info = await backup()
    sql(db, "DELETE FROM ledger WHERE id >= 10; UPDATE ledger SET memo = 'current' WHERE id = 1")
    const killed = { at: 0 }

    const result = await restore(info.file, { spawn: killing('pg_restore', 400, killed) })

    expect(killed.at).toBeGreaterThan(0)
    expect(result.ok).toBe(false)
    expect(rows()).toBe('1:current,2:\u00cbndrra sh.p.k.')
    expect(calls).toEqual(['stopApi', 'startApi'])
    expect(databases()).toBe(db)
  }, 120000)

  it('Restore_ApiFailsAfterSwap_RollsBackToOriginal', async () => {
    const info = await backup()
    sql(db, "UPDATE ledger SET memo = 'current' WHERE id = 1")
    let starts = 0

    const result = await restore(info.file, {
      startApi: async () => {
        starts++
        calls.push(`startApi:${rows()}`)
        if (starts === 1) throw new Error('migration failed')
      },
    })

    expect(result.ok).toBe(false)
    expect(rows()).toBe('1:current,2:Ëndrra sh.p.k.')
    expect(calls).toEqual([
      'stopApi',
      'startApi:1:Fatura Çelik,2:Ëndrra sh.p.k.',
      'stopApi',
      'startApi:1:current,2:Ëndrra sh.p.k.',
    ])
    expect(databases()).toBe(db)
  }, 60000)

  it('Restore_VerifyCallFails_RollsBackToOriginal', async () => {
    const info = await backup()
    sql(db, "UPDATE ledger SET memo = 'current' WHERE id = 1")

    const result = await restore(info.file, {
      verifyChain: async () => {
        throw new Error('verify unreachable')
      },
    })

    expect(result.ok).toBe(false)
    expect(rows()).toBe('1:current,2:Ëndrra sh.p.k.')
    expect(databases()).toBe(db)
  }, 60000)

  it('Restore_RefusesBackupNewerThanApp', async () => {
    const info = await backup('20990101000000_Future')
    sql(db, "UPDATE ledger SET memo = 'current' WHERE id = 1")

    const result = await restore(info.file)

    expect(result.ok).toBe(false)
    if (!result.ok) expect(result.error).toMatch(/newer version of PAKO/)
    expect(rows()).toBe('1:current,2:Ëndrra sh.p.k.')
    expect(calls).toEqual([])
    expect(await fs.readdir(dir)).toEqual([path.basename(info.file)])
  }, 60000)

  it('Restore_OlderBackup_IsMigratedAfter', async () => {
    sql(db, `DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = '${APP_SCHEMA}'`)
    const old = await backup(await readSchemaVersion({ pgBinDir: pgBin, connection: connection(), workDir: work }))
    expect(old.schemaVersion).toBe('20261001000000_First')
    sql(db, `INSERT INTO "__EFMigrationsHistory" VALUES ('${APP_SCHEMA}', '10.0')`)

    const result = await restore(old.file, {
      startApi: async () => {
        calls.push('startApi')
        sql(db, `INSERT INTO "__EFMigrationsHistory" VALUES ('${APP_SCHEMA}', '10.0')`)
      },
    })

    expect(result.ok).toBe(true)
    expect(calls).toEqual(['stopApi', 'startApi', 'verify'])
    expect(await readSchemaVersion({ pgBinDir: pgBin, connection: connection(), workDir: work })).toBe(APP_SCHEMA)
    expect(rows()).toBe('1:Fatura Çelik,2:Ëndrra sh.p.k.')
  }, 60000)

  it('Restore_RejectsFileThatIsNotABackup', async () => {
    const bogus = path.join(work, 'bogus.pako-backup')
    await fs.writeFile(bogus, 'not a zip')
    const result = await restore(bogus)
    expect(result.ok).toBe(false)
    expect(calls).toEqual([])
    await fs.rm(bogus)
  })

  it('Backup_WorksWithNonAsciiDestinationPath', async () => {
    const dest = path.join(root, 'Erion Avdiu', 'Ëndrra Çelik', 'kopje rezervë')
    const info = await backup(APP_SCHEMA, now, dest)
    expect(path.dirname(info.file)).toBe(dest)
    expect((await readManifest(info.file)).schemaVersion).toBe(APP_SCHEMA)
    expect((await listBackups(dest)).map((b) => b.file)).toEqual([info.file])
    sql(db, 'DELETE FROM ledger')
    const result = await restore(info.file, { backupDir: dest, workDir: path.join(dest, 'punë') })
    expect(result.ok).toBe(true)
    expect(rows()).toBe('1:Fatura Çelik,2:Ëndrra sh.p.k.')
  }, 60000)

  describe('fiscal store', () => {
    let sefDir = ''
    let sefCalls: string[] = []

    beforeEach(async () => {
      sefDir = path.join(root, `sef ${db}`)
      await fs.mkdir(sefDir, { recursive: true })
      sefCalls = []
    })

    const snapshotter = (from = path.join(sefDir, 'sef.db')) => ({
      workDir: work,
      snapshot: async (to: string) => {
        sefCalls.push(`snapshot:${path.dirname(to) === work}`)
        await fs.copyFile(from, to, fs.constants.COPYFILE_EXCL)
      },
    })

    const backupWithSef = async () => {
      await fs.writeFile(path.join(sefDir, 'sef.db'), SEF_DB)
      const info = await createBackup({
        pgBinDir: pgBin,
        connection: connection(),
        destDir: dir,
        appVersion: '1.0.0',
        schemaVersion: APP_SCHEMA,
        now,
        sef: snapshotter(),
      })
      await fs.rm(path.join(sefDir, 'sef.db'))
      return info
    }

    const restoreSef = (over: Partial<RestoreSef> = {}): RestoreSef => ({
      liveState: async (exclusive: boolean) => {
        sefCalls.push(exclusive ? 'state:x' : 'state')
        const live = path.join(sefDir, 'sef.db')
        if (!existsSync(live)) return 'absent'
        return (await fs.readFile(live)).equals(PRISTINE_SEF_DB) ? 'pristine' : 'not-pristine'
      },
      setAside: async () => {
        sefCalls.push('set-aside')
        await setAsidePristineSefDb(sefDir, new Date(2026, 10, 18, 15, 0, 0))
      },
      stop: async () => void sefCalls.push('stop'),
      start: async () => void sefCalls.push('start'),
      markRestored: async (stagingDir: string) => {
        sefCalls.push(`mark:${path.dirname(stagingDir) === work}`)
        await fs.appendFile(path.join(stagingDir, 'sef.db'), MARK)
      },
      place: async (from: string) => {
        sefCalls.push('place')
        await placeSefDb(from, sefDir, new Date(2026, 10, 18, 15, 0, 0))
      },
      ...over,
    })

    it('createBackup with sef: zip has sef.db and no secrets', async () => {
      await fs.writeFile(path.join(sefDir, 'sef.db'), SEF_DB)
      for (const name of ['sef.db-wal', 'sef.db-shm', 'sef.lock', 'sef-secrets.json', 'sef-secrets.unreadable-20261118', 'atk.json']) {
        await fs.writeFile(path.join(sefDir, name), `secret ${name}`)
      }

      const info = await createBackup({
        pgBinDir: pgBin,
        connection: connection(),
        destDir: dir,
        appVersion: '1.0.0',
        schemaVersion: APP_SCHEMA,
        now,
        sef: snapshotter(),
      })

      expect(info.sefSnapshot).toBe('included')
      expect(await zipEntries(info.file)).toEqual(['db.dump', 'manifest.json', 'sef.db'])
      expect((await readManifest(info.file)).sefIncluded).toBe(true)
      expect(sefCalls).toEqual(['snapshot:true'])
      expect(await fs.readdir(dir)).toEqual([path.basename(info.file)])
      const raw = await fs.readFile(info.file)
      for (const name of ['sef.db-wal', 'sef.db-shm', 'sef.lock', 'sef-secrets', 'atk.json']) {
        expect(raw.includes(Buffer.from(`secret ${name}`))).toBe(false)
      }
    }, 60000)

    it('createBackup sef snapshot fails: backup succeeds, sefIncluded false', async () => {
      const info = await createBackup({
        pgBinDir: pgBin,
        connection: connection(),
        destDir: dir,
        appVersion: '1.0.0',
        schemaVersion: APP_SCHEMA,
        now,
        sef: {
          workDir: work,
          snapshot: async (to) => {
            await fs.writeFile(to, 'partial')
            throw new Error('Sef.Local snapshot exited with code 1')
          },
        },
      })

      expect(info.sefSnapshot).toBe('failed')
      expect(await zipEntries(info.file)).toEqual(['db.dump', 'manifest.json'])
      expect((await readManifest(info.file)).sefIncluded).toBe(false)
      expect(await fs.readdir(dir)).toEqual([path.basename(info.file)])
      expect(await fs.readdir(work)).toEqual([])
    }, 60000)

    it('createBackup without sef: skipped, manifest unchanged', async () => {
      const info = await backup()
      expect(info.sefSnapshot).toBe('skipped')
      expect('sefIncluded' in (await readManifest(info.file))).toBe(false)
    }, 60000)

    it('restore: live sef.db with fiscal data -> kept, never overwritten', async () => {
      const info = await backupWithSef()
      await fs.writeFile(path.join(sefDir, 'sef.db'), LIVE_SEF_DB)
      sefCalls = []

      const result = await restore(info.file, { sef: restoreSef() })

      expect(result).toEqual({ ok: true, verify: ok, sef: 'kept', sefReason: 'has-data' })
      expect(sefCalls).toEqual(['state'])
      expect((await fs.readFile(path.join(sefDir, 'sef.db'))).equals(LIVE_SEF_DB)).toBe(true)
      expect(rows()).toBe('1:Fatura Çelik,2:Ëndrra sh.p.k.')
      expect(await fs.readdir(work)).toEqual([])
    }, 60000)

    it('restore: no live sef.db, backup has one -> placed and marked restored', async () => {
      const info = await backupWithSef()
      sefCalls = []

      const result = await restore(info.file, { sef: restoreSef() })

      expect(result).toEqual({ ok: true, verify: ok, sef: 'restored-frozen' })
      expect(calls).toEqual(['stopApi', 'startApi', 'verify'])
      expect(sefCalls).toEqual(['state', 'mark:true', 'stop', 'state:x', 'place', 'start'])
      expect((await fs.readFile(path.join(sefDir, 'sef.db'))).equals(Buffer.concat([SEF_DB, MARK]))).toBe(true)
      expect((await fs.readdir(sefDir)).sort()).toEqual(['sef.db'])
      expect(await fs.readdir(work)).toEqual([])
    }, 60000)

    it('restore: placing sets aside a stale WAL and SHM of the live dir', async () => {
      const info = await backupWithSef()
      await fs.writeFile(path.join(sefDir, 'sef.db-wal'), 'stale wal')
      await fs.writeFile(path.join(sefDir, 'sef.db-shm'), 'stale shm')

      const result = await restore(info.file, { sef: restoreSef() })

      expect(result).toMatchObject({ ok: true, sef: 'restored-frozen' })
      const names = (await fs.readdir(sefDir)).sort()
      expect(names).toEqual(['sef.db', 'sef.db-shm.stale-20261118-150000', 'sef.db-wal.stale-20261118-150000'])
      expect(await fs.readFile(path.join(sefDir, 'sef.db-wal.stale-20261118-150000'), 'utf8')).toBe('stale wal')
    }, 60000)

    it('restore: live sef.db appears after Sef.Local stopped -> kept, started again', async () => {
      const info = await backupWithSef()
      sefCalls = []
      const sef = restoreSef({
        stop: async () => {
          sefCalls.push('stop')
          await fs.writeFile(path.join(sefDir, 'sef.db'), LIVE_SEF_DB)
        },
      })

      const result = await restore(info.file, { sef })

      expect(result).toMatchObject({ ok: true, sef: 'kept', sefReason: 'has-data' })
      expect(sefCalls).toEqual(['state', 'mark:true', 'stop', 'state:x', 'start'])
      expect((await fs.readFile(path.join(sefDir, 'sef.db'))).equals(LIVE_SEF_DB)).toBe(true)
    }, 60000)

    it('restore: pristine live store -> set aside with its WAL and SHM, backup placed and marked restored', async () => {
      const info = await backupWithSef()
      await fs.writeFile(path.join(sefDir, 'sef.db'), PRISTINE_SEF_DB)
      await fs.writeFile(path.join(sefDir, 'sef.db-wal'), 'pristine wal')
      await fs.writeFile(path.join(sefDir, 'sef.db-shm'), 'pristine shm')
      sefCalls = []

      const result = await restore(info.file, { sef: restoreSef() })

      expect(result).toEqual({ ok: true, verify: ok, sef: 'restored-frozen' })
      expect(sefCalls).toEqual(['state', 'mark:true', 'stop', 'state:x', 'set-aside', 'place', 'start'])
      expect((await fs.readFile(path.join(sefDir, 'sef.db'))).equals(Buffer.concat([SEF_DB, MARK]))).toBe(true)
      expect((await fs.readdir(sefDir)).sort()).toEqual([
        'sef.db',
        'sef.db.pristine-20261118-150000',
        'sef.db.pristine-20261118-150000-shm',
        'sef.db.pristine-20261118-150000-wal',
      ])
      expect((await fs.readFile(path.join(sefDir, 'sef.db.pristine-20261118-150000'))).equals(PRISTINE_SEF_DB)).toBe(true)
      expect(await fs.readFile(path.join(sefDir, 'sef.db.pristine-20261118-150000-wal'), 'utf8')).toBe('pristine wal')
      expect(await fs.readdir(work)).toEqual([])
    }, 60000)

    it('restore: pristine check fails -> kept untouched with a warning', async () => {
      const info = await backupWithSef()
      await fs.writeFile(path.join(sefDir, 'sef.db'), PRISTINE_SEF_DB)
      sefCalls = []
      const sef = restoreSef({
        liveState: async () => {
          sefCalls.push('state')
          throw new Error('Sef.Local is-pristine exited with code 78: newer schema')
        },
      })

      const result = await restore(info.file, { sef })

      expect(result).toEqual({
        ok: true,
        verify: ok,
        sef: 'kept',
        sefReason: 'unchecked',
        sefWarning: 'Sef.Local is-pristine exited with code 78: newer schema',
      })
      expect(sefCalls).toEqual(['state'])
      expect((await fs.readdir(sefDir)).sort()).toEqual(['sef.db'])
      expect((await fs.readFile(path.join(sefDir, 'sef.db'))).equals(PRISTINE_SEF_DB)).toBe(true)
    }, 60000)

    it('restore: pristine check fails after Sef.Local stopped -> kept with a warning, started again', async () => {
      const info = await backupWithSef()
      await fs.writeFile(path.join(sefDir, 'sef.db'), PRISTINE_SEF_DB)
      sefCalls = []
      let checks = 0
      const sef = restoreSef({
        liveState: async (exclusive) => {
          sefCalls.push(exclusive ? 'state:x' : 'state')
          if (++checks === 2) throw new Error('spawn EBUSY')
          return 'pristine'
        },
      })

      const result = await restore(info.file, { sef })

      expect(result).toMatchObject({ ok: true, sef: 'kept', sefReason: 'unchecked', sefWarning: 'spawn EBUSY' })
      expect(sefCalls).toEqual(['state', 'mark:true', 'stop', 'state:x', 'start'])
      expect((await fs.readFile(path.join(sefDir, 'sef.db'))).equals(PRISTINE_SEF_DB)).toBe(true)
    }, 60000)

    it('restore: Sef.Local still holds sef.lock after the stop -> kept with a warning, nothing renamed or placed', async () => {
      const info = await backupWithSef()
      await fs.writeFile(path.join(sefDir, 'sef.db'), PRISTINE_SEF_DB)
      await fs.writeFile(path.join(sefDir, 'sef.db-wal'), 'live wal')
      sefCalls = []
      const sef = restoreSef({
        liveState: async (exclusive) => {
          sefCalls.push(exclusive ? 'state:x' : 'state')
          if (exclusive) throw new SefCliError('Sef.Local is-pristine exited with code 75: Another Sef.Local instance holds sef.lock', 75, 'running')
          return 'pristine'
        },
      })

      const result = await restore(info.file, { sef })

      expect(result).toMatchObject({ ok: true, sef: 'kept', sefReason: 'running' })
      if (result.ok) expect(result.sefWarning).toMatch(/code 75/)
      expect(sefCalls).toEqual(['state', 'mark:true', 'stop', 'state:x', 'start'])
      expect((await fs.readdir(sefDir)).sort()).toEqual(['sef.db', 'sef.db-wal'])
      expect((await fs.readFile(path.join(sefDir, 'sef.db'))).equals(PRISTINE_SEF_DB)).toBe(true)
      expect(await fs.readdir(work)).toEqual([])
    }, 60000)

    it('setAsidePristineSefDb moves the WAL and SHM first and puts them back when sef.db cannot be moved', async () => {
      await fs.writeFile(path.join(sefDir, 'sef.db'), PRISTINE_SEF_DB)
      await fs.writeFile(path.join(sefDir, 'sef.db-wal'), 'wal')
      await fs.writeFile(path.join(sefDir, 'sef.db-shm'), 'shm')
      const moves: string[] = []
      const rename = async (from: string, to: string) => {
        moves.push(`${path.basename(from)}>${path.basename(to)}`)
        if (path.basename(from) === 'sef.db') throw new Error('EBUSY: sef.db is open')
        await fs.rename(from, to)
      }

      await expect(setAsidePristineSefDb(sefDir, now, rename)).rejects.toThrow(/EBUSY/)

      expect(moves).toEqual([
        'sef.db-wal>sef.db.pristine-20261118-143005-wal',
        'sef.db-shm>sef.db.pristine-20261118-143005-shm',
        'sef.db>sef.db.pristine-20261118-143005',
        'sef.db.pristine-20261118-143005-shm>sef.db-shm',
        'sef.db.pristine-20261118-143005-wal>sef.db-wal',
      ])
      expect((await fs.readdir(sefDir)).sort()).toEqual(['sef.db', 'sef.db-shm', 'sef.db-wal'])
      expect(await fs.readFile(path.join(sefDir, 'sef.db-wal'), 'utf8')).toBe('wal')
    })

    it('restore: markRestored fails -> nothing placed, Sef.Local untouched, PAKO restore stands', async () => {
      const info = await backupWithSef()
      sql(db, "UPDATE ledger SET memo = 'current' WHERE id = 1")
      sefCalls = []
      const sef = restoreSef({
        markRestored: async () => {
          sefCalls.push('mark')
          throw new Error('Sef.Local mark-restored exited with code 78: newer schema')
        },
      })

      const result = await restore(info.file, { sef })

      expect(result).toMatchObject({ ok: true, verify: ok, sef: 'failed' })
      if (result.ok) expect(result.sefError).toMatch(/code 78/)
      expect(sefCalls).toEqual(['state', 'mark'])
      expect(await fs.readdir(sefDir)).toEqual([])
      expect(rows()).toBe('1:Fatura Çelik,2:Ëndrra sh.p.k.')
      expect(await fs.readdir(work)).toEqual([])
    }, 60000)

    it('restore: markRestored leaves a WAL behind -> not placed, the mark could be lost', async () => {
      const info = await backupWithSef()
      sefCalls = []
      const sef = restoreSef({
        markRestored: async (stagingDir) => {
          sefCalls.push('mark')
          await fs.writeFile(path.join(stagingDir, 'sef.db-wal'), 'pending mark')
        },
      })

      const result = await restore(info.file, { sef })

      expect(result).toMatchObject({ ok: true, sef: 'failed' })
      expect(sefCalls).toEqual(['state', 'mark'])
      expect(await fs.readdir(sefDir)).toEqual([])
      expect(await fs.readdir(work)).toEqual([])
    }, 60000)

    it('restore: place fails -> Sef.Local started again, failure reported', async () => {
      const info = await backupWithSef()
      sefCalls = []
      const sef = restoreSef({
        place: async () => {
          sefCalls.push('place')
          throw new Error('EACCES')
        },
      })

      const result = await restore(info.file, { sef })

      expect(result).toMatchObject({ ok: true, sef: 'failed', sefError: 'EACCES' })
      expect(sefCalls).toEqual(['state', 'mark:true', 'stop', 'state:x', 'place', 'start'])
      expect(await fs.readdir(work)).toEqual([])
    }, 60000)

    it('restore: backup without sef.db -> none', async () => {
      const info = await backup()
      const result = await restore(info.file, { sef: restoreSef() })
      expect(result).toEqual({ ok: true, verify: ok, sef: 'none' })
      expect(sefCalls).toEqual([])
    }, 60000)

    it('restore failure before swap leaves sef untouched', async () => {
      const info = await backupWithSef()
      sql(db, "UPDATE ledger SET memo = 'current' WHERE id = 1")
      sefCalls = []

      const result = await restore(info.file, { spawn: killing('pg_restore'), sef: restoreSef() })

      expect(result.ok).toBe(false)
      expect(sefCalls).toEqual([])
      expect(await fs.readdir(sefDir)).toEqual([])
      expect(rows()).toBe('1:current,2:Ëndrra sh.p.k.')
    }, 60000)

    it('restore: api fails after swap -> rolled back, sef untouched', async () => {
      const info = await backupWithSef()
      sefCalls = []
      let starts = 0

      const result = await restore(info.file, {
        startApi: async () => {
          if (++starts === 1) throw new Error('migration failed')
        },
        sef: restoreSef(),
      })

      expect(result.ok).toBe(false)
      expect(sefCalls).toEqual([])
    }, 60000)

    it('old backup without sefIncluded still restores', async () => {
      const old = await backup()
      const manifest = await readManifest(old.file)
      expect(manifest).toEqual({ appVersion: '1.0.0', schemaVersion: APP_SCHEMA, createdAt: now.toISOString() })
      sql(db, 'DELETE FROM ledger')

      expect(await restore(old.file)).toEqual({ ok: true, verify: ok })
      expect(rows()).toBe('1:Fatura Çelik,2:Ëndrra sh.p.k.')
      sql(db, 'DELETE FROM ledger')
      expect(await restore(old.file, { sef: restoreSef() })).toEqual({ ok: true, verify: ok, sef: 'none' })
      expect(rows()).toBe('1:Fatura Çelik,2:Ëndrra sh.p.k.')
    }, 60000)

    const sefExe = process.env.PAKO_SEF_LOCAL_EXE

    const fakeSafeStorage = {
      isEncryptionAvailable: () => true,
      encryptString: (v: string) => Buffer.from(v, 'utf8'),
      decryptString: (b: Buffer) => b.toString('utf8'),
    }
    const sefMachine = async (name: string) => {
      const paths = resolvePaths(path.join(root, `${name} ${db}`))
      const plan = await prepareSefLocal(paths, {
        atkFile: 'atk.json',
        readAtk: async () => ({ applicationId: '1234', baseUrl: 'https://fiskalizimi-test.atk-ks.org' }),
        loadSecrets: () => loadOrCreateSefSecrets(paths, { safeStorage: fakeSafeStorage }),
        pathExists: async () => false,
        getFreePort,
        reservedPorts: [port],
        onKeysUnreadable: () => {},
        onConfigError: () => {},
        log: () => {},
      })
      const proc = new SefLocalProcess({ exePath: sefExe!, port: plan!.port, env: plan!.env! })
      return { paths, plan: plan!, proc }
    }

    it.skipIf(!sefExe)('real Sef.Local: fresh PC with an empty fiscal store gets the backup placed, not kept', async () => {
      const spawn = createLoggedSpawn(path.join(root, `logs ${db}`))
      const old = await sefMachine('old pc')
      const fresh = await sefMachine('fresh pc')
      try {
        await old.proc.start()
        await old.proc.waitHealthy(30000)
        const info = await createBackup({
          pgBinDir: pgBin,
          connection: connection(),
          destDir: dir,
          appVersion: '1.0.0',
          schemaVersion: APP_SCHEMA,
          now,
          sef: { workDir: work, snapshot: (to) => snapshotSef({ exe: sefExe!, dataDir: old.paths.sefDir, to, spawn }) },
        })
        expect(info.sefSnapshot).toBe('included')
        await old.proc.stop()

        await fresh.proc.start()
        await fresh.proc.waitHealthy(30000)
        const live = path.join(fresh.paths.sefDir, 'sef.db')
        expect(existsSync(live)).toBe(true)
        const steps: string[] = []

        const result = await restore(info.file, {
          sef: {
            liveState: async (exclusive) => {
              steps.push(exclusive ? 'state:x' : 'state')
              if (!exclusive && !existsSync(live)) return 'absent'
              const pristine = await checkSefPristine({ exe: sefExe!, dataDir: fresh.paths.sefDir, spawn, exclusive })
              return !existsSync(live) ? 'absent' : pristine ? 'pristine' : 'not-pristine'
            },
            stop: async () => void (steps.push('stop'), await fresh.proc.stop()),
            start: async () => {
              steps.push('start')
              await fresh.proc.start()
              await fresh.proc.waitHealthy(30000)
            },
            markRestored: (stagingDir) => markSefRestored({ exe: sefExe!, dataDir: stagingDir, spawn }),
            setAside: async () => void (steps.push('set-aside'), await setAsidePristineSefDb(fresh.paths.sefDir, new Date())),
            place: async (from) => void (steps.push('place'), await placeSefDb(from, fresh.paths.sefDir, new Date())),
          },
        })

        expect(result).toEqual({ ok: true, verify: ok, sef: 'restored-frozen' })
        expect(steps).toEqual(['state', 'stop', 'state:x', 'set-aside', 'place', 'start'])
        expect((await fs.readdir(fresh.paths.sefDir)).some((n) => /^sef\.db\.pristine-\d{8}-\d{6}$/.test(n))).toBe(true)
        expect((await fetch(`${fresh.plan.url}/healthz`)).status).toBe(200)
      } finally {
        await old.proc.stop().catch(() => {})
        await fresh.proc.stop().catch(() => {})
      }
    }, 120000)

    it.skipIf(!sefExe)('real Sef.Local: a leftover Sef.Local holding sef.lock -> kept with a warning, nothing moved', async () => {
      const spawn = createLoggedSpawn(path.join(root, `logs ${db}`))
      const old = await sefMachine('old pc')
      const fresh = await sefMachine('busy pc')
      try {
        await old.proc.start()
        await old.proc.waitHealthy(30000)
        const info = await createBackup({
          pgBinDir: pgBin,
          connection: connection(),
          destDir: dir,
          appVersion: '1.0.0',
          schemaVersion: APP_SCHEMA,
          now,
          sef: { workDir: work, snapshot: (to) => snapshotSef({ exe: sefExe!, dataDir: old.paths.sefDir, to, spawn }) },
        })
        await old.proc.stop()
        await fresh.proc.start()
        await fresh.proc.waitHealthy(30000)
        const live = path.join(fresh.paths.sefDir, 'sef.db')
        const before = (await fs.readdir(fresh.paths.sefDir)).sort()
        const steps: string[] = []

        const result = await restore(info.file, {
          sef: {
            liveState: async (exclusive) => {
              steps.push(exclusive ? 'state:x' : 'state')
              const pristine = await checkSefPristine({ exe: sefExe!, dataDir: fresh.paths.sefDir, spawn, exclusive })
              return !existsSync(live) ? 'absent' : pristine ? 'pristine' : 'not-pristine'
            },
            stop: async () => void steps.push('stop'),
            start: async () => void steps.push('start'),
            markRestored: (stagingDir) => markSefRestored({ exe: sefExe!, dataDir: stagingDir, spawn }),
            setAside: async () => void steps.push('set-aside'),
            place: async () => void steps.push('place'),
          },
        })

        expect(result).toMatchObject({ ok: true, sef: 'kept', sefReason: 'running' })
        if (result.ok) expect(result.sefWarning).toMatch(/code 75/)
        expect(steps).toEqual(['state', 'stop', 'state:x', 'start'])
        expect((await fs.readdir(fresh.paths.sefDir)).sort()).toEqual(before)
        expect((await fetch(`${fresh.plan.url}/healthz`)).status).toBe(200)
      } finally {
        await old.proc.stop().catch(() => {})
        await fresh.proc.stop().catch(() => {})
      }
    }, 120000)

    it('placeSefDb refuses to replace a live sef.db', async () => {
      await fs.writeFile(path.join(sefDir, 'sef.db'), LIVE_SEF_DB)
      const from = path.join(work, 'incoming.db')
      await fs.writeFile(from, SEF_DB)
      await expect(placeSefDb(from, sefDir, now)).rejects.toThrow(/already exists/)
      expect((await fs.readFile(path.join(sefDir, 'sef.db'))).equals(LIVE_SEF_DB)).toBe(true)
      expect((await fs.readdir(sefDir)).sort()).toEqual(['sef.db'])
      await fs.rm(from)
    })
  })

  it('ReadSchemaVersion_IsEmpty_WhenNoMigrationsTable', async () => {
    sql(db, 'DROP TABLE "__EFMigrationsHistory"')
    expect(await readSchemaVersion({ pgBinDir: pgBin, connection: connection(), workDir: work })).toBe('')
  })
})

describe('settleVerify', () => {
  const okResult = { ok: true as const, verify: { ok: true, failures: [] } }
  const broken = {
    ok: true as const,
    verify: { ok: false, failures: [{ companyId: 'a', reason: 'SequenceGap' }, { companyId: 'b', reason: 'EntryHashMismatch' }] },
  }
  function deps(keep: boolean) {
    const log: string[] = []
    return {
      log,
      d: {
        confirmKeep: async (n: number) => {
          log.push(`ask:${n}`)
          return keep
        },
        keep: async () => void log.push('drop-previous'),
        putBack: async () => void log.push('put-back'),
      },
    }
  }

  it('VerifyOk_NoDialog', async () => {
    const { d, log } = deps(true)
    expect(await settleVerify(okResult, d)).toBe(okResult)
    expect(log).toEqual([])
  })

  it('RestoreFailed_NoDialog', async () => {
    const { d, log } = deps(true)
    const failed = { ok: false as const, error: 'x' }
    expect(await settleVerify(failed, d)).toBe(failed)
    expect(log).toEqual([])
  })

  it('VerifyFailed_Keep_DropsPreviousAfterTheChoice', async () => {
    const { d, log } = deps(true)
    expect(await settleVerify(broken, d)).toBe(broken)
    expect(log).toEqual(['ask:2', 'drop-previous'])
  })

  it('VerifyFailed_PutBack_SwapsBack', async () => {
    const { d, log } = deps(false)
    const result = await settleVerify(broken, d)
    expect(result.ok).toBe(false)
    if (!result.ok) expect(result.error).toMatch(/previous data was put back/)
    expect(log).toEqual(['ask:2', 'put-back'])
  })

  it('VerifyFailed_PutBackFails_ReportsIt', async () => {
    const { d } = deps(false)
    d.putBack = async () => {
      throw new Error('rename failed')
    }
    const result = await settleVerify(broken, d)
    expect(result.ok).toBe(false)
    if (!result.ok) expect(result.error).toMatch(/rename failed/)
  })
})

describe('canRestore', () => {
  it('refuses a newer schema and accepts equal or older ones', () => {
    const m = (schemaVersion: string) => ({ appVersion: '2.0.0', schemaVersion, createdAt: now.toISOString() })
    expect(canRestore(m('20270101000000_Next'), '1.0.0', APP_SCHEMA)).toEqual({ ok: false, reason: 'newer-than-app' })
    expect(canRestore(m(APP_SCHEMA), '1.0.0', APP_SCHEMA)).toEqual({ ok: true })
    expect(canRestore(m('20250101000000_Old'), '1.0.0', APP_SCHEMA)).toEqual({ ok: true })
    expect(canRestore(m(''), '1.0.0', APP_SCHEMA)).toEqual({ ok: true })
  })
})

describe('retention', () => {
  let rdir = ''
  const day = 24 * 60 * 60 * 1000
  const at = new Date(2026, 10, 18, 12, 0, 0)

  beforeEach(async () => {
    rdir = await fs.mkdtemp(path.join(os.tmpdir(), 'pako-retention-'))
  })

  afterEach(async () => {
    await fs.rm(rdir, { recursive: true, force: true })
  })

  const touch = (name: string) => fs.writeFile(path.join(rdir, name), 'x')

  it('Retention_KeepsNewest_EvenWhenAllExpired', async () => {
    await touch('pako-20260101-020000.pako-backup')
    await touch('pako-20260201-020000.pako-backup')
    await touch('pako-20260301-020000-1.pako-backup')
    await touch('notes.txt')
    await touch('pako-20250101-020000.pako-backup.bak')
    await fs.mkdir(path.join(rdir, 'pako-20240101-020000.pako-backup'))

    const deleted = await applyRetention(rdir, 30, at)

    expect(deleted.map((f) => path.basename(f)).sort()).toEqual([
      'pako-20260101-020000.pako-backup',
      'pako-20260201-020000.pako-backup',
    ])
    expect((await fs.readdir(rdir)).sort()).toEqual([
      'notes.txt',
      'pako-20240101-020000.pako-backup',
      'pako-20250101-020000.pako-backup.bak',
      'pako-20260301-020000-1.pako-backup',
    ])
  })

  it('Retention_DeletesOnlyExpiredBackups', async () => {
    await touch('pako-20261001-020000.pako-backup')
    await touch('pako-20261110-020000.pako-backup')
    await touch('pako-20261117-020000.pako-backup')

    const deleted = await applyRetention(rdir, 30, at)

    expect(deleted.map((f) => path.basename(f))).toEqual(['pako-20261001-020000.pako-backup'])
    expect(await newestBackupAt(rdir)).toEqual(new Date(2026, 10, 17, 2, 0, 0))
  })

  it('Retention_UsesModifiedTime_ForRenamedBackups', async () => {
    await touch('pako-20261117-020000.pako-backup')
    await touch('my copy.pako-backup')
    await touch('pako-20260101-020000 (1).pako-backup')
    const old = new Date(at.getTime() - 90 * day)
    await fs.utimes(path.join(rdir, 'my copy.pako-backup'), old, old)
    await fs.utimes(path.join(rdir, 'pako-20260101-020000 (1).pako-backup'), old, old)

    const deleted = await applyRetention(rdir, 30, at)

    expect(deleted).toEqual([])
    expect((await fs.readdir(rdir)).sort()).toEqual([
      'my copy.pako-backup',
      'pako-20260101-020000 (1).pako-backup',
      'pako-20261117-020000.pako-backup',
    ])
  })

  it('Retention_NewestIsChosenAmongOwnBackupsOnly', async () => {
    await touch('pako-20260101-020000.pako-backup')
    await touch('pako-20260201-020000.pako-backup')
    await touch('my copy.pako-backup')

    const deleted = await applyRetention(rdir, 30, at)

    expect(deleted.map((f) => path.basename(f))).toEqual(['pako-20260101-020000.pako-backup'])
  })

  it.each([Number.NaN, 0, -3, 1.5, Number.POSITIVE_INFINITY])('Retention_InvalidDays_%s_DeletesNothing', async (days) => {
    await touch('pako-20250101-020000.pako-backup')
    await touch('pako-20250201-020000.pako-backup')
    await touch('pako-20250301-020000.pako-backup')

    expect(await applyRetention(rdir, days, at)).toEqual([])
    expect(await fs.readdir(rdir)).toHaveLength(3)
  })

  it('SweepStaleTemp_RemovesOldTempFiles_KeepsFreshOnesAndBackups', async () => {
    await touch('.pako-tmp-old.dump')
    await touch('.pako-tmp-old.zip')
    await touch('.pako-tmp-fresh.dump')
    await touch('pako-20250101-020000.pako-backup')
    await touch('.pako-other')
    const old = new Date(at.getTime() - 7 * 60 * 60 * 1000)
    const fresh = new Date(at.getTime() - 10 * 60 * 1000)
    for (const name of ['.pako-tmp-old.dump', '.pako-tmp-old.zip', 'pako-20250101-020000.pako-backup', '.pako-other']) {
      await fs.utimes(path.join(rdir, name), old, old)
    }
    await fs.utimes(path.join(rdir, '.pako-tmp-fresh.dump'), fresh, fresh)

    const removed = await sweepStaleTemp(rdir, at)

    expect(removed.map((f) => path.basename(f)).sort()).toEqual(['.pako-tmp-old.dump', '.pako-tmp-old.zip'])
    expect((await fs.readdir(rdir)).sort()).toEqual(['.pako-other', '.pako-tmp-fresh.dump', 'pako-20250101-020000.pako-backup'])
    expect(await sweepStaleTemp(path.join(rdir, 'missing'), at)).toEqual([])
  })

  it('NewestBackupAt_IsNull_WhenDirectoryMissing', async () => {
    expect(await newestBackupAt(path.join(rdir, 'missing'))).toBeNull()
    expect(await applyRetention(path.join(rdir, 'missing'), 30, at)).toEqual([])
  })
})
