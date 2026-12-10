import assert from 'node:assert/strict'
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import { buildDossier, main, validateControls } from './dossier.mjs'

const realRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..')

function put(root, rel, content) {
  const file = path.join(root, rel)
  mkdirSync(path.dirname(file), { recursive: true })
  writeFileSync(file, content)
}

function fixtureRepo({ eol = '\n', controls, results, summary = {} } = {}) {
  const root = mkdtempSync(path.join(tmpdir(), 'sef-dossier-'))
  put(root, 'src/Thing.cs', 'class Thing {}')
  put(root, 'tests/ThingTests.cs', 'public class ThingTests { public void Works() {} public void Other() {} }')
  put(root, 'packages/shared/src/generated/api-client.ts', `line one${eol}line two${eol}`)
  put(root, 'sef/src/Sef.Contracts/V1.cs', `record A();${eol}`)
  for (const doc of ['SEF_CUTOVER', 'STOCK_SYNC', 'AUDIT_TRAIL']) put(root, `docs/${doc}.md`, `# ${doc}${eol}`)
  put(root, 'docs/ATK_CERTIFICATION_AUDIT.md', `## 17. Other${eol}x${eol}## 18. Security${eol}keys${eol}## 19. After${eol}`)
  put(root, 'docs/certification/atk-checklist.json', JSON.stringify({ items: [{ id: 'a', title: 'Manual', status: 'pending-erion', doc: 'docs/AUDIT_TRAIL.md' }] }))
  put(
    root,
    'docs/certification/controls.json',
    JSON.stringify({
      controls: controls ?? [{ id: 'c1', title: 'T', article: 'A', code: ['src/Thing.cs'], tests: ['tests/ThingTests.cs::Works'] }],
    }),
  )
  const evidence = results ?? [{ name: 'Pako.Tests.ThingTests.Works', outcome: 'passed' }]
  const run = { commit: 'abcdef0123456789', dirty: false, verdict: 'pass', ...summary }
  put(root, 'results/summary.json', JSON.stringify({ ...run, suites: [] }))
  put(root, 'results/results/backend.json', JSON.stringify({ name: 'backend', ...run, tests: evidence }))
  return root
}

function fakeGit({ dirty = false } = {}) {
  return (args) => {
    if (args[0] === 'status') return dirty ? ' M file' : ''
    if (args[0] === 'rev-parse') return 'abcdef0123456789'
    return '2026-12-10T10:00:00+01:00'
  }
}

const versions = () => ({ node: 'v22', dotnet: '10', pnpm: '10' })

function build(root, extra = {}) {
  return buildDossier({
    root,
    outRoot: mkdtempSync(path.join(tmpdir(), 'sef-dossier-out-')),
    resultsDir: path.join(root, 'results'),
    git: fakeGit(),
    versions,
    suites: [],
    ...extra,
  })
}

async function failsWith(promise, fragment) {
  await assert.rejects(promise, (error) => {
    assert.ok(error.problems.some((p) => p.includes(fragment)), error.message)
    return true
  })
}

test('Dossier_ControlWithoutTest_Fails', async () => {
  const root = fixtureRepo({ controls: [{ id: 'c1', title: 'T', article: 'A', code: ['src/Thing.cs'], tests: [] }] })
  await failsWith(build(root), 'no test mapped')
})

test('Dossier_ControlTestSkipped_Fails', async () => {
  const root = fixtureRepo({ results: [{ name: 'Pako.Tests.ThingTests.Works', outcome: 'skipped' }] })
  await failsWith(build(root), 'test skipped')
})

test('Dossier_ControlTestMissingFromResults_Fails', async () => {
  const root = fixtureRepo({ results: [{ name: 'Pako.Tests.ThingTests.Other', outcome: 'passed' }] })
  await failsWith(build(root), 'missing from results')
})

test('Dossier_ControlTestNotInSourceFile_Fails', async () => {
  const root = fixtureRepo({ controls: [{ id: 'c1', title: 'T', article: 'A', code: ['src/Thing.cs'], tests: ['tests/ThingTests.cs::Renamed'] }] })
  await failsWith(build(root), 'test not found in')
})

test('Dossier_ControlTestFileMissing_Fails', async () => {
  const root = fixtureRepo({ controls: [{ id: 'c1', title: 'T', article: 'A', code: ['src/Thing.cs'], tests: ['tests/Gone.cs::Works'] }] })
  await failsWith(build(root), 'test file missing')
})

test('Dossier_ControlCodePathMissing_Fails', async () => {
  const root = fixtureRepo({ controls: [{ id: 'c1', title: 'T', article: 'A', code: ['src/Gone.cs'], tests: ['tests/ThingTests.cs::Works'] }] })
  await failsWith(build(root), 'code path missing')
})

test('Dossier_PendingControl_ListedNotFailed', async () => {
  const root = fixtureRepo({
    controls: [
      { id: 'c1', title: 'T', article: 'A', code: ['src/Thing.cs'], tests: ['tests/ThingTests.cs::Works'] },
      { id: 'p1', title: 'P', article: 'A', status: 'pending', pendingNote: 'pending (Plan 6 Task 4)', code: [], tests: [] },
    ],
  })
  const built = await build(root)
  assert.match(readFileSync(path.join(built.outDir, 'controls.md'), 'utf8'), /pending \(Plan 6 Task 4\)/)
})

test('Dossier_SameCommitSameResults_ManifestIdentical', async () => {
  const root = fixtureRepo()
  const first = await build(root)
  const second = await build(root)
  assert.equal(readFileSync(path.join(first.outDir, 'MANIFEST.sha256'), 'utf8'), readFileSync(path.join(second.outDir, 'MANIFEST.sha256'), 'utf8'))
})

test('Dossier_NormalizesCrlf_ContractHashStable', async () => {
  const lf = await build(fixtureRepo({ eol: '\n' }))
  const crlf = await build(fixtureRepo({ eol: '\r\n' }))
  assert.equal(readFileSync(path.join(lf.outDir, 'contract.json'), 'utf8'), readFileSync(path.join(crlf.outDir, 'contract.json'), 'utf8'))
  assert.equal(readFileSync(path.join(lf.outDir, 'MANIFEST.sha256'), 'utf8'), readFileSync(path.join(crlf.outDir, 'MANIFEST.sha256'), 'utf8'))
})

test('Dossier_DirtyTree_RefusedWithoutFlag', async () => {
  const root = fixtureRepo()
  await failsWith(build(root, { git: fakeGit({ dirty: true }) }), 'dirty')
  const built = await build(root, { git: fakeGit({ dirty: true }), allowDirty: true })
  assert.equal(JSON.parse(readFileSync(path.join(built.outDir, 'build.json'), 'utf8')).dirty, true)
})

test('Dossier_ChecklistPendingItems_Listed', async () => {
  const built = await build(fixtureRepo())
  const text = readFileSync(path.join(built.outDir, 'atk-checklist.md'), 'utf8')
  assert.match(text, /## Pending \(1\)/)
  assert.match(text, /- Manual: pending-erion/)
})

test('Dossier_Section18Extracted_NoMachinePathsInEvidence', async () => {
  const built = await build(fixtureRepo())
  assert.equal(readFileSync(path.join(built.outDir, 'runbooks', 'ATK_CERTIFICATION_AUDIT_section18.md'), 'utf8'), '## 18. Security\nkeys\n')
  assert.ok(!readFileSync(path.join(built.outDir, 'evidence', 'backend.json'), 'utf8').includes(tmpdir()))
})

test('Dossier_MainReturnsOneOnProblems', async () => {
  const root = fixtureRepo({ controls: [{ id: 'c1', title: 'T', article: 'A', code: ['src/Thing.cs'], tests: [] }] })
  const lines = []
  const code = await main(['--results', path.join(root, 'results')], {
    root,
    outRoot: mkdtempSync(path.join(tmpdir(), 'sef-dossier-out-')),
    git: fakeGit(),
    versions,
    suites: [],
    log: (line) => lines.push(line),
  })
  assert.equal(code, 1)
  assert.ok(lines.some((l) => l.includes('no test mapped')))
})

test('RealControls_EveryMappedFileAndTestNameExistsInSource', () => {
  const controls = JSON.parse(readFileSync(path.join(realRoot, 'docs', 'certification', 'controls.json'), 'utf8')).controls
  const evidence = {
    all: controls
      .flatMap((c) => c.tests)
      .map((ref) => {
        const [file, method] = ref.split('::')
        return { name: `X.${path.basename(file, '.cs')}.${method}`, outcome: 'passed' }
      }),
  }
  assert.deepEqual(validateControls(controls, evidence, realRoot), [])
  assert.ok(controls.filter((c) => c.status !== 'pending').length >= 9)
})

test('Dossier_PartialClassTest_MatchesOnlyItsOwnClass', async () => {
  const controls = [{ id: 'c1', title: 'T', article: 'A', code: ['src/Thing.cs'], tests: ['tests/NumberingTests.cs::Reserve'] }]
  const own = fixtureRepo({ controls, results: [{ name: 'Pako.Tests.PosTests.Reserve', outcome: 'passed' }] })
  put(own, 'tests/NumberingTests.cs', 'public partial class PosTests { public void Reserve() {} }')
  await build(own)
  const other = fixtureRepo({ controls, results: [{ name: 'Pako.Tests.OtherTests.Reserve', outcome: 'passed' }] })
  put(other, 'tests/NumberingTests.cs', 'public partial class PosTests { public void Reserve() {} }')
  await failsWith(build(other), 'missing from results')
})

test('Dossier_ResultsFromAnotherCommit_RefusedWithoutFlag', async () => {
  const root = fixtureRepo({ summary: { commit: '0000000old' } })
  await failsWith(build(root), 'allow-stale-commit')
  const built = await build(root, { allowStaleCommit: true })
  const info = JSON.parse(readFileSync(path.join(built.outDir, 'build.json'), 'utf8'))
  assert.equal(info.resultsCommit, '0000000old')
  assert.equal(info.staleResults, true)
})

test('Dossier_ResultsFromFailedGate_Refused', async () => {
  await failsWith(build(fixtureRepo({ summary: { verdict: 'fail' } })), 'verdict is fail')
  await failsWith(build(fixtureRepo({ summary: { verdict: 'fail' } }), { allowStaleCommit: true }), 'verdict is fail')
})

test('Dossier_ResultsWithoutSummary_Refused', async () => {
  const root = fixtureRepo()
  rmSync(path.join(root, 'results', 'summary.json'))
  await failsWith(build(root), 'no summary.json')
})

test('Dossier_ResultsFromDirtyGateRun_RefusedWithoutFlag', async () => {
  await failsWith(build(fixtureRepo({ summary: { dirty: true } })), 'dirty working tree')
})

test('Dossier_MainAcceptsAllowStaleCommitFlag', async () => {
  const root = fixtureRepo({ summary: { commit: '0000000old' } })
  const deps = { root, outRoot: mkdtempSync(path.join(tmpdir(), 'sef-dossier-out-')), git: fakeGit(), versions, suites: [], log() {} }
  assert.equal(await main(['--results', path.join(root, 'results')], deps), 1)
  assert.equal(await main(['--results', path.join(root, 'results'), '--allow-stale-commit'], deps), 0)
})
