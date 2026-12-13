import assert from 'node:assert/strict'
import { mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { test } from 'node:test'
import { main } from './release-gate.mjs'
import { evaluate, parseTap, parseTrx, parseVitestJson, trxCompleteness } from './run-suites.mjs'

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
