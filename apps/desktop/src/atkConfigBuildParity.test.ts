import nodePath from 'node:path'
import { pathToFileURL } from 'node:url'
import { describe, expect, it } from 'vitest'
import { readAtkConfig } from './atkConfig'

const PEM = '-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----'
const script = nodePath.resolve(__dirname, '..', '..', '..', 'scripts', 'build-desktop.mjs')

interface Sample {
  id: string
  url: string
  pem?: string
}

const samples: Sample[] = [
  { id: '5', url: 'https://x.test', pem: PEM },
  { id: '18446744073709551615', url: 'https://x.test' },
  { id: '0', url: 'https://x.test' },
  { id: '12a', url: 'https://x.test' },
  { id: '-1', url: 'https://x.test' },
  { id: '18446744073709551616', url: 'https://x.test' },
  { id: '5', url: 'http://x.test' },
  { id: '5', url: 'not a url' },
  { id: '5', url: 'https://x.test', pem: 'junk' },
]

describe('atk config build parity', () => {
  it('atkConfigGuard and readAtkConfig accept and reject the same samples', async () => {
    const { atkConfigGuard } = (await import(pathToFileURL(script).href)) as {
      atkConfigGuard: (input: { env: Record<string, string> }) => { config: unknown }
    }
    for (const sample of samples) {
      const env: Record<string, string> = {
        PAKO_DESKTOP_SEF_ATK_APPLICATION_ID: sample.id,
        PAKO_DESKTOP_SEF_ATK_BASE_URL: sample.url,
      }
      if (sample.pem) env.PAKO_DESKTOP_SEF_ATK_CA_ROOT_PEM = sample.pem
      let guardOk = true
      let guardConfig: unknown
      try {
        guardConfig = atkConfigGuard({ env }).config
      } catch {
        guardOk = false
      }
      const json = JSON.stringify({ applicationId: sample.id, baseUrl: sample.url, ...(sample.pem ? { caRootPem: sample.pem } : {}) })
      const read = await readAtkConfig('/r/atk.json', { exists: async () => true, readFile: async () => json }).then(
        (c) => ({ ok: true, c }),
        () => ({ ok: false, c: null }),
      )
      expect(guardOk, JSON.stringify(sample)).toBe(read.ok)
      if (guardOk) expect(guardConfig).toEqual(read.c)
    }
  })
})
