import { execFileSync } from 'node:child_process'
import { mkdtempSync, promises as fs, readFileSync, readdirSync } from 'node:fs'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { SEF_REPO, extractZip, sha256File, zipAssetName } from './fetch-sef-local.mjs'
import { parseTrx, trxCompleteness } from './run-suites.mjs'

export const REQUIRED_TEST_ASSEMBLIES = ['Sef.Tests.dll', 'Sef.Local.Tests.dll']

export function testReportAssetName(version) {
  return `test-report-${version}.trx.zip`
}

export function defaultGh(args) {
  try {
    return execFileSync('gh', args, { encoding: 'utf8', maxBuffer: 256 * 1024 * 1024, stdio: ['ignore', 'pipe', 'pipe'] })
  } catch (error) {
    const detail = String(error.stderr ?? error.message ?? '').trim().split('\n').pop()
    throw new Error(`gh ${args.join(' ')}: ${detail}`)
  }
}

export function sefTag(version) {
  return `v${version}`
}

function isNotFound(error) {
  return /HTTP 404|Not Found/i.test(String(error?.message ?? ''))
}

function listTrx(dir) {
  return readdirSync(dir, { withFileTypes: true })
    .flatMap((e) => (e.isDirectory() ? listTrx(path.join(dir, e.name)) : e.name.endsWith('.trx') ? [path.join(dir, e.name)] : []))
    .sort()
}

function storages(xml) {
  return [...xml.matchAll(/\sstorage="([^"]*)"/g)].map((m) => m[1].split(/[\\/]/).pop().toLowerCase())
}

export function evaluateTestReport(trxFiles) {
  const problems = []
  for (const assembly of REQUIRED_TEST_ASSEMBLIES) {
    if (!trxFiles.some((f) => storages(f.xml).includes(assembly.toLowerCase()))) problems.push(`test report has no trx for ${assembly}`)
  }
  const tests = []
  for (const { name, xml } of trxFiles) {
    const parsed = parseTrx(xml)
    const incomplete = trxCompleteness(xml)
    if (incomplete) problems.push(`test report ${name}: incomplete: ${incomplete}`)
    const failed = parsed.filter((t) => t.outcome === 'failed').length
    if (failed > 0) problems.push(`test report ${name}: ${failed} failed test(s)`)
    if (parsed.filter((t) => t.outcome !== 'skipped').length === 0) problems.push(`test report ${name}: executed zero tests`)
    tests.push(...parsed.map((t) => ({ name: t.name, outcome: t.outcome })))
  }
  return { problems, tests: tests.sort((a, b) => a.name.localeCompare(b.name)) }
}

export async function checkSefRelease({ version, localZipSha256, commit, gh = defaultGh, repo = SEF_REPO }) {
  const tag = sefTag(version)
  const problems = []
  const sef = { version, localZipSha256 }
  if (!/^[0-9a-f]{64}$/.test(localZipSha256 ?? '')) problems.push(`sef.version.json localZipSha256 is not a sha256: ${localZipSha256}`)
  if (/-/.test(version)) problems.push(`prerelease version ${version} is not allowed`)
  if (!/^[0-9a-f]{40}$/.test(commit ?? '')) problems.push(`sef.version.json has no commit (expected the 40 hex sha ${tag} points at): ${commit}`)
  let release
  try {
    release = JSON.parse(gh(['release', 'view', tag, '-R', repo, '--json', 'isDraft,isPrerelease,assets']))
  } catch (error) {
    return { problems: [...problems, `no release ${tag} in ${repo}: ${error.message}`], tests: [], sef }
  }
  if (release.isDraft) problems.push(`release ${tag} is a draft`)
  if (release.isPrerelease) problems.push(`release ${tag} is a prerelease`)
  if (/^[0-9a-f]{40}$/.test(commit ?? '')) {
    try {
      const actual = tagCommit({ version, gh, repo })
      if (actual !== commit) problems.push(`tag ${tag} resolves to ${actual}, sef.version.json pins commit ${commit}`)
    } catch (error) {
      problems.push(`cannot resolve tag ${tag} to a commit: ${error.message}`)
    }
  }
  const zipName = zipAssetName(version)
  const shaName = `${zipName}.sha256`
  const reportName = testReportAssetName(version)
  const names = new Set((release.assets ?? []).map((a) => a.name))
  for (const name of [zipName, shaName, reportName]) if (!names.has(name)) problems.push(`release ${tag} has no asset ${name}`)
  const workDir = mkdtempSync(path.join(tmpdir(), 'pako-sef-release-'))
  const download = (name) => {
    gh(['release', 'download', tag, '-R', repo, '-p', name, '-D', workDir])
    return path.join(workDir, name)
  }
  let tests = []
  try {
    const zipHash = names.has(zipName) ? await sha256File(download(zipName)) : null
    if (zipHash !== null && zipHash !== localZipSha256) problems.push(`${zipName} sha256 ${zipHash} does not match sef.version.json localZipSha256 ${localZipSha256}`)
    if (zipHash !== null && names.has(shaName)) {
      const published = readFileSync(download(shaName), 'utf8').trim().split(/\s+/)[0]?.toLowerCase()
      if (published !== zipHash) problems.push(`${shaName} names ${published}, the zip hashes to ${zipHash}`)
    }
    if (names.has(reportName)) {
      const reportDir = path.join(workDir, 'report')
      await extractZip(download(reportName), reportDir)
      const files = listTrx(reportDir).map((f) => ({ name: path.relative(reportDir, f).split(path.sep).join('/'), xml: readFileSync(f, 'utf8') }))
      const report = evaluateTestReport(files)
      problems.push(...report.problems)
      tests = report.tests
    }
  } finally {
    await fs.rm(workDir, { recursive: true, force: true })
  }
  return { problems: problems.sort(), tests, sef }
}

export function checkControlsPin({ version, controlsFile }) {
  const text = readFileSync(controlsFile, 'utf8')
  const versions = [...new Set([...text.matchAll(/sef:[^"@]+@v([^"\s:]+)/g)].map((m) => m[1]))]
  return versions.filter((v) => v !== version).map((v) => `controls.json names sef v${v}, sef.version.json pins ${version}`)
}

export function tagCommit({ version, gh = defaultGh, repo = SEF_REPO }) {
  let object = JSON.parse(gh(['api', `repos/${repo}/git/ref/tags/${sefTag(version)}`])).object
  for (let depth = 0; object.type === 'tag' && depth < 5; depth++) object = JSON.parse(gh(['api', `repos/${repo}/git/tags/${object.sha}`])).object
  if (object.type !== 'commit') throw new Error(`tag ${sefTag(version)} does not resolve to a commit (${object.type})`)
  return object.sha
}

export function treeShaAt({ version, dir, gh = defaultGh, repo = SEF_REPO }) {
  const parent = path.posix.dirname(dir)
  const name = path.posix.basename(dir)
  const query = parent === '.' ? '' : `/${parent}`
  const entries = JSON.parse(gh(['api', `repos/${repo}/contents${query}?ref=${sefTag(version)}`]))
  const entry = Array.isArray(entries) ? entries.find((e) => e.name === name && e.type === 'dir') : null
  if (!entry) throw new Error(`${dir} is not a directory at ${sefTag(version)} in ${repo}`)
  return entry.sha
}

export function sefSourceAt({ version, gh = defaultGh, repo = SEF_REPO }) {
  const tag = sefTag(version)
  const cache = new Map()
  const text = (file) => {
    if (cache.has(file)) return cache.get(file)
    let value
    try {
      value = gh(['api', '-H', 'Accept: application/vnd.github.raw', `repos/${repo}/contents/${file}?ref=${tag}`])
    } catch (error) {
      if (!isNotFound(error)) throw error
      value = null
    }
    cache.set(file, value)
    return value
  }
  const exists = (file) => {
    try {
      gh(['api', `repos/${repo}/contents/${file}?ref=${tag}`])
      return true
    } catch (error) {
      if (!isNotFound(error)) throw error
      return false
    }
  }
  return { version, exists, text }
}
