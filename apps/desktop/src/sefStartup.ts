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
}

export interface SefLocalPlan {
  port: number
  url: string
  token: string
  env: Record<string, string>
}

export async function prepareSefLocal(paths: DesktopPaths, deps: SefStartupDeps): Promise<SefLocalPlan | null> {
  let atk: AtkConfig | null
  try {
    atk = await deps.readAtk(deps.atkFile)
  } catch (err) {
    const message = err instanceof Error ? err.message : String(err)
    deps.log(`fiscal config is invalid, Sef.Local is off: ${message}`)
    deps.onConfigError(message)
    return null
  }
  if (!atk) return null
  const secrets = await deps.loadSecrets()
  if (!secrets.ok) {
    deps.log(`Sef.Local is off: ${secrets.reason}`)
    return null
  }
  if (secrets.created && (await deps.pathExists(nodePath.join(paths.sefDir, 'sef.db')))) deps.onKeysUnreadable()
  await (deps.ensureDir ?? ((p) => mkdir(p, { recursive: true }).then(() => undefined)))(paths.sefDir)
  let port = await deps.getFreePort()
  while (deps.reservedPorts.includes(port)) port = await deps.getFreePort()
  return {
    port,
    url: `http://127.0.0.1:${port}`,
    token: secrets.token,
    env: buildSefLocalEnv({ port, dataDir: paths.sefDir, token: secrets.token, masterKey: secrets.masterKey, atk }),
  }
}
