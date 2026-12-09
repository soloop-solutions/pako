import { ChildExitError } from './types'

export interface ManagedChild {
  start(): Promise<void>
  stop(): Promise<void>
  onExit(cb: (code: number | null) => void): void
}

export interface HealthyChild extends ManagedChild {
  url: string
  waitHealthy(timeoutMs: number): Promise<void>
}

export interface ChildExitedEvent {
  name: 'pg' | 'api'
  code: number | null
}

export type SefDownReason = 'lock' | 'newer-schema' | 'config' | 'unhealthy' | 'crashed'

export interface SefDownEvent {
  reason: SefDownReason
  message: string
}

const HEALTH_TIMEOUT_MS = 60000
const SEF_RESTART_DELAYS_MS = [2000, 4000, 8000, 16000, 32000]
const SEF_HEALTHY_RESET_MS = 10 * 60 * 1000
const SEF_FATAL_EXIT_REASONS: Record<number, SefDownReason> = { 75: 'lock', 78: 'newer-schema', 64: 'config' }

export const NEWER_SCHEMA_EXIT_CODE = 78

export type StartStage = 'pg' | 'api-start' | 'api-health' | 'api-newer-schema'

export class StartError extends Error {
  constructor(
    readonly stage: StartStage,
    message: string,
  ) {
    super(message)
    this.name = 'StartError'
  }

  static async tag(stage: StartStage, fn: () => Promise<void>): Promise<void> {
    try {
      await fn()
    } catch (err) {
      throw new StartError(stage, err instanceof Error ? err.message : String(err))
    }
  }
}

export class Supervisor {
  private stopping = false
  private started = false
  private apiPaused = false
  private restarts = { pg: 0, api: 0 }
  private listeners: ((e: ChildExitedEvent) => void)[] = []
  private sefListeners: ((e: SefDownEvent) => void)[] = []
  private sefFailures = 0
  private sefHealthySince: number | null = null
  private sefRecovering = false
  private sefDead = false
  private sefPaused = false
  private sefEpoch = 0
  private readonly sleep: (ms: number) => Promise<void>
  private readonly now: () => number

  constructor(
    private readonly deps: {
      pg: ManagedChild
      api: HealthyChild
      sef?: HealthyChild
      beforeSefRestart?: () => Promise<void>
      sleep?: (ms: number) => Promise<void>
      now?: () => number
    },
  ) {
    this.sleep = deps.sleep ?? ((ms) => new Promise((r) => setTimeout(r, ms)))
    this.now = deps.now ?? Date.now
    deps.pg.onExit((code) => void this.handleExit('pg', code))
    deps.api.onExit((code) => void this.handleExit('api', code))
    deps.sef?.onExit((code) => void this.handleSefExit(code))
  }

  on(event: 'child-exited', cb: (e: ChildExitedEvent) => void): void
  on(event: 'sef-down', cb: (e: SefDownEvent) => void): void
  on(event: 'child-exited' | 'sef-down', cb: ((e: ChildExitedEvent) => void) | ((e: SefDownEvent) => void)): void {
    if (event === 'sef-down') this.sefListeners.push(cb as (e: SefDownEvent) => void)
    else this.listeners.push(cb as (e: ChildExitedEvent) => void)
  }

  async startAll(): Promise<{ apiUrl: string }> {
    this.stopping = false
    this.started = false
    this.sefFailures = 0
    this.sefHealthySince = null
    this.sefRecovering = false
    this.sefDead = false
    this.sefPaused = false
    await StartError.tag('pg', () => this.deps.pg.start())
    await this.startSef()
    await StartError.tag('api-start', () => this.deps.api.start())
    try {
      await this.deps.api.waitHealthy(HEALTH_TIMEOUT_MS)
    } catch (err) {
      const newer = err instanceof ChildExitError && err.code === NEWER_SCHEMA_EXIT_CODE
      throw new StartError(newer ? 'api-newer-schema' : 'api-health', err instanceof Error ? err.message : String(err))
    }
    this.started = true
    return { apiUrl: this.deps.api.url }
  }

  private async startSef(): Promise<boolean> {
    const sef = this.deps.sef
    if (!sef) return false
    try {
      await sef.start()
      await sef.waitHealthy(HEALTH_TIMEOUT_MS)
      this.sefHealthySince = this.now()
      return true
    } catch (err) {
      this.markSefDown(err)
      return false
    }
  }

  private markSefDown(err: unknown, fallback: SefDownReason = 'unhealthy'): void {
    const code = err instanceof ChildExitError ? err.code : null
    const reason = (code !== null && SEF_FATAL_EXIT_REASONS[code]) || fallback
    this.emitSefDown({ reason, message: err instanceof Error ? err.message : String(err) })
  }

  private emitSefDown(e: SefDownEvent): void {
    if (this.sefDead) return
    this.sefDead = true
    for (const cb of this.sefListeners) cb(e)
  }

  private async handleSefExit(code: number | null): Promise<void> {
    if (this.stopping || this.sefPaused || this.sefDead || this.sefRecovering) return
    if (!this.started && this.sefHealthySince === null) return
    const fatal = code !== null ? SEF_FATAL_EXIT_REASONS[code] : undefined
    if (fatal) {
      this.emitSefDown({ reason: fatal, message: `SEF exited with code ${code}` })
      return
    }
    if (this.sefHealthySince !== null && this.now() - this.sefHealthySince >= SEF_HEALTHY_RESET_MS) this.sefFailures = 0
    this.sefHealthySince = null
    this.sefRecovering = true
    const epoch = this.sefEpoch
    try {
      for (;;) {
        if (this.stopping || this.sefPaused || this.sefEpoch !== epoch) return
        if (this.sefFailures >= SEF_RESTART_DELAYS_MS.length) {
          this.emitSefDown({ reason: 'crashed', message: `SEF stopped unexpectedly (last exit code ${code})` })
          return
        }
        await this.sleep(SEF_RESTART_DELAYS_MS[this.sefFailures]!)
        if (this.stopping || this.sefPaused || this.sefEpoch !== epoch) return
        this.sefFailures++
        try {
          await this.deps.beforeSefRestart?.()
          if (this.stopping || this.sefPaused || this.sefEpoch !== epoch) return
          await this.deps.sef!.start()
          await this.deps.sef!.waitHealthy(HEALTH_TIMEOUT_MS)
          this.sefHealthySince = this.now()
          return
        } catch (err) {
          const exit = err instanceof ChildExitError && err.code !== null ? SEF_FATAL_EXIT_REASONS[err.code] : undefined
          if (exit) {
            this.markSefDown(err)
            return
          }
        }
      }
    } finally {
      if (this.sefEpoch === epoch) this.sefRecovering = false
    }
  }

  async pauseSef(): Promise<void> {
    if (!this.deps.sef) return
    this.sefPaused = true
    this.sefEpoch++
    await this.deps.sef.stop()
  }

  async resumeSef(): Promise<boolean> {
    if (!this.deps.sef) return false
    this.sefPaused = false
    this.sefDead = false
    this.sefFailures = 0
    this.sefHealthySince = null
    this.sefRecovering = true
    try {
      return await this.startSef()
    } finally {
      this.sefRecovering = false
    }
  }

  async stopApi(): Promise<void> {
    this.apiPaused = true
    await this.deps.api.stop()
  }

  async startApi(): Promise<void> {
    this.apiPaused = true
    await this.deps.api.start()
    await this.deps.api.waitHealthy(HEALTH_TIMEOUT_MS)
    this.apiPaused = false
  }

  async stopAll(): Promise<void> {
    this.stopping = true
    let first: unknown
    let failed = false
    try {
      await this.deps.api.stop()
    } catch (err) {
      failed = true
      first = err
    }
    try {
      await this.deps.sef?.stop()
    } catch (err) {
      if (!failed) {
        failed = true
        first = err
      }
    }
    try {
      await this.deps.pg.stop()
    } catch (err) {
      if (!failed) {
        failed = true
        first = err
      }
    }
    if (failed) throw first
  }

  private async handleExit(name: 'pg' | 'api', code: number | null): Promise<void> {
    if (!this.started || this.stopping || (name === 'api' && this.apiPaused)) return
    if (this.restarts[name] >= 1) {
      this.emit({ name, code })
      return
    }
    this.restarts[name]++
    try {
      await this.deps[name].start()
      if (name === 'api') await this.deps.api.waitHealthy(HEALTH_TIMEOUT_MS)
    } catch {
      this.emit({ name, code })
    }
  }

  private emit(e: ChildExitedEvent): void {
    for (const cb of this.listeners) cb(e)
  }
}
