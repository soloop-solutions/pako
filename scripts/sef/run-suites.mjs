import { spawn } from 'node:child_process'
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

export const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..')

const DEFAULT_POSTGRES = 'Host=localhost;Port=5434;Database=pako_dev;Username=postgres;Password=postgres'

function unescapeXml(text) {
  return text
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&quot;/g, '"')
    .replace(/&apos;/g, "'")
    .replace(/&amp;/g, '&')
}

function attribute(tag, name) {
  const match = new RegExp(`\\s${name}="([^"]*)"`).exec(tag)
  return match ? unescapeXml(match[1]) : null
}

export function parseTrx(xml) {
  const tests = []
  const pattern = /<UnitTestResult\b([^>]*?)(\/>|>([\s\S]*?)<\/UnitTestResult>)/g
  for (const match of xml.matchAll(pattern)) {
    const name = attribute(match[1], 'testName')
    const outcome = attribute(match[1], 'outcome')
    if (!name) continue
    const body = match[3] ?? ''
    const message = /<Message>([\s\S]*?)<\/Message>/.exec(body)
    if (outcome === 'Passed') tests.push({ name, outcome: 'passed' })
    else if (outcome === 'Failed' || outcome === 'Error' || outcome === 'Timeout' || outcome === 'Aborted') tests.push({ name, outcome: 'failed' })
    else tests.push({ name, outcome: 'skipped', reason: message ? unescapeXml(message[1]).trim() : '' })
  }
  return tests
}

const INCOMPLETE_COUNTERS = ['aborted', 'passedButRunAborted', 'notRunnable', 'disconnected', 'inProgress', 'pending']

export function trxCompleteness(xml) {
  const tests = parseTrx(xml)
  const summary = /<ResultSummary\b([^>]*)>/.exec(xml)
  if (!summary) return 'TRX has no ResultSummary (run did not finish)'
  const outcome = attribute(summary[1], 'outcome')
  if (outcome !== 'Completed' && outcome !== 'Failed') return `TRX run outcome is ${outcome ?? 'missing'}`
  const counters = /<Counters\b([^>]*?)\/?>/.exec(xml)
  if (!counters) return 'TRX has no Counters'
  const count = (name) => Number(attribute(counters[1], name) ?? 'NaN')
  const total = count('total')
  const executed = count('executed')
  if (!Number.isFinite(total) || !Number.isFinite(executed)) return 'TRX Counters lack total/executed'
  for (const name of INCOMPLETE_COUNTERS) if (count(name) > 0) return `TRX Counters report ${name}=${count(name)}`
  if (total !== tests.length) return `TRX Counters total=${total} but ${tests.length} results recorded`
  const ran = tests.filter((t) => t.outcome !== 'skipped').length
  if (executed !== ran) return `TRX Counters executed=${executed} but ${ran} results ran`
  if (/test run was aborted|test host process crashed/i.test(xml)) return 'TRX reports an aborted run'
  return null
}

export function parseVitestJson(text) {
  const data = JSON.parse(text)
  const tests = []
  for (const file of data.testResults ?? []) {
    const base = path.basename(file.name ?? '')
    for (const assertion of file.assertionResults ?? []) {
      const name = `${base}::${assertion.fullName ?? assertion.title}`
      if (assertion.status === 'passed') tests.push({ name, outcome: 'passed' })
      else if (assertion.status === 'failed') tests.push({ name, outcome: 'failed' })
      else tests.push({ name, outcome: 'skipped', reason: assertion.status ?? '' })
    }
  }
  return tests
}

export function parseTap(text) {
  const tests = []
  for (const line of text.split(/\r?\n/)) {
    const match = /^\s*(not ok|ok) \d+ - (.*?)(?: # (SKIP|TODO)\b ?(.*))?$/.exec(line)
    if (!match) continue
    const name = match[2].trim()
    if (match[3]) tests.push({ name, outcome: 'skipped', reason: (match[4] ?? '').trim() })
    else tests.push({ name, outcome: match[1] === 'ok' ? 'passed' : 'failed' })
  }
  return tests
}

function readTextOrNull(file) {
  try {
    return readFileSync(file, 'utf8')
  } catch {
    return null
  }
}

function suiteCommand(suite, outDir) {
  if (suite.builtin) return { builtin: suite.builtin }
  if (suite.kind === 'dotnet') {
    const resultsDir = path.join(outDir, 'trx', suite.name)
    const args = ['test', suite.project, '--logger', 'trx', '--results-directory', resultsDir]
    if (suite.filter) args.push('--filter', suite.filter)
    return { command: 'dotnet', args, resultsDir }
  }
  if (suite.kind === 'vitest') {
    const outputFile = path.join(outDir, 'vitest', `${suite.name}.json`)
    return { command: 'pnpm', args: [...suite.args, '--reporter=json', `--outputFile=${outputFile}`], outputFile }
  }
  if (suite.kind === 'tap') return { command: suite.command, args: [...suite.args, '--test-reporter=tap'] }
  return { command: suite.command, args: suite.args }
}

export function describeSuites(suites, outDir) {
  return suites.map((suite) => {
    const { command, args, builtin } = suiteCommand(suite, outDir)
    if (builtin) return `${suite.name}: builtin check ${builtin}`
    return `${suite.name}: ${[command, ...args].join(' ')}`
  })
}

function collectTests(suite, planned, stdout) {
  if (suite.kind === 'dotnet') {
    if (!existsSync(planned.resultsDir)) return { tests: null, incomplete: null }
    const files = readdirSync(planned.resultsDir).filter((f) => f.endsWith('.trx')).sort()
    if (files.length === 0) return { tests: null, incomplete: null }
    const xmls = files.map((f) => readFileSync(path.join(planned.resultsDir, f), 'utf8'))
    const incomplete = xmls.map(trxCompleteness).find((r) => r !== null) ?? null
    return { tests: xmls.flatMap(parseTrx), incomplete }
  }
  if (suite.kind === 'vitest') {
    const text = readTextOrNull(planned.outputFile)
    return { tests: text === null ? null : parseVitestJson(text), incomplete: null }
  }
  if (suite.kind === 'tap') {
    const tests = parseTap(stdout)
    return { tests: tests.length === 0 ? null : tests, incomplete: null }
  }
  return { tests: null, incomplete: null }
}

export function defaultRunner(command, args, { env, cwd }) {
  return new Promise((resolve) => {
    const child = spawn(command, args, { env, cwd, stdio: ['ignore', 'pipe', 'inherit'] })
    let stdout = ''
    child.stdout.on('data', (chunk) => {
      stdout += chunk
      process.stdout.write(chunk)
    })
    child.on('error', () => resolve({ exitCode: 127, stdout }))
    child.on('close', (code) => resolve({ exitCode: code ?? 1, stdout }))
  })
}

async function runBuiltin(suite, builtins, { env, cwd }) {
  const check = builtins[suite.builtin]
  let outcome
  try {
    outcome = check ? await check({ env, cwd }) : { problems: [`unknown builtin check ${suite.builtin}`] }
  } catch (error) {
    outcome = { problems: [`check failed: ${error.message}`] }
  }
  const problems = [...(outcome.problems ?? [])].sort()
  return {
    name: suite.name,
    kind: suite.kind,
    soak: false,
    fiscal: suite.fiscal === true,
    exitCode: problems.length === 0 ? 0 : 1,
    hasResults: false,
    complete: null,
    incomplete: null,
    matched: null,
    passed: 0,
    failed: 0,
    skipped: [],
    tests: [],
    problems,
  }
}

export async function runSuites(suites, { env = process.env, outDir, runner = defaultRunner, cwd = repoRoot, builtins = {} } = {}) {
  const results = []
  for (const suite of suites) {
    const planned = suiteCommand(suite, outDir)
    if (planned.builtin) {
      results.push(await runBuiltin(suite, builtins, { env, cwd }))
      continue
    }
    if (planned.resultsDir) {
      rmSync(planned.resultsDir, { recursive: true, force: true })
      mkdirSync(planned.resultsDir, { recursive: true })
    }
    if (planned.outputFile) {
      rmSync(planned.outputFile, { force: true })
      mkdirSync(path.dirname(planned.outputFile), { recursive: true })
    }
    const suiteEnv = { ...env, ...(suite.env ?? {}) }
    const { exitCode, stdout } = await runner(planned.command, planned.args, { env: suiteEnv, cwd })
    const { tests, incomplete } = collectTests(suite, planned, stdout ?? '')
    const counted = suite.kind !== 'check'
    const list = tests ?? []
    results.push({
      name: suite.name,
      kind: suite.kind,
      soak: suite.soak === true,
      fiscal: suite.fiscal === true,
      exitCode,
      hasResults: tests !== null,
      complete: suite.kind === 'dotnet' ? tests !== null && incomplete === null : null,
      incomplete,
      matched: counted ? list.length : null,
      passed: list.filter((t) => t.outcome === 'passed').length,
      failed: list.filter((t) => t.outcome === 'failed').length,
      skipped: list
        .filter((t) => t.outcome === 'skipped')
        .map((t) => ({ test: t.name, reason: t.reason ?? '' }))
        .sort((a, b) => a.test.localeCompare(b.test)),
      tests: [...list].sort((a, b) => a.name.localeCompare(b.name)),
    })
  }
  return results
}

export function gateEnv(base = process.env) {
  return {
    ...base,
    PAKO_SOAK: '1',
    PAKO_TEST_POSTGRES_CONNECTION: base.PAKO_TEST_POSTGRES_CONNECTION ?? DEFAULT_POSTGRES,
  }
}

export function allowlisted(allowlist, testName) {
  return (allowlist.allowed ?? []).find((entry) => testName.includes(entry.test)) ?? null
}

export function knownFailure(allowlist, testName) {
  return (allowlist.knownFailures ?? []).find((entry) => testName === entry.test || testName.endsWith(`.${entry.test}`)) ?? null
}

export function evaluate(results, allowlist) {
  const reasons = []
  for (const r of results) {
    const counted = r.kind !== 'check'
    const unexpected = (r.tests ?? []).filter((t) => t.outcome === 'failed' && !knownFailure(allowlist, t.name)).length
    const failing = r.tests ? unexpected : r.failed
    if (r.problems) {
      for (const problem of r.problems) reasons.push(`${r.name}: ${problem}`)
      continue
    }
    if (r.incomplete) reasons.push(`${r.name}: incomplete run: ${r.incomplete}`)
    if (r.exitCode !== 0 && !r.hasResults) reasons.push(`${r.name}: exit code ${r.exitCode} and no test results`)
    else if (r.exitCode !== 0 && r.failed === 0) reasons.push(`${r.name}: exit code ${r.exitCode} with no failing test reported`)
    else if (r.exitCode !== 0 && failing === 0 && r.complete !== true) reasons.push(`${r.name}: exit code ${r.exitCode} and the run is not proven complete`)
    if (failing > 0) reasons.push(`${r.name}: ${failing} failing test(s)`)
    if (counted && r.exitCode === 0 && r.matched === 0) reasons.push(`${r.name}: filter matched zero tests`)
    for (const s of r.skipped) {
      if (allowlisted(allowlist, s.test)) continue
      const hint = r.soak ? ' (soak suite skipped: PAKO_SOAK must be 1)' : ''
      reasons.push(`${r.name}: skipped test not in allowlist: ${s.test}${hint}`)
    }
  }
  reasons.sort()
  return { ok: reasons.length === 0, reasons }
}

export function writeSummary(results, verdict, allowlist, outDir, { writeFile, build = { commit: null, dirty: null }, sef = null, only = null }) {
  const suites = results.map((r) => ({
    name: r.name,
    exitCode: r.exitCode,
    matched: r.matched,
    passed: r.passed,
    failed: r.failed,
    skipped: r.skipped.map((s) => ({
      test: s.test,
      reason: s.reason,
      allowlisted: allowlisted(allowlist, s.test)?.reason ?? null,
    })),
  }))
  const verdictText = verdict.ok ? 'pass' : 'fail'
  const head = { commit: build.commit, dirty: build.dirty, verdict: verdictText, sef, ...(only ? { partial: true, only } : {}) }
  const json = `${JSON.stringify({ ...head, reasons: verdict.reasons, suites }, null, 2)}\n`
  const lines = ['# SEF release gate', '', `Verdict: ${verdict.ok ? 'PASS' : 'FAIL'}`, '', `Commit: ${build.commit ?? 'unknown'}${build.dirty ? ' (dirty)' : ''}`, '']
  if (sef) lines.push(`SEF: ${sef.version} (Sef.Local zip sha256 ${sef.localZipSha256})`, '')
  if (only) lines.push(`Partial run: only ${only.join(', ')}. Not a release verdict.`, '')
  if (verdict.reasons.length > 0) {
    lines.push('## Reasons', '')
    for (const reason of verdict.reasons) lines.push(`- ${reason}`)
    lines.push('')
  }
  lines.push('## Suites', '', '| Suite | Exit | Matched | Passed | Failed | Skipped |', '| --- | --- | --- | --- | --- | --- |')
  for (const s of suites) lines.push(`| ${s.name} | ${s.exitCode} | ${s.matched ?? '-'} | ${s.passed} | ${s.failed} | ${s.skipped.length} |`)
  const allowed = suites.flatMap((s) => s.skipped.filter((k) => k.allowlisted).map((k) => ({ suite: s.name, ...k })))
  if (allowed.length > 0) {
    lines.push('', '## Allowlisted skips', '')
    for (const k of allowed) lines.push(`- ${k.suite}: ${k.test} (${k.allowlisted})`)
  }
  const known = results.flatMap((r) => (r.tests ?? []).filter((t) => t.outcome === 'failed' && knownFailure(allowlist, t.name)).map((t) => ({ suite: r.name, test: t.name, reason: knownFailure(allowlist, t.name).reason })))
  if (known.length > 0) {
    lines.push('', '## Known failures (pre-existing, outside SEF)', '')
    for (const k of known) lines.push(`- ${k.suite}: ${k.test} (${k.reason})`)
  }
  lines.push('')
  writeFile(path.join(outDir, 'summary.json'), json)
  writeFile(path.join(outDir, 'summary.md'), lines.join('\n'))
  for (const r of results) {
    writeFile(path.join(outDir, 'results', `${r.name}.json`), `${JSON.stringify({ name: r.name, commit: build.commit, dirty: build.dirty, verdict: verdictText, sef, ...(only ? { partial: true } : {}), fiscal: r.fiscal, tests: r.tests }, null, 2)}\n`)
  }
}
