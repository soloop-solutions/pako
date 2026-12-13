import assert from 'node:assert/strict'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { test } from 'node:test'
import { main } from './release-gate.mjs'
import { evaluate, parseTap, parseTrx, parseVitestJson, trxCompleteness } from './run-suites.mjs'
import { GOOD_TRX, releaseTrx, sefReleaseFixture } from './sef-release-fixture.mjs'

const allowlist = { allowed: [{ test: 'FiscalAtkLiveTests', reason: 'needs ATK' }] }

function trx(tests, { outcome, total, executed, summary = true } = {}) {
  const rows = tests
    .map(([name, outcome, message]) =>
      message
        ? `<UnitTestResult testName="${name}" outcome="${outcome}"><Output><ErrorInfo><Message>${message}</Message></ErrorInfo></Output></UnitTestResult>`
        : `<UnitTestResult testName="${name}" outcome="${outcome}" />`,
    )
    .join('')
  const ran = tests.filter(([, o]) => o !== 'NotExecuted').length
  const failed = tests.some(([, o]) => o === 'Failed')
  const footer = summary
    ? `<ResultSummary outcome="${outcome ?? (failed ? 'Failed' : 'Completed')}"><Counters total="${total ?? tests.length}" executed="${executed ?? ran}" aborted="0" /></ResultSummary>`
    : ''
  return `<?xml version="1.0"?><TestRun><Results>${rows}</Results>${footer}</TestRun>`
}

const fakeGit = (args) => (args[0] === 'rev-parse' ? 'abc123' : '')

function scratch() {
  return mkdtempSync(path.join(tmpdir(), 'sef-gate-'))
}

const dotnetSuite = (name, extra = {}) => ({ name, kind: 'dotnet', project: 'p.csproj', ...extra })

function fakeRunner(plan) {
  return async (command, args) => {
    const dir = args[args.indexOf('--results-directory') + 1]
    const name = path.basename(dir ?? '')
    const entry = plan[name]
    if (entry?.trx !== undefined) {
      mkdirSync(dir, { recursive: true })
      writeFileSync(path.join(dir, 'x.trx'), entry.trx)
    }
    return { exitCode: entry?.exitCode ?? 0, stdout: '' }
  }
}

async function runGate(suites, plan, out = scratch(), env = {}) {
  const lines = []
  const code = await main(['--out', out], {
    suites,
    allowlist,
    runner: fakeRunner(plan),
    env,
    git: fakeGit,
    log: (line) => lines.push(line),
  })
  return { code, out, lines }
}

test('Gate_AllGreen_Passes', async () => {
  const { code } = await runGate([dotnetSuite('a')], { a: { trx: trx([['N.A.T1', 'Passed']]) } })
  assert.equal(code, 0)
})

test('Gate_OneFailure_Fails', async () => {
  const { code, lines } = await runGate([dotnetSuite('a')], {
    a: { exitCode: 1, trx: trx([['N.A.T1', 'Passed'], ['N.A.T2', 'Failed']]) },
  })
  assert.equal(code, 1)
  assert.ok(lines.some((l) => l.includes('1 failing')))
})

test('Gate_SkippedNotAllowlisted_Fails', async () => {
  const { code, lines } = await runGate([dotnetSuite('a')], {
    a: { trx: trx([['N.A.T1', 'Passed'], ['N.Other.T2', 'NotExecuted']]) },
  })
  assert.equal(code, 1)
  assert.ok(lines.some((l) => l.includes('N.Other.T2')))
})

test('Gate_SkippedAllowlisted_PassesAndListsReason', async () => {
  const { code, out } = await runGate([dotnetSuite('a')], {
    a: { trx: trx([['N.A.T1', 'Passed'], ['N.FiscalAtkLiveTests.Live', 'NotExecuted']]) },
  })
  assert.equal(code, 0)
  const summary = JSON.parse(readFileSync(path.join(out, 'summary.json'), 'utf8'))
  assert.equal(summary.suites[0].skipped[0].allowlisted, 'needs ATK')
  assert.match(readFileSync(path.join(out, 'summary.md'), 'utf8'), /needs ATK/)
})

test('Gate_FilterMatchesZeroTests_Fails', async () => {
  const empty = await runGate([dotnetSuite('a')], { a: { trx: trx([]) } })
  assert.equal(empty.code, 1)
  assert.ok(empty.lines.some((l) => l.includes('matched zero')))
  const noFile = await runGate([dotnetSuite('a')], { a: {} })
  assert.equal(noFile.code, 1)
})

test('Gate_NonZeroExitWithoutTrx_Fails', async () => {
  const { code, lines } = await runGate([dotnetSuite('a')], { a: { exitCode: 2 } })
  assert.equal(code, 1)
  assert.ok(lines.some((l) => l.includes('exit code 2')))
})

test('Gate_SoakSkippedWithoutEnv_Fails', async () => {
  const { code, lines } = await runGate([dotnetSuite('soak', { soak: true })], {
    soak: { trx: trx([['N.Soak.T1', 'NotExecuted', 'set PAKO_SOAK=1']]) },
  })
  assert.equal(code, 1)
  assert.ok(lines.some((l) => l.includes('PAKO_SOAK')))
})

test('Gate_CheckSuite_ExitCodeOnly', async () => {
  const suites = [{ name: 'tc', kind: 'check', command: 'pnpm', args: ['typecheck'] }]
  const green = await main(['--out', scratch()], { suites, allowlist, runner: async () => ({ exitCode: 0, stdout: '' }), log() {} })
  const red = await main(['--out', scratch()], { suites, allowlist, runner: async () => ({ exitCode: 1, stdout: '' }), log() {} })
  assert.equal(green, 0)
  assert.equal(red, 1)
})

test('Gate_DryRun_PrintsCommandsWithoutRunning', async () => {
  const lines = []
  let ran = false
  const code = await main(['--dry-run', '--out', '/o'], {
    suites: [dotnetSuite('a', { filter: 'Category=X' })],
    allowlist,
    runner: async () => {
      ran = true
      return { exitCode: 0, stdout: '' }
    },
    log: (line) => lines.push(line),
  })
  assert.equal(code, 0)
  assert.equal(ran, false)
  assert.match(lines[0], /^a: dotnet test p\.csproj --logger trx --results-directory .*trx.a --filter Category=X$/)
})

test('Summary_SameInputs_ByteIdentical', async () => {
  const suites = [dotnetSuite('a'), dotnetSuite('b')]
  const plan = {
    a: { trx: trx([['N.A.T2', 'Passed'], ['N.A.T1', 'Passed']]) },
    b: { trx: trx([['N.B.T1', 'Passed']]) },
  }
  const first = await runGate(suites, plan)
  const second = await runGate(suites, plan)
  for (const file of ['summary.json', 'summary.md', 'results/a.json']) {
    assert.equal(readFileSync(path.join(first.out, file), 'utf8'), readFileSync(path.join(second.out, file), 'utf8'))
  }
})

test('Parsers_TrxVitestTap', () => {
  assert.deepEqual(
    parseTrx(trx([['A.B', 'Passed'], ['A.C', 'NotExecuted', 'why &amp; how']])),
    [{ name: 'A.B', outcome: 'passed' }, { name: 'A.C', outcome: 'skipped', reason: 'why & how' }],
  )
  const vitest = JSON.stringify({
    testResults: [{ name: '/x/y/a.test.ts', assertionResults: [{ fullName: 'f ok', status: 'passed' }, { fullName: 'f no', status: 'failed' }, { fullName: 'f sk', status: 'pending' }] }],
  })
  assert.deepEqual(parseVitestJson(vitest).map((t) => t.outcome), ['passed', 'failed', 'skipped'])
  const tap = 'ok 1 - one\nnot ok 2 - two\nok 3 - three # SKIP no docker\n'
  assert.deepEqual(parseTap(tap), [
    { name: 'one', outcome: 'passed' },
    { name: 'two', outcome: 'failed' },
    { name: 'three', outcome: 'skipped', reason: 'no docker' },
  ])
})

test('Evaluate_ReasonsAreSorted', () => {
  const result = (name) => ({ name, kind: 'dotnet', soak: false, exitCode: 0, hasResults: true, matched: 0, passed: 0, failed: 0, skipped: [] })
  const verdict = evaluate([result('b'), result('a')], allowlist)
  assert.deepEqual(verdict.reasons, ['a: filter matched zero tests', 'b: filter matched zero tests'])
})

test('a failing test listed under knownFailures does not fail the verdict, an unlisted one does', () => {
  const known = { allowed: [], knownFailures: [{ test: 'PosTests.Old', reason: 'base' }] }
  const mk = (name) => ({ name: 's', kind: 'dotnet', exitCode: 1, hasResults: true, complete: true, matched: 1, passed: 0, failed: 1, skipped: [], tests: [{ name, outcome: 'failed' }] })
  assert.equal(evaluate([mk('Pako.Tests.PosTests.Old')], known).ok, true)
  assert.equal(evaluate([mk('Pako.Tests.PosTests.New')], known).ok, false)
  assert.equal(evaluate([mk('Pako.Tests.FiscalPosTests.Old')], known).ok, false)
})

const knownList = { allowed: [], knownFailures: [{ test: 'PosTests.Old', reason: 'base' }] }

async function gateWithKnown(plan) {
  const lines = []
  const code = await main(['--out', scratch()], { suites: [dotnetSuite('full')], allowlist: knownList, runner: fakeRunner(plan), env: {}, git: fakeGit, log: (l) => lines.push(l) })
  return { code, lines }
}

test('Gate_CrashedRunWithKnownFailurePresent_Fails', async () => {
  const crashed = trx([['N.PosTests.Old', 'Failed'], ['N.A.T1', 'Passed']], { outcome: 'Aborted' })
  const aborted = await gateWithKnown({ full: { exitCode: 1, trx: crashed } })
  assert.equal(aborted.code, 1)
  assert.ok(aborted.lines.some((l) => l.includes('incomplete run')))
  const noSummary = await gateWithKnown({ full: { exitCode: 1, trx: trx([['N.PosTests.Old', 'Failed']], { summary: false }) } })
  assert.equal(noSummary.code, 1)
  const shortCount = await gateWithKnown({ full: { exitCode: 1, trx: trx([['N.PosTests.Old', 'Failed']], { total: 500, executed: 500 }) } })
  assert.equal(shortCount.code, 1)
})

test('Gate_CompleteRunWithOnlyKnownFailure_Passes', async () => {
  const { code, lines } = await gateWithKnown({ full: { exitCode: 1, trx: trx([['N.PosTests.Old', 'Failed'], ['N.A.T1', 'Passed']]) } })
  assert.equal(code, 0, lines.join('\n'))
})

test('TrxCompleteness_SkipsCountInTotalNotExecuted', () => {
  assert.equal(trxCompleteness(trx([['A.B', 'Passed'], ['A.C', 'NotExecuted']])), null)
  assert.match(trxCompleteness(trx([['A.B', 'Passed']], { executed: 2 })), /executed=2/)
  assert.match(trxCompleteness(trx([['A.B', 'Passed']], { outcome: 'Error' })), /outcome is Error/)
})

test('Summary_CarriesCommitAndVerdict', async () => {
  const pass = await runGate([dotnetSuite('a')], { a: { trx: trx([['N.A.T1', 'Passed']]) } })
  const summary = JSON.parse(readFileSync(path.join(pass.out, 'summary.json'), 'utf8'))
  assert.equal(summary.commit, 'abc123')
  assert.equal(summary.dirty, false)
  assert.equal(summary.verdict, 'pass')
  const result = JSON.parse(readFileSync(path.join(pass.out, 'results', 'a.json'), 'utf8'))
  assert.equal(result.commit, 'abc123')
  assert.equal(result.verdict, 'pass')
  const fail = await runGate([dotnetSuite('a')], { a: { exitCode: 1, trx: trx([['N.A.T1', 'Failed']]) } })
  assert.equal(JSON.parse(readFileSync(path.join(fail.out, 'results', 'a.json'), 'utf8')).verdict, 'fail')
})

test('Gate_HeadMovesDuringRun_Fails', async () => {
  let calls = 0
  const moving = (args) => (args[0] === 'rev-parse' ? (calls++ === 0 ? 'abc123' : 'def456') : '')
  const lines = []
  const code = await main(['--out', scratch()], { suites: [dotnetSuite('a')], allowlist, runner: fakeRunner({ a: { trx: trx([['N.A.T1', 'Passed']]) } }), env: {}, git: moving, log: (l) => lines.push(l) })
  assert.equal(code, 1)
  assert.ok(lines.some((l) => l.includes('HEAD moved')))
})

const sefSuite = { name: 'sef-release', kind: 'check', builtin: 'sef-release' }

function controlsFileFor(version) {
  const file = path.join(scratch(), 'controls.json')
  writeFileSync(file, JSON.stringify({ controls: [{ id: 'C1', code: [`sef:src/A.cs@v${version}`], tests: [`sef:tests/A.cs@v${version}::T`] }] }))
  return file
}

async function gateSefRelease(options = {}, extra = {}) {
  const { gh, pin } = await sefReleaseFixture(options)
  const out = scratch()
  const lines = []
  const code = await main(['--out', out], {
    suites: [sefSuite, ...(extra.suites ?? [])],
    allowlist,
    runner: fakeRunner(extra.plan ?? {}),
    env: {},
    git: fakeGit,
    gh,
    sefPin: extra.pin ?? pin,
    controlsFile: extra.controlsFile ?? controlsFileFor(pin.version),
    log: (line) => lines.push(line),
  })
  return { code, out, lines, pin }
}

async function sefReleaseFails(options, fragment, extra) {
  const { code, lines } = await gateSefRelease(options, extra)
  assert.equal(code, 1, lines.join('\n'))
  assert.ok(lines.some((l) => l.includes('sef-release:') && l.includes(fragment)), lines.join('\n'))
}

test('SefRelease_GoodRelease_PassesAndRecordsTheSefPin', async () => {
  const { code, out, lines, pin } = await gateSefRelease()
  assert.equal(code, 0, lines.join('\n'))
  const summary = JSON.parse(readFileSync(path.join(out, 'summary.json'), 'utf8'))
  assert.deepEqual(summary.sef, { version: pin.version, localZipSha256: pin.localZipSha256 })
  const result = JSON.parse(readFileSync(path.join(out, 'results', 'sef-release.json'), 'utf8'))
  assert.deepEqual(result.sef, summary.sef)
  assert.match(readFileSync(path.join(out, 'summary.md'), 'utf8'), /SEF: 9\.9\.9/)
})

test('SefRelease_NoRelease_Fails', async () => {
  await sefReleaseFails({ release: false }, 'no release v9.9.9')
})

test('SefRelease_DraftRelease_Fails', async () => {
  await sefReleaseFails({ draft: true }, 'is a draft')
})

test('SefRelease_MissingZipAsset_Fails', async () => {
  await sefReleaseFails({ omit: ['Sef.Local-win-x64-{v}.zip'] }, 'no asset Sef.Local-win-x64-9.9.9.zip')
})

test('SefRelease_MissingSha256Asset_Fails', async () => {
  await sefReleaseFails({ omit: ['Sef.Local-win-x64-{v}.zip.sha256'] }, 'no asset Sef.Local-win-x64-9.9.9.zip.sha256')
})

test('SefRelease_MissingTestReportAsset_Fails', async () => {
  await sefReleaseFails({ omit: ['test-report-{v}.trx.zip'] }, 'no asset test-report-9.9.9.trx.zip')
})

test('SefRelease_ZipHashDiffersFromPin_Fails', async () => {
  await sefReleaseFails({ pinnedSha: 'f'.repeat(64) }, 'does not match sef.version.json localZipSha256')
})

test('SefRelease_Sha256AssetDiffersFromZip_Fails', async () => {
  await sefReleaseFails({ shaAsset: `${'0'.repeat(64)}  Sef.Local-win-x64-9.9.9.zip\n` }, '.sha256 names 0000')
})

test('SefRelease_TestReportWithoutSefLocalTests_Fails', async () => {
  await sefReleaseFails({ trx: { 'a.trx': GOOD_TRX['a_net10.0.trx'] } }, 'no trx for Sef.Local.Tests.dll')
})

test('SefRelease_TestReportWithoutSefTests_Fails', async () => {
  await sefReleaseFails({ trx: { 'b.trx': GOOD_TRX['b_net10.0.trx'] } }, 'no trx for Sef.Tests.dll')
})

test('SefRelease_FailedTestInReport_Fails', async () => {
  const trx = { ...GOOD_TRX, 'b_net10.0.trx': releaseTrx('sef.local.tests.dll', [['Sef.Local.Tests.X.A', 'Passed'], ['Sef.Local.Tests.X.B', 'Failed']]) }
  await sefReleaseFails({ trx }, '1 failed test(s)')
})

test('SefRelease_IncompleteTrxSummary_Fails', async () => {
  const trx = { ...GOOD_TRX, 'a_net10.0.trx': releaseTrx('sef.tests.dll', [['Sef.Tests.X.A', 'Passed']], { summary: false }) }
  await sefReleaseFails({ trx }, 'incomplete: TRX has no ResultSummary')
  const short = { ...GOOD_TRX, 'a_net10.0.trx': releaseTrx('sef.tests.dll', [['Sef.Tests.X.A', 'Passed']], { total: 300, executed: 300 }) }
  await sefReleaseFails({ trx: short }, 'incomplete: TRX Counters total=300')
})

test('SefRelease_ZeroExecutedTests_Fails', async () => {
  const trx = { ...GOOD_TRX, 'a_net10.0.trx': releaseTrx('sef.tests.dll', []) }
  await sefReleaseFails({ trx }, 'executed zero tests')
})

test('SefRelease_InvalidPinnedHash_Fails', async () => {
  await sefReleaseFails({}, 'localZipSha256 is not a sha256', { pin: { version: '9.9.9', localZipSha256: 'abc' } })
})

test('SefRelease_TagMovedToAnotherCommit_Fails', async () => {
  await sefReleaseFails({ tagAt: 'd00d000000000000000000000000000000000003' }, 'resolves to d00d000000000000000000000000000000000003')
})

test('SefRelease_PinWithoutCommit_Fails', async () => {
  const { pin } = await sefReleaseFixture()
  await sefReleaseFails({}, 'sef.version.json has no commit', { pin: { version: pin.version, localZipSha256: pin.localZipSha256 } })
})

test('SefRelease_PrereleaseFlagged_Fails', async () => {
  await sefReleaseFails({ prerelease: true }, 'is a prerelease')
})

test('SefRelease_PrereleaseVersionSuffix_Fails', async () => {
  await sefReleaseFails({ version: '9.9.9-rc.1' }, 'prerelease version 9.9.9-rc.1')
})

test('SefRelease_GhFailureDuringDownload_FailsTheCheckInsteadOfCrashing', async () => {
  const { gh, pin } = await sefReleaseFixture()
  const flaky = (args) => {
    if (args[0] === 'release' && args[1] === 'download') throw new Error('gh: rate limit exceeded')
    return gh(args)
  }
  const out = scratch()
  const lines = []
  const code = await main(['--out', out], { suites: [sefSuite], allowlist, runner: fakeRunner({}), env: {}, git: fakeGit, gh: flaky, sefPin: pin, controlsFile: controlsFileFor(pin.version), log: (l) => lines.push(l) })
  assert.equal(code, 1)
  assert.ok(lines.some((l) => l.includes('sef-release:') && l.includes('rate limit exceeded')), lines.join('\n'))
  assert.ok(existsSync(path.join(out, 'summary.json')))
})

test('SefRelease_ControlsNameAnotherVersion_Fails', async () => {
  await sefReleaseFails({}, 'controls.json names sef v0.0.9', { controlsFile: controlsFileFor('0.0.9') })
})

test('Gate_Only_RunsTheNamedSuiteAndMarksThePartialRun', async () => {
  const { gh, pin } = await sefReleaseFixture()
  const out = scratch()
  const ran = []
  const lines = []
  const code = await main(['--out', out, '--only', 'sef-release'], {
    suites: [dotnetSuite('a'), sefSuite],
    allowlist,
    runner: async (command, args) => {
      ran.push(args)
      return { exitCode: 0, stdout: '' }
    },
    env: {},
    git: fakeGit,
    gh,
    sefPin: pin,
    controlsFile: controlsFileFor(pin.version),
    log: (line) => lines.push(line),
  })
  assert.equal(code, 0, lines.join('\n'))
  assert.deepEqual(ran, [])
  const summary = JSON.parse(readFileSync(path.join(out, 'summary.json'), 'utf8'))
  assert.equal(summary.partial, true)
  assert.deepEqual(summary.only, ['sef-release'])
  assert.deepEqual(summary.suites.map((s) => s.name), ['sef-release'])
  assert.ok(lines.some((l) => l.includes('partial')))
})

test('Gate_OnlyUnknownSuite_ExitsTwo', async () => {
  const lines = []
  const code = await main(['--out', scratch(), '--only', 'nope'], { suites: [dotnetSuite('a')], allowlist, git: fakeGit, log: (l) => lines.push(l) })
  assert.equal(code, 2)
  assert.ok(lines.some((l) => l.includes('nope')))
})

test('RealSuites_SefSolutionRemoved_SefReleaseCheckAndUnitSuitePresent', () => {
  const suites = JSON.parse(readFileSync(new URL('./suites.json', import.meta.url), 'utf8'))
  assert.equal(suites.some((s) => s.name === 'sef-solution'), false)
  assert.equal(suites.some((s) => String(s.project ?? '').startsWith('sef/')), false)
  assert.deepEqual(suites[0], sefSuite)
  assert.equal(suites.find((s) => s.name === 'backend-unit')?.project, 'backend/Pako.Tests.Unit/Pako.Tests.Unit.csproj')
})
