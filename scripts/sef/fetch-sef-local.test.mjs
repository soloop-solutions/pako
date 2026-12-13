import assert from 'node:assert/strict'
import { createHash } from 'node:crypto'
import { createWriteStream, existsSync, mkdtempSync, readFileSync, readdirSync, writeFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { pipeline } from 'node:stream/promises'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import { extractZip, fetchSefLocal } from './fetch-sef-local.mjs'

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..')
const yazl = createRequire(path.join(repoRoot, 'apps', 'desktop', 'package.json'))('yazl')

const sha = (buf) => createHash('sha256').update(buf).digest('hex')
const scratch = () => mkdtempSync(path.join(tmpdir(), 'fetch-sef-test-'))

async function makeZip(file, entries) {
  const zip = new yazl.ZipFile()
  for (const [name, content] of entries) zip.addBuffer(Buffer.from(content), name, { forceDosTimestamp: true })
  zip.end()
  await pipeline(zip.outputStream, createWriteStream(file))
}

async function fixture(entries = [['Sef.Local.exe', 'exe-bytes'], ['e_sqlite3.dll', 'dll-bytes']]) {
  const dir = scratch()
  const zipPath = path.join(dir, 'source.zip')
  await makeZip(zipPath, entries)
  const bytes = readFileSync(zipPath)
  return { dir, bytes, hash: sha(bytes) }
}

function fakeDownload(bytes, shaAssetText) {
  const calls = []
  const download = async ({ name, dest }) => {
    calls.push(name)
    writeFileSync(dest, name.endsWith('.sha256') ? shaAssetText : bytes)
  }
  return { download, calls }
}

test('fetchSefLocal_MatchingHashes_ExtractsIntoOutDir', async () => {
  const { bytes, hash } = await fixture()
  const outDir = path.join(scratch(), 'sef')
  const { download, calls } = fakeDownload(bytes, `${hash}  Sef.Local-win-x64-0.1.0.zip\n`)
  await fetchSefLocal({ version: '0.1.0', sha256: hash, outDir, download, extract: extractZip, token: 't' })
  assert.deepEqual(calls.sort(), ['Sef.Local-win-x64-0.1.0.zip', 'Sef.Local-win-x64-0.1.0.zip.sha256'])
  assert.equal(readFileSync(path.join(outDir, 'Sef.Local.exe'), 'utf8'), 'exe-bytes')
  assert.equal(readFileSync(path.join(outDir, 'e_sqlite3.dll'), 'utf8'), 'dll-bytes')
})

test('fetchSefLocal_PinnedHashMismatch_ThrowsBeforeExtractAndRemovesDownload', async () => {
  const { bytes, hash } = await fixture()
  const outDir = path.join(scratch(), 'sef')
  const { download } = fakeDownload(bytes, `${hash}  x.zip\n`)
  let extracted = false
  let zipPath
  const spy = async ({ name, dest }) => {
    if (!name.endsWith('.sha256')) zipPath = dest
    return download({ name, dest })
  }
  await assert.rejects(
    fetchSefLocal({ version: '0.1.0', sha256: 'a'.repeat(64), outDir, download: spy, extract: async () => { extracted = true }, token: 't' }),
    /sha256.*sef\.version\.json|sef\.version\.json.*sha256/is,
  )
  assert.equal(extracted, false)
  assert.equal(existsSync(outDir), false)
  assert.equal(existsSync(zipPath), false)
})

test('fetchSefLocal_ReleaseShaAssetMismatch_Refuses', async () => {
  const { bytes, hash } = await fixture()
  const outDir = path.join(scratch(), 'sef')
  const { download } = fakeDownload(bytes, `${'b'.repeat(64)}  x.zip\n`)
  let extracted = false
  await assert.rejects(
    fetchSefLocal({ version: '0.1.0', sha256: hash, outDir, download, extract: async () => { extracted = true }, token: 't' }),
    /\.sha256 asset/,
  )
  assert.equal(extracted, false)
})

test('fetchSefLocal_MissingToken_NamesGhTokenAndGhAuthLogin', async () => {
  const { download, calls } = fakeDownload(Buffer.from('x'), 'y')
  await assert.rejects(
    fetchSefLocal({ version: '0.1.0', sha256: 'a'.repeat(64), outDir: scratch(), download, extract: async () => {}, token: '' }),
    (err) => /GH_TOKEN/.test(err.message) && /gh auth login/.test(err.message),
  )
  assert.deepEqual(calls, [])
})

test('fetchSefLocal_InvalidPinnedHash_Refuses', async () => {
  const { download } = fakeDownload(Buffer.from('x'), 'y')
  await assert.rejects(
    fetchSefLocal({ version: '0.1.0', sha256: 'nope', outDir: scratch(), download, extract: async () => {}, token: 't' }),
    /sef\.version\.json/,
  )
})

test('extractZip_RejectsEntriesEscapingOutDir', async () => {
  for (const [safe, evil] of [['xx/escape.txt', '../escape.txt'], ['a/bb/cc/escape.txt', 'a/../../escape.txt'], ['xabs/escape.txt', '/abs/escape.txt']]) {
    const base = scratch()
    const zipPath = path.join(base, 'evil.zip')
    await makeZip(zipPath, [['ok.txt', 'ok'], [safe, 'pwn']])
    const patched = readFileSync(zipPath).toString('latin1').replaceAll(safe, evil)
    writeFileSync(zipPath, Buffer.from(patched, 'latin1'))
    const outDir = path.join(base, 'out')
    await assert.rejects(extractZip(zipPath, outDir), /unsafe zip entry|invalid relative path|absolute path/, evil)
    assert.equal(existsSync(path.join(base, 'escape.txt')), false)
    assert.equal(existsSync(path.join('/abs', 'escape.txt')), false)
    assert.ok(!existsSync(outDir) || !readdirSync(outDir).includes('escape.txt'))
  }
})

test('extractZip_ExtractsNestedFiles', async () => {
  const base = scratch()
  const zipPath = path.join(base, 'n.zip')
  await makeZip(zipPath, [['a/b/c.txt', 'deep']])
  await extractZip(zipPath, path.join(base, 'out'))
  assert.equal(readFileSync(path.join(base, 'out', 'a', 'b', 'c.txt'), 'utf8'), 'deep')
})
