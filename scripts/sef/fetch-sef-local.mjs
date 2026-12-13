import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { createReadStream, createWriteStream, existsSync, mkdtempSync, promises as fs, readFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { Readable } from 'node:stream'
import { pipeline } from 'node:stream/promises'
import { fileURLToPath, pathToFileURL } from 'node:url'

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..')
const yauzl = createRequire(path.join(repoRoot, 'apps', 'desktop', 'package.json'))('yauzl')

export const SEF_REPO = 'soloop-solutions/sef'
export const SEF_ASSET_PREFIX = 'Sef.Local-win-x64-'

export function zipAssetName(version) {
  return `${SEF_ASSET_PREFIX}${version}.zip`
}

export async function sha256File(file) {
  const hash = createHash('sha256')
  await pipeline(createReadStream(file), hash)
  return hash.digest('hex')
}

export function resolveToken(env = process.env, exec = execFileSync) {
  if (env.GH_TOKEN) return env.GH_TOKEN
  try {
    return String(exec('gh', ['auth', 'token'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] })).trim()
  } catch {
    return ''
  }
}

export async function githubDownload({ version, name, dest, token, repo = SEF_REPO }) {
  const headers = { Authorization: `Bearer ${token}`, 'X-GitHub-Api-Version': '2022-11-28', 'User-Agent': 'pako-build' }
  const release = await fetch(`https://api.github.com/repos/${repo}/releases/tags/v${version}`, {
    headers: { ...headers, Accept: 'application/vnd.github+json' },
  })
  if (!release.ok) throw new Error(`fetch-sef-local: release v${version} lookup failed with HTTP ${release.status}`)
  const asset = (await release.json()).assets?.find((a) => a.name === name)
  if (!asset) throw new Error(`fetch-sef-local: release v${version} has no asset ${name}`)
  const res = await fetch(asset.url, { headers: { ...headers, Accept: 'application/octet-stream' }, redirect: 'follow' })
  if (!res.ok || !res.body) throw new Error(`fetch-sef-local: download of ${name} failed with HTTP ${res.status}`)
  await pipeline(Readable.fromWeb(res.body), createWriteStream(dest, { flags: 'wx' }))
}

function safeEntryPath(destDir, entryName) {
  const unsafe = () => new Error(`fetch-sef-local: unsafe zip entry ${entryName}`)
  if (entryName.includes('\\') || entryName.includes('\0') || path.isAbsolute(entryName) || /^[A-Za-z]:/.test(entryName)) throw unsafe()
  const parts = entryName.split('/').filter((p) => p.length > 0)
  if (parts.some((p) => p === '..' || p === '.')) throw unsafe()
  const target = path.resolve(destDir, ...parts)
  const root = path.resolve(destDir)
  if (target !== root && !target.startsWith(root + path.sep)) throw unsafe()
  return target
}

function openZip(file) {
  return new Promise((resolve, reject) => {
    yauzl.open(file, { lazyEntries: true, decodeStrings: true, validateEntrySizes: true }, (err, zip) =>
      err ? reject(err) : resolve(zip),
    )
  })
}

export async function extractZip(zipFile, destDir) {
  const zip = await openZip(zipFile)
  const entries = await new Promise((resolve, reject) => {
    const list = []
    zip.on('error', reject)
    zip.on('end', () => resolve(list))
    zip.on('entry', (entry) => {
      list.push(entry)
      zip.readEntry()
    })
    zip.readEntry()
  })
  zip.close()
  const targets = entries.map((entry) => safeEntryPath(destDir, entry.fileName))
  const second = await openZip(zipFile)
  await new Promise((resolve, reject) => {
    const fail = (err) => {
      second.close()
      reject(err)
    }
    let index = 0
    second.on('error', fail)
    second.on('end', resolve)
    second.on('entry', (entry) => {
      const target = targets[index++]
      if (entry.fileName.endsWith('/')) {
        fs.mkdir(target, { recursive: true }).then(() => second.readEntry(), fail)
        return
      }
      fs.mkdir(path.dirname(target), { recursive: true })
        .then(
          () =>
            new Promise((done, bad) =>
              second.openReadStream(entry, (err, stream) =>
                err ? bad(err) : pipeline(stream, createWriteStream(target, { flags: 'w' })).then(done, bad),
              ),
            ),
        )
        .then(() => second.readEntry(), fail)
    })
    second.readEntry()
  })
}

export async function fetchSefLocal({ version, sha256, outDir, download = githubDownload, extract = extractZip, token }) {
  if (!token) {
    throw new Error('fetch-sef-local: no GitHub token. Set GH_TOKEN, or run `gh auth login`, so the private sef release can be downloaded.')
  }
  if (!/^[0-9a-f]{64}$/.test(sha256 ?? '')) {
    throw new Error('fetch-sef-local: sef.version.json has no valid localZipSha256. Refusing to continue.')
  }
  const workDir = mkdtempSync(path.join(tmpdir(), 'pako-sef-'))
  const zipName = zipAssetName(version)
  const zipPath = path.join(workDir, zipName)
  const shaPath = `${zipPath}.sha256`
  try {
    await download({ version, name: zipName, dest: zipPath, token })
    await download({ version, name: `${zipName}.sha256`, dest: shaPath, token })
    const actual = await sha256File(zipPath)
    if (actual !== sha256) {
      await fs.rm(zipPath, { force: true })
      throw new Error(`fetch-sef-local: ${zipName} sha256 ${actual} does not match localZipSha256 ${sha256} in sef.version.json. Refusing to extract.`)
    }
    const published = readFileSync(shaPath, 'utf8').trim().split(/\s+/)[0]?.toLowerCase()
    if (published !== actual) {
      await fs.rm(zipPath, { force: true })
      throw new Error(`fetch-sef-local: ${zipName} sha256 ${actual} does not match the release's .sha256 asset (${published}). Refusing to extract.`)
    }
    await extract(zipPath, outDir)
  } finally {
    await fs.rm(workDir, { recursive: true, force: true })
  }
}

export function readSefVersion(root = repoRoot) {
  return JSON.parse(readFileSync(path.join(root, 'sef.version.json'), 'utf8'))
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  const outDir = path.resolve(process.argv[2] ?? path.join(repoRoot, 'apps', 'desktop', 'resources', 'sef'))
  const { version, localZipSha256 } = readSefVersion()
  fetchSefLocal({ version, sha256: localZipSha256, outDir, token: resolveToken() }).then(
    () => console.log(`fetch-sef-local: Sef.Local ${version} extracted to ${outDir}`),
    (err) => {
      console.error(err.message)
      process.exit(1)
    },
  )
}
