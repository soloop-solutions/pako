import { execFileSync } from 'node:child_process'
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { defaultRunner, describeSuites, evaluate, gateEnv, repoRoot, runSuites, writeSummary } from './run-suites.mjs'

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
  const outDir = outIndex >= 0 ? path.resolve(argv[outIndex + 1]) : path.join(repoRoot, 'artifacts', 'sef', 'release-gate')
  const suites = deps.suites ?? readJson(path.join(here, 'suites.json'))
  const allowlist = deps.allowlist ?? readJson(path.join(here, 'skip-allowlist.json'))
  const log = deps.log ?? ((line) => console.log(line))
  const env = deps.env ?? gateEnv()
  if (dryRun) {
    for (const line of describeSuites(suites, outDir)) log(line)
    return 0
  }
  const cwd = deps.cwd ?? repoRoot
  const build = buildInfo(deps.git ?? defaultGit, cwd)
  const results = await runSuites(suites, { env, outDir, runner: deps.runner ?? defaultRunner, cwd })
  const verdict = evaluate(results, allowlist)
  const after = buildInfo(deps.git ?? defaultGit, cwd)
  if (after.commit !== build.commit) verdict.ok = false
  if (after.commit !== build.commit) verdict.reasons.push(`HEAD moved during the run: ${build.commit} -> ${after.commit}`)
  writeSummary(results, verdict, allowlist, outDir, { writeFile: writeFileEnsuring, build })
  log(`release gate: ${verdict.ok ? 'PASS' : 'FAIL'}`)
  for (const reason of verdict.reasons) log(`  ${reason}`)
  log(`summary: ${path.join(outDir, 'summary.md')}`)
  return verdict.ok ? 0 : 1
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main(process.argv.slice(2)).then((code) => process.exit(code))
}
