import { promises as nodeFs } from 'node:fs'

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
    } catch {
      return false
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
  if (typeof raw.applicationId !== 'string' || raw.applicationId.trim().length === 0) {
    throw new Error('ATK config applicationId is required')
  }
  if (typeof raw.baseUrl !== 'string' || !isHttpsUrl(raw.baseUrl)) {
    throw new Error('ATK config baseUrl must be an https URL')
  }
  if (raw.caRootPem !== undefined && (typeof raw.caRootPem !== 'string' || raw.caRootPem.length === 0)) {
    throw new Error('ATK config caRootPem must be a non-empty string')
  }
  const config: AtkConfig = { applicationId: raw.applicationId, baseUrl: raw.baseUrl }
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
