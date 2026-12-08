import { describe, expect, it } from 'vitest'
import { readAtkConfig } from './atkConfig'

function fsOf(content: string | undefined) {
  return {
    exists: async () => content !== undefined,
    readFile: async () => content!,
  }
}

describe('atkConfig', () => {
  it('atkConfig: absent -> null, malformed throws', async () => {
    expect(await readAtkConfig('/r/atk.json', fsOf(undefined))).toBeNull()
    const ok = await readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: 'app-1', baseUrl: 'https://fiskalizimi.atk-ks.org' })))
    expect(ok).toEqual({ applicationId: 'app-1', baseUrl: 'https://fiskalizimi.atk-ks.org' })
    const withCa = await readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: 'a', baseUrl: 'https://x.test', caRootPem: 'PEM' })))
    expect(withCa?.caRootPem).toBe('PEM')
    await expect(readAtkConfig('/r/atk.json', fsOf('{nope'))).rejects.toThrow()
    await expect(readAtkConfig('/r/atk.json', fsOf('[]'))).rejects.toThrow()
    await expect(readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: '', baseUrl: 'https://x.test' })))).rejects.toThrow()
    await expect(readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: 'a', baseUrl: 'http://x.test' })))).rejects.toThrow()
    await expect(readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: 'a', baseUrl: 'not a url' })))).rejects.toThrow()
    await expect(readAtkConfig('/r/atk.json', fsOf(JSON.stringify({ applicationId: 'a', baseUrl: 'https://x.test', caRootPem: 5 })))).rejects.toThrow()
  })
})
