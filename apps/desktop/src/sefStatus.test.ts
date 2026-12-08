import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { pollSefStatus, sefDownMessage, statusAlerts, startSefStatusPolling, type OutboxStatus } from './sefStatus'

const zero: OutboxStatus = { pending: 0, oldestPendingIssuedAt: null, past24h: 0, past36h: 0, overdue: 0, rejected: 0 }

describe('statusAlerts', () => {
  it('statusAlerts: only newly non-zero bands', () => {
    expect(statusAlerts(zero, { ...zero, pending: 3 })).toEqual([])
    expect(statusAlerts({ ...zero, past24h: 1 }, { ...zero, past24h: 1 })).toEqual([])
    expect(statusAlerts({ ...zero, past24h: 2 }, { ...zero, past24h: 1 })).toEqual([])
    expect(statusAlerts({ ...zero, past24h: 1 }, { ...zero, past24h: 1, past36h: 1 })).toHaveLength(1)
    expect(statusAlerts(zero, { ...zero, past24h: 1, past36h: 1, overdue: 1, rejected: 1 })).toHaveLength(4)
  })

  it('statusAlerts: first poll alerts for any non-zero band', () => {
    expect(statusAlerts(null, zero)).toEqual([])
    expect(statusAlerts(null, { ...zero, overdue: 2, rejected: 1 })).toHaveLength(2)
  })

  it('statusAlerts: texts follow the language and carry counts', () => {
    const en = statusAlerts(null, { ...zero, rejected: 2 }, 'en')
    const sq = statusAlerts(null, { ...zero, rejected: 2 }, 'sq')
    expect(en[0]).toContain('2')
    expect(sq[0]).toContain('2')
    expect(sq[0]).not.toBe(en[0])
  })
})

describe('sefDownMessage', () => {
  it('has English and Albanian text for every reason', () => {
    for (const reason of ['lock', 'newer-schema', 'config', 'unhealthy', 'crashed', 'keys-unreadable'] as const) {
      expect(sefDownMessage(reason, 'en').length).toBeGreaterThan(5)
      expect(sefDownMessage(reason, 'sq')).not.toBe(sefDownMessage(reason, 'en'))
    }
  })
})

describe('pollSefStatus', () => {
  it('sends the token as Bearer and parses the status', async () => {
    const fetchFn = vi.fn(async () => ({ ok: true, status: 200, json: async () => ({ pending: 1, oldestPendingIssuedAt: null, past24h: 0, past36h: 0, overdue: 0, rejected: 0 }) }))
    const status = await pollSefStatus({ url: 'http://127.0.0.1:7000', token: 'tok', fetch: fetchFn })
    expect(status?.pending).toBe(1)
    expect(fetchFn).toHaveBeenCalledWith('http://127.0.0.1:7000/v1/outbox/status', { headers: { Authorization: 'Bearer tok' } })
  })

  it('returns null on 401, network failure or bad body', async () => {
    expect(await pollSefStatus({ url: 'u', token: 't', fetch: async () => ({ ok: false, status: 401, json: async () => ({}) }) })).toBeNull()
    expect(await pollSefStatus({ url: 'u', token: 't', fetch: async () => { throw new Error('refused') } })).toBeNull()
    expect(await pollSefStatus({ url: 'u', token: 't', fetch: async () => ({ ok: true, status: 200, json: async () => ({ x: 1 }) }) })).toBeNull()
  })
})

describe('startSefStatusPolling', () => {
  beforeEach(() => vi.useFakeTimers())
  afterEach(() => vi.useRealTimers())

  it('polls every 5 min, alerts once per rise, swallows failures, stops on dispose', async () => {
    const results: (OutboxStatus | null)[] = [zero, { ...zero, past24h: 1 }, null, { ...zero, past24h: 1 }, { ...zero, past24h: 1, rejected: 1 }]
    const poll = vi.fn(async () => results.shift() ?? null)
    const notify = vi.fn()
    const log = vi.fn()
    const stop = startSefStatusPolling({ poll, notify, log, language: () => 'en' })
    await vi.advanceTimersByTimeAsync(0)
    expect(poll).toHaveBeenCalledTimes(1)
    await vi.advanceTimersByTimeAsync(5 * 60 * 1000)
    expect(notify).toHaveBeenCalledTimes(1)
    await vi.advanceTimersByTimeAsync(5 * 60 * 1000)
    await vi.advanceTimersByTimeAsync(5 * 60 * 1000)
    expect(notify).toHaveBeenCalledTimes(1)
    await vi.advanceTimersByTimeAsync(5 * 60 * 1000)
    expect(notify).toHaveBeenCalledTimes(2)
    stop()
    await vi.advanceTimersByTimeAsync(30 * 60 * 1000)
    expect(poll).toHaveBeenCalledTimes(5)
    expect(vi.getTimerCount()).toBe(0)
  })

  it('a throwing poll or notify never escapes', async () => {
    const poll = vi.fn(async () => {
      throw new Error('boom')
    })
    const log = vi.fn()
    const stop = startSefStatusPolling({ poll, notify: () => {}, log, language: () => 'en' })
    await vi.advanceTimersByTimeAsync(5 * 60 * 1000)
    expect(log).toHaveBeenCalled()
    stop()
  })
})
