import { promises as nodeFs } from 'node:fs'

const MAX_APPLICATION_ID = 18446744073709551615n

export interface AtkConfig {
  applicationId: string
  baseUrl: string
  caRootPem?: string
}

export interface AtkConfigFs {
  exists(path: string): Promise<boolean>
  readFile(path: string): Promise<string>
}

const realFs: AtkConfigFs = {
  exists: async (p) => {
    try {
      await nodeFs.access(p)
      return true
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code === 'ENOENT') return false
      throw error
    }
  },
  readFile: (p) => nodeFs.readFile(p, 'utf8'),
}

export async function readAtkConfig(file: string, fs: AtkConfigFs = realFs): Promise<AtkConfig | null> {
  if (!(await fs.exists(file))) return null
  const parsed: unknown = JSON.parse(await fs.readFile(file))
  if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
    throw new Error('ATK config must be a JSON object')
  }
  const raw = parsed as Record<string, unknown>
  if (typeof raw.applicationId === 'number' && !Number.isSafeInteger(raw.applicationId)) {
    throw new Error('ATK config applicationId as a JSON number must be a safe integer; use a string')
  }
  const applicationId = typeof raw.applicationId === 'number' ? String(raw.applicationId) : raw.applicationId
  if (
    typeof applicationId !== 'string' ||
    !/^[0-9]+$/.test(applicationId) ||
    BigInt(applicationId) === 0n ||
    BigInt(applicationId) > MAX_APPLICATION_ID
  ) {
    throw new Error('ATK config applicationId must be a positive number up to 18446744073709551615')
  }
  if (typeof raw.baseUrl !== 'string' || !isHttpsUrl(raw.baseUrl)) {
    throw new Error('ATK config baseUrl must be an https URL')
  }
  if (raw.caRootPem !== undefined && (typeof raw.caRootPem !== 'string' || !raw.caRootPem.includes('-----BEGIN CERTIFICATE-----'))) {
    throw new Error('ATK config caRootPem must be a PEM certificate')
  }
  const config: AtkConfig = { applicationId, baseUrl: raw.baseUrl }
  if (raw.caRootPem !== undefined) config.caRootPem = raw.caRootPem
  return config
}

function isHttpsUrl(value: string): boolean {
  try {
    return new URL(value).protocol === 'https:'
  } catch {
    return false
  }
}
