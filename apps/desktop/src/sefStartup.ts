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
  const dead = (reason: NonNullable<SefLocalPlan['dead']>): SefLocalPlan => ({
    port: UNREACHABLE_PORT,
    url: `http://127.0.0.1:${UNREACHABLE_PORT}`,
    token: sessionToken(randomBytes),
    env: null,
    dead: reason,
  })
  const configDead = (message: string): SefLocalPlan => {
    deps.log(`fiscal config is invalid, Sef.Local cannot start: ${message}`)
    deps.onConfigError(message)
    return dead('config')
  }

  let atk: AtkConfig | null
  try {
    atk = await deps.readAtk(deps.atkFile)
  } catch (err) {
    return configDead(err instanceof Error ? err.message : String(err))
  }
  if (!atk) {
    const existing = await firstExisting([nodePath.join(paths.sefDir, 'sef.db'), paths.sefSecretsFile], deps.pathExists)
    if (existing === null) return null
    return configDead(`${deps.atkFile} is missing but this PC already holds fiscal data (${existing})`)
  }

  let secrets: SefSecretsResult
  try {
    secrets = await deps.loadSecrets()
  } catch (err) {
    deps.log(`Sef.Local secrets failed: ${err instanceof Error ? err.message : String(err)}`)
    return dead('unhealthy')
  }
  if (!secrets.ok) {
    deps.log(`Sef.Local cannot start: ${secrets.reason}`)
    return dead('encryption')
  }
  if (secrets.created && (await deps.pathExists(nodePath.join(paths.sefDir, 'sef.db')))) deps.onKeysUnreadable()
  try {
    await (deps.ensureDir ?? ((p) => mkdir(p, { recursive: true }).then(() => undefined)))(paths.sefDir)
  } catch (err) {
    deps.log(`Sef.Local data directory failed: ${err instanceof Error ? err.message : String(err)}`)
    return dead('unhealthy')
  }
  let port: number
  try {
    port = await freePortExcept(deps.getFreePort, deps.reservedPorts)
  } catch (err) {
    deps.log(`could not choose a port for Sef.Local: ${err instanceof Error ? err.message : String(err)}`)
    return dead('unhealthy')
  }
  return {
    port,
    url: `http://127.0.0.1:${port}`,
    token: secrets.token,
    env: buildSefLocalEnv({ port, dataDir: paths.sefDir, token: secrets.token, masterKey: secrets.masterKey, atk }),
  }
}

export async function sefPortForRestart(
  current: number,
  deps: { isPortFree: (port: number) => Promise<boolean>; getFreePort: () => Promise<number>; reservedPorts: number[] },
): Promise<number> {
  if (await deps.isPortFree(current)) return current
  return freePortExcept(deps.getFreePort, [...deps.reservedPorts, current])
}

async function firstExisting(candidates: string[], pathExists: (path: string) => Promise<boolean>): Promise<string | null> {
  for (const candidate of candidates) {
    if (await pathExists(candidate)) return candidate
  }
  return null
}

async function freePortExcept(getFreePort: () => Promise<number>, reserved: number[]): Promise<number> {
  let port = await getFreePort()
  while (reserved.includes(port)) port = await getFreePort()
  return port
}
