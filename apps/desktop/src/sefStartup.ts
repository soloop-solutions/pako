import { randomBytes as nodeRandomBytes } from 'node:crypto'
import { mkdir } from 'node:fs/promises'
import nodePath from 'node:path'
import type { AtkConfig } from './atkConfig'
import type { DesktopPaths } from './paths'
import { buildSefLocalEnv } from './sefLocal'
import type { SefSecretsResult } from './sefSecrets'

export interface SefStartupDeps {
  atkFile: string
  readAtk: (file: string) => Promise<AtkConfig | null>
  loadSecrets: () => Promise<SefSecretsResult>
  pathExists: (path: string) => Promise<boolean>
  getFreePort: () => Promise<number>
  reservedPorts: number[]
  onKeysUnreadable: () => void
  onConfigError: (message: string) => void
  log: (message: string) => void
  ensureDir?: (path: string) => Promise<void>
  randomBytes?: (n: number) => Buffer
}

export interface SefLocalPlan {
  port: number
  url: string
  token: string
  env: Record<string, string> | null
  dead?: 'config' | 'encryption' | 'unhealthy'
}

const UNREACHABLE_PORT = 1

function sessionToken(randomBytes: (n: number) => Buffer): string {
  return `sef_${randomBytes(16).toString('hex')}_${randomBytes(32).toString('base64url')}`
}

export async function prepareSefLocal(paths: DesktopPaths, deps: SefStartupDeps): Promise<SefLocalPlan | null> {
  const randomBytes = deps.randomBytes ?? nodeRandomBytes
  let atk: AtkConfig | null
  let configError: string | null = null
  try {
    atk = await deps.readAtk(deps.atkFile)
  } catch (err) {
    configError = err instanceof Error ? err.message : String(err)
    atk = null
    deps.log(`fiscal config is invalid, Sef.Local cannot start: ${configError}`)
    deps.onConfigError(configError)
  }
  if (!atk && configError === null) return null

  let port = UNREACHABLE_PORT
  try {
    port = await deps.getFreePort()
    while (deps.reservedPorts.includes(port)) port = await deps.getFreePort()
  } catch (err) {
    port = UNREACHABLE_PORT
    deps.log(`could not choose a port for Sef.Local: ${err instanceof Error ? err.message : String(err)}`)
  }
  const dead = (reason: NonNullable<SefLocalPlan['dead']>, token: string): SefLocalPlan => ({
    port,
    url: `http://127.0.0.1:${port}`,
    token,
    env: null,
    dead: reason,
  })

  let secrets: SefSecretsResult
  try {
    secrets = await deps.loadSecrets()
  } catch (err) {
    deps.log(`Sef.Local secrets failed: ${err instanceof Error ? err.message : String(err)}`)
    return dead(configError !== null ? 'config' : 'unhealthy', sessionToken(randomBytes))
  }
  if (!secrets.ok) {
    deps.log(`Sef.Local cannot start: ${secrets.reason}`)
    return dead(configError !== null ? 'config' : 'encryption', sessionToken(randomBytes))
  }
  if (!atk) return dead('config', secrets.token)
  if (secrets.created && (await deps.pathExists(nodePath.join(paths.sefDir, 'sef.db')))) deps.onKeysUnreadable()
  try {
    await (deps.ensureDir ?? ((p) => mkdir(p, { recursive: true }).then(() => undefined)))(paths.sefDir)
  } catch (err) {
    deps.log(`Sef.Local data directory failed: ${err instanceof Error ? err.message : String(err)}`)
    return dead('unhealthy', secrets.token)
  }
  if (port === UNREACHABLE_PORT) return dead('unhealthy', secrets.token)
  return {
    port,
    url: `http://127.0.0.1:${port}`,
    token: secrets.token,
    env: buildSefLocalEnv({ port, dataDir: paths.sefDir, token: secrets.token, masterKey: secrets.masterKey, atk }),
  }
}
