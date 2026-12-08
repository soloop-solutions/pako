import nodePath from 'node:path'
import type { AtkConfig } from './atkConfig'
import { defaultSpawn } from './spawn'
import type { HealthyChild } from './supervisor'
import { ChildExitError, type ChildLike, type SpawnFn } from './types'

export const ATK_TEST_HOST = 'fiskalizimi-test.atk-ks.org'

export interface SefLocalOptions {
  exePath: string
  port: number
  env: Record<string, string>
  spawn?: SpawnFn
  fetch?: (url: string) => Promise<{ status: number }>
  now?: () => number
  sleep?: (ms: number) => Promise<void>
}

export interface SefLocalEnvInput {
  port: number
  dataDir: string
  token: string
  masterKey: string
  atk: AtkConfig
}

export function buildSefLocalEnv(input: SefLocalEnvInput): Record<string, string> {
  const env: Record<string, string> = {
    SEF_LOCAL_DATA: input.dataDir,
    SEF_LOCAL_TOKEN: input.token,
    SEF_KEY: input.masterKey,
    SEF_ATK_APPLICATION_ID: input.atk.applicationId,
    SEF_ATK_BASE_URL: input.atk.baseUrl,
    ASPNETCORE_URLS: `http://127.0.0.1:${input.port}`,
    ASPNETCORE_ENVIRONMENT: new URL(input.atk.baseUrl).hostname === ATK_TEST_HOST ? 'Staging' : 'Production',
  }
  if (input.atk.caRootPem) env.SEF_ATK_CA_ROOT_PEM = input.atk.caRootPem
  return env
}

export class SefLocalProcess implements HealthyChild {
  private readonly spawn: SpawnFn
  private readonly fetchFn: (url: string) => Promise<{ status: number }>
  private readonly now: () => number
  private readonly sleep: (ms: number) => Promise<void>
  private child: ChildLike | undefined
  private lastExitCode: number | null = null
  private exitCallbacks: ((code: number | null) => void)[] = []

  constructor(private readonly opts: SefLocalOptions) {
    this.spawn = opts.spawn ?? defaultSpawn
    this.fetchFn = opts.fetch ?? ((url) => fetch(url))
    this.now = opts.now ?? Date.now
    this.sleep = opts.sleep ?? ((ms) => new Promise((r) => setTimeout(r, ms)))
  }

  setEnv(env: Record<string, string>): void {
    this.opts.env = env
  }

  get url(): string {
    return `http://127.0.0.1:${this.opts.port}`
  }

  onExit(cb: (code: number | null) => void): void {
    this.exitCallbacks.push(cb)
  }

  async start(): Promise<void> {
    const child = this.spawn(this.opts.exePath, [], { env: this.opts.env, cwd: nodePath.dirname(this.opts.exePath), inheritEnv: false })
    this.child = child
    child.on('exit', (code) => {
      if (this.child === child) {
        this.child = undefined
        this.lastExitCode = code
      }
      for (const cb of this.exitCallbacks) cb(code)
    })
    child.on('error', () => {})
  }

  async waitHealthy(timeoutMs: number): Promise<void> {
    const deadline = this.now() + timeoutMs
    for (;;) {
      if (!this.child) throw new ChildExitError(`SEF exited with code ${this.lastExitCode} before it became healthy`, this.lastExitCode)
      try {
        const res = await this.fetchFn(`${this.url}/healthz`)
        if (res.status === 200) return
      } catch {}
      if (this.now() >= deadline) {
        this.child?.kill('SIGKILL')
        throw new Error('SEF did not become healthy in time')
      }
      await this.sleep(250)
    }
  }

  async stop(): Promise<void> {
    const child = this.child
    if (!child) return
    await new Promise<void>((resolve) => {
      child.on('exit', () => resolve())
      child.kill('SIGTERM')
    })
  }
}
