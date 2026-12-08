import { describe, expect, it } from 'vitest'
import { readAtkConfig } from './atkConfig'

function fsOf(content: string | undefined) {
  return {
    exists: async () => content !== undefined,
    readFile: async () => content!,
  }
}

const PEM = '-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----'

describe('atkConfig', () => {
  it('atkConfig: absent -> null, malformed throws', async () => {
    expect(await readAtkConfig('/r/atk.json', fsOf(undefined))).toBeNull()
    const ok = await readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: '12345', baseUrl: 'https://fiskalizimi.atk-ks.org' })))
    expect(ok).toEqual({ applicationId: '12345', baseUrl: 'https://fiskalizimi.atk-ks.org' })
    const withCa = await readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: '7', baseUrl: 'https://x.test', caRootPem: PEM })))
    expect(withCa?.caRootPem).toBe(PEM)
    const num = await readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: 42, baseUrl: 'https://x.test' })))
    expect(num?.applicationId).toBe('42')
    for (const bad of ['0', '000', 'abc', '-1', '1.5', 0, -3, 1.5]) {
      await expect(readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: bad, baseUrl: 'https://x.test' })))).rejects.toThrow()
    }
    await expect(readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: '7', baseUrl: 'https://x.test', caRootPem: '/path/to/ca.pem' })))).rejects.toThrow()
    await expect(readAtkConfig('/r/atk.json', fsOf('{nope'))).rejects.toThrow()
    await expect(readAtkConfig('/r/atk.json', fsOf('[]'))).rejects.toThrow()
    await expect(readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: '', baseUrl: 'https://x.test' })))).rejects.toThrow()
    await expect(readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: '7', baseUrl: 'http://x.test' })))).rejects.toThrow()
    await expect(readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: '7', baseUrl: 'not a url' })))).rejects.toThrow()
    await expect(readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: '7', baseUrl: 'https://x.test', caRootPem: 5 })))).rejects.toThrow()
  })
})
