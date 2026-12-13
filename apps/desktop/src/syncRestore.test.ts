import type { RestoreResult } from '@pako/shared'
import { describe, expect, it } from 'vitest'
import { settleVerify } from './backup'
import { markKeptRestore, type AfterRestoreFetch } from './syncRestore'

function recorder(status = 204) {
  const calls: { url: string; init: RequestInit }[] = []
  const fetch: AfterRestoreFetch = async (url, init) => {
    calls.push({ url, init })
    return { status }
  }
  return { calls, fetch }
}

const verified: RestoreResult = { ok: true, verify: { ok: true, failures: [] } }
const broken: RestoreResult = { ok: true, verify: { ok: false, failures: [{ companyId: 'c1', reason: 'EntryHashMismatch' }] } }

async function settleThenMark(restored: RestoreResult, keep: boolean) {
  const { calls, fetch } = recorder()
  const result = await settleVerify(restored, {
    confirmKeep: async () => keep,
    keep: async () => {},
    putBack: async () => {},
  })
  await markKeptRestore(result, { apiUrl: 'http://127.0.0.1:5248', launchSecret: 's3cret', fetch, log: () => {} })
  return calls
}

describe('markKeptRestore', () => {
  it('syncRestore: kept restore posts after-restore with the launch cookie', async () => {
    const calls = await settleThenMark(verified, true)
    expect(calls).toHaveLength(1)
    expect(calls[0]?.url).toBe('http://127.0.0.1:5248/api/desktop/sync/after-restore')
    expect(calls[0]?.init.method).toBe('POST')
    expect(calls[0]?.init.headers).toEqual({ Cookie: 'pako_launch=s3cret' })
  })

  it('syncRestore: broken chain kept by the user still posts after-restore', async () => {
    expect(await settleThenMark(broken, true)).toHaveLength(1)
  })

  it('syncRestore: not called after put-back', async () => {
    expect(await settleThenMark(broken, false)).toHaveLength(0)
  })

  it('syncRestore: not called after a failed restore', async () => {
    const { calls, fetch } = recorder()
    await markKeptRestore({ ok: false, error: 'no' }, { apiUrl: 'http://x', launchSecret: 's', fetch, log: () => {} })
    expect(calls).toHaveLength(0)
  })

  it('syncRestore: a refused or failed call is logged, never thrown', async () => {
    const logged: string[] = []
    await markKeptRestore(verified, { apiUrl: 'http://x', launchSecret: 's', fetch: recorder(403).fetch, log: (m) => logged.push(m) })
    await markKeptRestore(verified, {
      apiUrl: 'http://x',
      launchSecret: 's',
      fetch: async () => {
        throw new Error('down')
      },
      log: (m) => logged.push(m),
    })
    expect(logged).toEqual(['[sync] after-restore returned 403', '[sync] after-restore failed: down'])
  })
})
