import { createHash } from 'node:crypto'
import { createWriteStream, mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { pipeline } from 'node:stream/promises'
import { fileURLToPath } from 'node:url'

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..')
const yazl = createRequire(path.join(repoRoot, 'apps', 'desktop', 'package.json'))('yazl')

export const VERSION = '9.9.9'
export const COMMIT = 'c0ffee0000000000000000000000000000000001'
export const CONTRACTS_TREE = 'feed000000000000000000000000000000000002'

export function releaseTrx(storage, tests, { outcome, total, executed, summary = true } = {}) {
  const rows = tests.map(([name, result]) => `<UnitTestResult testName="${name}" outcome="${result}" />`).join('')
  const ran = tests.filter(([, o]) => o !== 'NotExecuted').length
  const failed = tests.some(([, o]) => o === 'Failed')
  const footer = summary
    ? `<ResultSummary outcome="${outcome ?? (failed ? 'Failed' : 'Completed')}"><Counters total="${total ?? tests.length}" executed="${executed ?? ran}" aborted="0" /></ResultSummary>`
    : ''
  return `<?xml version="1.0"?><TestRun><TestDefinitions><UnitTest storage="/home/runner/work/sef/tests/bin/release/net10.0/${storage}" /></TestDefinitions><Results>${rows}</Results>${footer}</TestRun>`
}

export const GOOD_TRX = {
  'a_net10.0.trx': releaseTrx('sef.tests.dll', [['Sef.Tests.NumberingTests.Reserve', 'Passed']]),
  'b_net10.0.trx': releaseTrx('sef.local.tests.dll', [['Sef.Local.Tests.ClockGuardTests.Clock_Refused', 'Passed']]),
}

const sha256 = (buf) => createHash('sha256').update(buf).digest('hex')

const ZIP_BYTES = Buffer.from('sef-local-binary')

export const PIN = { version: VERSION, localZipSha256: sha256(ZIP_BYTES), commit: COMMIT }

async function zipOf(entries) {
  const file = path.join(mkdtempSync(path.join(tmpdir(), 'sef-fixture-zip-')), 'z.zip')
  const zip = new yazl.ZipFile()
  for (const [name, content] of Object.entries(entries)) zip.addBuffer(Buffer.from(content), name, { forceDosTimestamp: true })
  zip.end()
  await pipeline(zip.outputStream, createWriteStream(file))
  return readFileSync(file)
}

export async function sefReleaseFixture({
  version = VERSION,
  release = true,
  draft = false,
  prerelease = false,
  tagAt = COMMIT,
  pinnedCommit = COMMIT,
  omit = [],
  trx = GOOD_TRX,
  shaAsset = null,
  pinnedSha = null,
  annotatedTag = false,
  files = {},
} = {}) {
  const zipName = `Sef.Local-win-x64-${version}.zip`
  const zipBytes = ZIP_BYTES
  const assets = {
    [zipName]: zipBytes,
    [`${zipName}.sha256`]: shaAsset ?? `${sha256(zipBytes)}  ${zipName}\n`,
    [`test-report-${version}.trx.zip`]: await zipOf(trx),
  }
  for (const name of omit) delete assets[name.replace('{v}', version)]
  const tag = `v${version}`
  const calls = []
  const notFound = (what) => {
    throw new Error(`gh api ${what}: Not Found (HTTP 404)`)
  }
  const gh = (args) => {
    calls.push(args.join(' '))
    if (args[0] === 'release' && args[1] === 'view') {
      if (!release || args[2] !== tag) throw new Error('gh release view: release not found')
      return JSON.stringify({ isDraft: draft, isPrerelease: prerelease, assets: Object.keys(assets).map((name) => ({ name })) })
    }
    if (args[0] === 'release' && args[1] === 'download') {
      const name = args[args.indexOf('-p') + 1]
      const dir = args[args.indexOf('-D') + 1]
      if (!assets[name]) throw new Error(`gh release download: no asset ${name}`)
      writeFileSync(path.join(dir, name), assets[name])
      return ''
    }
    if (args[0] === 'api') {
      const raw = args.includes('Accept: application/vnd.github.raw')
      const endpoint = args[args.length - 1]
      if (endpoint.endsWith(`/git/ref/tags/${tag}`)) {
        return JSON.stringify({ object: annotatedTag ? { sha: 'a11a', type: 'tag' } : { sha: tagAt, type: 'commit' } })
      }
      if (endpoint.endsWith('/git/tags/a11a')) return JSON.stringify({ object: { sha: tagAt, type: 'commit' } })
      const match = /\/contents\/?(.*)\?ref=(.*)$/.exec(endpoint)
      if (!match || match[2] !== tag) return notFound(endpoint)
      const file = match[1]
      if (file === 'src') return JSON.stringify([{ name: 'Sef.Contracts', type: 'dir', sha: CONTRACTS_TREE }])
      if (!(file in files)) return notFound(endpoint)
      return raw ? files[file] : JSON.stringify({ path: file, type: 'file' })
    }
    throw new Error(`unexpected gh call: ${args.join(' ')}`)
  }
  return { gh, calls, pin: { version, localZipSha256: pinnedSha ?? sha256(zipBytes), commit: pinnedCommit } }
}
