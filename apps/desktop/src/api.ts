import nodePath from 'node:path'
import { ChildExitError, type ChildLike, type SpawnFn } from './types'
import { defaultSpawn } from './spawn'
import type { SyncSecrets } from './syncSecrets'

export interface ApiOptions {
  exePath: string
  port: number
  env: Record<string, string>
  spawn?: SpawnFn
  fetch?: (url: string) => Promise<{ status: number }>
  now?: () => number
  sleep?: (ms: number) => Promise<void>
}

export interface ApiEnvInput {
  port: number
  pgPort: number
  pgPassword: string
  jwtKey: string
  launchSecret: string
  dataDir: string
  // "Allow tills on this network": also listen on all interfaces on this port.
  tillPort?: number
  sef?: { url: string; token: string; atkApplicationId?: string }
  sync?: SyncSecrets
}

export function buildApiEnv(input: ApiEnvInput): Record<string, string> {
  const urls = [`http://127.0.0.1:${input.port}`]
  if (input.tillPort !== undefined) urls.push(`http://0.0.0.0:${input.tillPort}`)
  const env: Record<string, string> = {
    Desktop__Enabled: 'true',
    ConnectionStrings__Default: `Host=127.0.0.1;Port=${input.pgPort};Database=pako;Username=postgres;Password=${input.pgPassword}`,
    Jwt__Key: input.jwtKey,
    Desktop__LaunchSecret: input.launchSecret,
    Desktop__DataDirectory: input.dataDir,
    ASPNETCORE_URLS: urls.join(';'),
    Desktop__TillPort: String(input.tillPort ?? 0),
    ASPNETCORE_ENVIRONMENT: 'Production',
    Email__Mode: 'Log',
    Email__AppBaseUrl: `http://127.0.0.1:${input.port}`,
  }
  if (input.sef) {
    env.Sef__Mode = 'Local'
    env.Sef__BaseUrl = input.sef.url
    env.Sef__LocalToken = input.sef.token
    if (input.sef.atkApplicationId) env.ATK_APPLICATION_ID = input.sef.atkApplicationId
  }
  if (input.sync) {
    env.Sync__CloudUrl = input.sync.cloudUrl
    env.Sync__HomeId = input.sync.homeId
    env.Sync__HomeToken = input.sync.token
    env.Sync__LocalCompanyId = input.sync.localCompanyId
    env.Sync__CloudCompanyId = input.sync.cloudCompanyId
    env.Sync__PairedAt = input.sync.pairedAt
  }
  return env
}

export class ApiProcess {
  private readonly spawn: SpawnFn
  private readonly fetchFn: (url: string) => Promise<{ status: number }>
  private readonly now: () => number
  private readonly sleep: (ms: number) => Promise<void>
  private child: ChildLike | undefined
  private lastExitCode: number | null = null
  private exitCallbacks: ((code: number | null) => void)[] = []

  constructor(private readonly opts: ApiOptions) {
    this.spawn = opts.spawn ?? defaultSpawn
    this.fetchFn = opts.fetch ?? ((url) => fetch(url))
    this.now = opts.now ?? Date.now
    this.sleep = opts.sleep ?? ((ms) => new Promise((r) => setTimeout(r, ms)))
  }

  // The next start() uses these (turning tills on or off restarts the API with a new env).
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
    const child = this.spawn(this.opts.exePath, [], { env: this.opts.env, cwd: nodePath.dirname(this.opts.exePath) })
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
      if (!this.child) throw new ChildExitError(`API exited with code ${this.lastExitCode} before it became healthy`, this.lastExitCode)
      try {
        const res = await this.fetchFn(`${this.url}/healthz`)
        if (res.status === 200) return
      } catch {}
      if (this.now() >= deadline) {
        this.child?.kill('SIGKILL')
        throw new Error('API did not become healthy in time')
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
