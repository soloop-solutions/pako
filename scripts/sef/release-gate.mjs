import { execFileSync } from 'node:child_process'
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { defaultRunner, describeSuites, evaluate, gateEnv, repoRoot, runSuites, writeSummary } from './run-suites.mjs'
import { checkControlsPin, checkSefRelease, defaultGh } from './sef-release.mjs'

const here = path.dirname(fileURLToPath(import.meta.url))

function writeFileEnsuring(file, content) {
  mkdirSync(path.dirname(file), { recursive: true })
  writeFileSync(file, content)
}

function defaultGit(args, cwd) {
  return execFileSync('git', args, { cwd, encoding: 'utf8' }).trim()
}

export function buildInfo(git, cwd) {
  return {
    commit: git(['rev-parse', 'HEAD'], cwd),
    dirty: git(['status', '--porcelain', '--untracked-files=no'], cwd) !== '',
  }
}

function readJson(file) {
  return JSON.parse(readFileSync(file, 'utf8'))
}

export async function main(argv, deps = {}) {
  const dryRun = argv.includes('--dry-run')
  const outIndex = argv.indexOf('--out')
  const onlyIndex = argv.indexOf('--only')
  const only = onlyIndex >= 0 ? (argv[onlyIndex + 1] ?? '').split(',').filter(Boolean) : null
  const defaultOut = path.join(repoRoot, 'artifacts', 'sef', only ? 'release-gate-partial' : 'release-gate')
  const outDir = outIndex >= 0 ? path.resolve(argv[outIndex + 1]) : defaultOut
  const allSuites = deps.suites ?? readJson(path.join(here, 'suites.json'))
  const allowlist = deps.allowlist ?? readJson(path.join(here, 'skip-allowlist.json'))
  const log = deps.log ?? ((line) => console.log(line))
  const env = deps.env ?? gateEnv()
  const unknown = (only ?? []).filter((name) => !allSuites.some((s) => s.name === name))
  if (only && (only.length === 0 || unknown.length > 0)) {
    log(`release gate: --only names no known suite: ${unknown.join(', ') || '(none)'}`)
    return 2
  }
  const suites = only ? allSuites.filter((s) => only.includes(s.name)) : allSuites
  if (dryRun) {
    for (const line of describeSuites(suites, outDir)) log(line)
    return 0
  }
  const cwd = deps.cwd ?? repoRoot
  const build = buildInfo(deps.git ?? defaultGit, cwd)
  const pin = deps.sefPin ?? readJson(path.join(cwd, 'sef.version.json'))
  const sef = { version: pin.version, localZipSha256: pin.localZipSha256 }
  const controlsFile = deps.controlsFile ?? path.join(cwd, 'docs', 'certification', 'controls.json')
  const builtins = {
    'sef-release': async () => {
      const release = await checkSefRelease({ ...sef, commit: pin.commit, gh: deps.gh ?? defaultGh })
      return { ...release, problems: [...release.problems, ...checkControlsPin({ version: pin.version, controlsFile })] }
    },
  }
  const results = await runSuites(suites, { env, outDir, runner: deps.runner ?? defaultRunner, cwd, builtins })
  const verdict = evaluate(results, allowlist)
  const after = buildInfo(deps.git ?? defaultGit, cwd)
  if (after.commit !== build.commit) verdict.ok = false
  if (after.commit !== build.commit) verdict.reasons.push(`HEAD moved during the run: ${build.commit} -> ${after.commit}`)
  writeSummary(results, verdict, allowlist, outDir, { writeFile: writeFileEnsuring, build, sef, only })
  log(`release gate${only ? ` (partial: ${only.join(', ')})` : ''}: ${verdict.ok ? 'PASS' : 'FAIL'}`)
  for (const reason of verdict.reasons) log(`  ${reason}`)
  log(`summary: ${path.join(outDir, 'summary.md')}`)
  return verdict.ok ? 0 : 1
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main(process.argv.slice(2)).then((code) => process.exit(code))
}
