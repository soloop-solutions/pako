import nodePath from 'node:path'
import type { AtkConfig } from './atkConfig'
import { defaultSpawn } from './spawn'
import type { HealthyChild } from './supervisor'
import { ChildExitError, type ChildLike, type SpawnFn } from './types'

export const ATK_TEST_HOST = 'fiskalizimi-test.atk-ks.org'

export function isAtkTestHost(url: string): boolean {
  return new URL(url).hostname.toLowerCase().replace(/\.+$/, '') === ATK_TEST_HOST
}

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
    ASPNETCORE_ENVIRONMENT: isAtkTestHost(input.atk.baseUrl) ? 'Staging' : 'Production',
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

  move(port: number): void {
    this.opts.port = port
    this.opts.env = { ...this.opts.env, ASPNETCORE_URLS: `http://127.0.0.1:${port}` }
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

export type SefCliFailure = 'running' | 'newer-schema' | 'usage' | 'failed'

const SEF_CLI_FAILURES: Record<number, SefCliFailure> = { 75: 'running', 78: 'newer-schema', 64: 'usage' }
const MAX_CLI_STDERR = 4096

export class SefCliError extends Error {
  constructor(
    message: string,
    readonly code: number | null,
    readonly reason: SefCliFailure,
    readonly stderr = '',
  ) {
    super(message)
    this.name = 'SefCliError'
  }
}

function runSefCli(exe: string, args: string[], spawn: SpawnFn): Promise<void> {
  const child = spawn(exe, args, { env: {}, cwd: nodePath.dirname(exe), inheritEnv: false })
  let stderr = ''
  child.stderr?.on('data', (chunk) => {
    if (stderr.length < MAX_CLI_STDERR) stderr += chunk.toString('utf8')
  })
  return new Promise((resolve, reject) => {
    child.on('error', reject)
    child.on('exit', (code) => {
      if (code === 0) return resolve()
      const detail = stderr.trim().slice(0, MAX_CLI_STDERR)
      const reason = (code !== null && SEF_CLI_FAILURES[code]) || 'failed'
      reject(new SefCliError(`Sef.Local ${args[0]} exited with code ${code}${detail ? `: ${detail}` : ''}`, code, reason, detail))
    })
  })
}

export function snapshotSef(ctx: { exe: string; dataDir: string; to: string; spawn?: SpawnFn }): Promise<void> {
  return runSefCli(ctx.exe, ['snapshot', '--data', ctx.dataDir, '--to', ctx.to], ctx.spawn ?? defaultSpawn)
}

export function markSefRestored(ctx: { exe: string; dataDir: string; spawn?: SpawnFn }): Promise<void> {
  return runSefCli(ctx.exe, ['mark-restored', '--data', ctx.dataDir], ctx.spawn ?? defaultSpawn)
}

export async function checkSefPristine(ctx: { exe: string; dataDir: string; spawn?: SpawnFn; exclusive?: boolean }): Promise<boolean> {
  try {
    await runSefCli(ctx.exe, ['is-pristine', '--data', ctx.dataDir, ...(ctx.exclusive ? ['--exclusive'] : [])], ctx.spawn ?? defaultSpawn)
    return true
  } catch (err) {
    if (err instanceof SefCliError && err.code === 1 && !err.stderr) return false
    throw err
  }
}
