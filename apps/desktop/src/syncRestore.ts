import type { RestoreResult } from '@pako/shared'
import { LAUNCH_COOKIE_NAME } from './navPolicy'

export type AfterRestoreFetch = (url: string, init: RequestInit) => Promise<{ status: number }>

export interface AfterRestoreDeps {
  apiUrl: string
  launchSecret: string
  fetch?: AfterRestoreFetch
  log?: (message: string) => void
}

export async function markKeptRestore(result: RestoreResult, deps: AfterRestoreDeps): Promise<void> {
  if (!result.ok) return
  const log = deps.log ?? ((message: string) => console.error(message))
  try {
    const res = await (deps.fetch ?? fetch)(`${deps.apiUrl}/api/desktop/sync/after-restore`, {
      method: 'POST',
      headers: { Cookie: `${LAUNCH_COOKIE_NAME}=${deps.launchSecret}` },
    })
    if (res.status !== 204) log(`[sync] after-restore returned ${res.status}`)
  } catch (err) {
    log(`[sync] after-restore failed: ${err instanceof Error ? err.message : String(err)}`)
  }
}
