export interface OutboxStatus {
  pending: number
  oldestPendingIssuedAt: string | null
  past24h: number
  past36h: number
  overdue: number
  rejected: number
}

export type SefLanguage = 'en' | 'sq'

export type SefMessageReason =
  | 'lock'
  | 'newer-schema'
  | 'config'
  | 'unhealthy'
  | 'crashed'
  | 'keys-unreadable'
  | 'encryption'
  | 'restored-frozen'
  | 'snapshot-failed'
  | 'restore-sef-failed'
  | 'restore-sef-unchecked'
  | 'restore-sef-running'
  | 'restore-sef-kept'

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
    past24h: (n) => `${n} kupona fiskalë presin mbi 24 orë për t'u dërguar te ATK. Lidheni kompjuterin me internetin.`,
    past36h: (n) => `${n} kupona fiskalë presin mbi 36 orë për t'u dërguar te ATK. Afati prej 48 orësh po afrohet.`,
    overdue: (n) => `${n} kupona fiskalë e kaluan afatin prej 48 orësh dhe nuk u dërguan te ATK.`,
    rejected: (n) => `ATK refuzoi ${n} kupona fiskalë. Hapni PAKO për t'i shqyrtuar.`,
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
    encryption: 'Secure key storage is not available on this PC, so the fiscal service cannot start. Sales cannot be fiscalised until then.',
    'restored-frozen': 'Tills from the backup were restored frozen: onboard them under a new till number to keep selling.',
    'snapshot-failed': 'The backup was saved without the fiscal data of this PC, so it is not complete. Check the logs and make a new backup.',
    'restore-sef-failed': 'The data was restored, but the fiscal data from the backup could not be put in place. If this PC had an empty fiscal store, it was set aside and a new empty one is used, so tills must be onboarded again. Check the logs.',
    'restore-sef-unchecked': 'The data was restored, but PAKO could not check whether the fiscal data on this PC is empty, so it was kept and the fiscal data from the backup was not put in place. Check the logs.',
    'restore-sef-running': 'The data was restored, but the fiscal service of this PC is still running, so the fiscal data from the backup was not put in place. Close it and restore again.',
    'restore-sef-kept': 'The data was restored. The fiscal data of the backup was not restored because this PC already has fiscal data.',
  },
  sq: {
    lock: 'Shërbimi fiskal po punon tashmë në një dritare ose proces tjetër të PAKO. Mbyllni dhe rinisni PAKO. Shitjet nuk fiskalizohen deri atëherë.',
    'newer-schema': 'Të dhënat fiskale në këtë kompjuter janë krijuar nga një version më i ri i PAKO. Instaloni versionin aktual. Shitjet nuk fiskalizohen deri atëherë.',
    config: 'Shërbimi fiskal ka konfigurim të gabuar. Kontrolloni cilësimet e ATK dhe rinisni PAKO. Shitjet nuk fiskalizohen deri atëherë.',
    unhealthy: 'Shërbimi fiskal nuk u nis. Shitjet nuk fiskalizohen derisa të punojë. Rinisni PAKO ose kontrolloni regjistrat.',
    crashed: 'Shërbimi fiskal vazhdon të ndalet. Shitjet nuk fiskalizohen derisa të punojë. Rinisni PAKO ose kontrolloni regjistrat.',
    'keys-unreadable': 'Çelësat fiskalë të këtij kompjuteri nuk lexohen, prandaj u zëvendësuan. Regjistrojeni kompjuterin përsëri te ATK para se të lëshoni kupona fiskalë.',
    encryption: 'Ruajtja e sigurt e çelësave nuk është e disponueshme në këtë kompjuter, ndaj shërbimi fiskal nuk mund të niset. Shitjet nuk fiskalizohen deri atëherë.',
    'restored-frozen': 'Arkat nga kopja rezervë u rikthyen të ngrira: regjistrojini me një numër të ri arke që të vazhdoni shitjen.',
    'snapshot-failed': 'Kopja rezervë u ruajt pa të dhënat fiskale të këtij kompjuteri, prandaj nuk është e plotë. Kontrolloni regjistrat dhe bëni një kopje të re rezervë.',
    'restore-sef-failed': 'Të dhënat u rikthyen, por të dhënat fiskale nga kopja rezervë nuk u vendosën. Nëse ky kompjuter kishte të dhëna fiskale bosh, ato u vendosën mënjanë dhe përdoren të dhëna të reja bosh, prandaj arkat duhet të regjistrohen përsëri. Kontrolloni regjistrat.',
    'restore-sef-unchecked': 'Të dhënat u rikthyen, por PAKO nuk mundi të kontrollojë nëse të dhënat fiskale në këtë kompjuter janë bosh, prandaj ato u ruajtën dhe të dhënat fiskale nga kopja rezervë nuk u vendosën. Kontrolloni regjistrat.',
    'restore-sef-running': 'Të dhënat u rikthyen, por shërbimi fiskal i këtij kompjuteri po punon ende, prandaj të dhënat fiskale nga kopja rezervë nuk u vendosën. Mbylleni dhe bëni rikthimin përsëri.',
    'restore-sef-kept': 'Të dhënat u rikthyen. Të dhënat fiskale të kopjes rezervë nuk u rikthyen, sepse ky kompjuter ka tashmë të dhëna fiskale.',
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

export type PollResult = OutboxStatus | { error: string }

export interface PollDeps {
  url: string
  token: string
  fetch?: (url: string, init: { headers: Record<string, string>; signal: AbortSignal }) => Promise<{ ok: boolean; status: number; json(): Promise<unknown> }>
}

export async function pollSefStatus(deps: PollDeps): Promise<PollResult> {
  const fetchFn = deps.fetch ?? ((url, init) => fetch(url, init))
  try {
    const res = await fetchFn(`${deps.url}/v1/outbox/status`, {
      headers: { Authorization: `Bearer ${deps.token}` },
      signal: AbortSignal.timeout(10_000),
    })
    if (!res.ok) return { error: `HTTP ${res.status}` }
    const body = await res.json()
    return isStatus(body) ? body : { error: 'unexpected response' }
  } catch (err) {
    return { error: err instanceof Error ? err.name : 'error' }
  }
}

export interface PollingDeps {
  poll: () => Promise<PollResult>
  notify: (text: string) => void
  log: (message: string) => void
  language: () => SefLanguage
  intervalMs?: number
}

export function startSefStatusPolling(deps: PollingDeps): () => void {
  let prev: OutboxStatus | null = null
  let stopped = false
  let inFlight = false
  let failing = false
  const fail = (detail: string) => {
    if (!failing) deps.log(`sef status poll failing: ${detail}`)
    failing = true
  }
  const tick = async () => {
    if (inFlight) return
    inFlight = true
    try {
      const next = await deps.poll()
      if (stopped) return
      if ('error' in next) {
        fail(next.error)
        return
      }
      failing = false
      for (const text of statusAlerts(prev, next, deps.language())) deps.notify(text)
      prev = next
    } catch (err) {
      fail(err instanceof Error ? err.name : 'error')
    } finally {
      inFlight = false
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
