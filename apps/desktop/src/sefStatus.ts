export interface OutboxStatus {
  pending: number
  oldestPendingIssuedAt: string | null
  past24h: number
  past36h: number
  overdue: number
  rejected: number
}

export type SefLanguage = 'en' | 'sq'

export type SefMessageReason = 'lock' | 'newer-schema' | 'config' | 'unhealthy' | 'crashed' | 'keys-unreadable'

export const SEF_POLL_INTERVAL_MS = 5 * 60 * 1000

type Band = 'past24h' | 'past36h' | 'overdue' | 'rejected'

const BANDS: Band[] = ['past24h', 'past36h', 'overdue', 'rejected']

const BAND_TEXT: Record<SefLanguage, Record<Band, (n: number) => string>> = {
  en: {
    past24h: (n) => `${n} fiscal coupon(s) have waited over 24 hours to be sent to ATK. Connect this PC to the internet.`,
    past36h: (n) => `${n} fiscal coupon(s) have waited over 36 hours to be sent to ATK. The 48 hour limit is close.`,
    overdue: (n) => `${n} fiscal coupon(s) passed the 48 hour limit and were not sent to ATK.`,
    rejected: (n) => `ATK rejected ${n} fiscal coupon(s). Open PAKO to review them.`,
  },
  sq: {
    past24h: (n) => `${n} kupona fiskale presin mbi 24 ore per t'u derguar te ATK. Lidhe kompjuterin me internetin.`,
    past36h: (n) => `${n} kupona fiskale presin mbi 36 ore per t'u derguar te ATK. Afati prej 48 oresh po afrohet.`,
    overdue: (n) => `${n} kupona fiskale e kaluan afatin prej 48 oresh dhe nuk u derguan te ATK.`,
    rejected: (n) => `ATK refuzoi ${n} kupona fiskale. Hape PAKO per t'i shqyrtuar.`,
  },
}

const DOWN_TEXT: Record<SefLanguage, Record<SefMessageReason, string>> = {
  en: {
    lock: 'The fiscal service is already running in another PAKO window or process. Close it and restart PAKO. Sales cannot be fiscalised until then.',
    'newer-schema': 'The fiscal data on this PC was created by a newer version of PAKO. Install the current version. Sales cannot be fiscalised until then.',
    config: 'The fiscal service has a bad configuration. Check the ATK settings and restart PAKO. Sales cannot be fiscalised until then.',
    unhealthy: 'The fiscal service did not start. Sales cannot be fiscalised until it is running. Restart PAKO or check the logs.',
    crashed: 'The fiscal service keeps stopping. Sales cannot be fiscalised until it is running. Restart PAKO or check the logs.',
    'keys-unreadable': 'The fiscal keys of this PC cannot be read, so they were replaced. Re-onboard this PC with ATK before issuing fiscal coupons.',
  },
  sq: {
    lock: 'Sherbimi fiskal po punon tashme ne nje dritare ose proces tjeter te PAKO. Mbylle dhe rinise PAKO. Shitjet nuk fiskalizohen deri atehere.',
    'newer-schema': 'Te dhenat fiskale ne kete kompjuter jane krijuar nga nje version me i ri i PAKO. Instalo versionin aktual. Shitjet nuk fiskalizohen deri atehere.',
    config: 'Sherbimi fiskal ka konfigurim te gabuar. Kontrollo cilesimet e ATK dhe rinise PAKO. Shitjet nuk fiskalizohen deri atehere.',
    unhealthy: 'Sherbimi fiskal nuk u nis. Shitjet nuk fiskalizohen deri sa te punoje. Rinise PAKO ose kontrollo regjistrat.',
    crashed: 'Sherbimi fiskal vazhdon te ndalet. Shitjet nuk fiskalizohen deri sa te punoje. Rinise PAKO ose kontrollo regjistrat.',
    'keys-unreadable': 'Çelesat fiskale te ketij kompjuteri nuk lexohen, prandaj u zevendesuan. Regjistroje kompjuterin perseri te ATK para se te leshosh kuponë fiskale.',
  },
}

export function sefDownMessage(reason: SefMessageReason, language: SefLanguage): string {
  return DOWN_TEXT[language][reason]
}

export function statusAlerts(prev: OutboxStatus | null, next: OutboxStatus, language: SefLanguage = 'en'): string[] {
  const texts: string[] = []
  for (const band of BANDS) {
    const before = prev?.[band] ?? 0
    if (before === 0 && next[band] > 0) texts.push(BAND_TEXT[language][band](next[band]))
  }
  return texts
}

function isStatus(value: unknown): value is OutboxStatus {
  if (typeof value !== 'object' || value === null) return false
  const v = value as Record<string, unknown>
  return ['pending', 'past24h', 'past36h', 'overdue', 'rejected'].every((k) => typeof v[k] === 'number')
}

export interface PollDeps {
  url: string
  token: string
  fetch?: (url: string, init: { headers: Record<string, string> }) => Promise<{ ok: boolean; status: number; json(): Promise<unknown> }>
}

export async function pollSefStatus(deps: PollDeps): Promise<OutboxStatus | null> {
  const fetchFn = deps.fetch ?? ((url, init) => fetch(url, init))
  try {
    const res = await fetchFn(`${deps.url}/v1/outbox/status`, { headers: { Authorization: `Bearer ${deps.token}` } })
    if (!res.ok) return null
    const body = await res.json()
    return isStatus(body) ? body : null
  } catch {
    return null
  }
}

export interface PollingDeps {
  poll: () => Promise<OutboxStatus | null>
  notify: (text: string) => void
  log: (message: string) => void
  language: () => SefLanguage
  intervalMs?: number
}

export function startSefStatusPolling(deps: PollingDeps): () => void {
  let prev: OutboxStatus | null = null
  let stopped = false
  const tick = async () => {
    try {
      const next = await deps.poll()
      if (stopped || !next) return
      for (const text of statusAlerts(prev, next, deps.language())) deps.notify(text)
      prev = next
    } catch (err) {
      deps.log(`sef status poll failed: ${err instanceof Error ? err.message : String(err)}`)
    }
  }
  void tick()
  const timer = setInterval(() => void tick(), deps.intervalMs ?? SEF_POLL_INTERVAL_MS)
  timer.unref()
  return () => {
    stopped = true
    clearInterval(timer)
  }
}
