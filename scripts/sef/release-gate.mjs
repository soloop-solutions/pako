import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { defaultRunner, describeSuites, evaluate, gateEnv, repoRoot, runSuites, writeSummary } from './run-suites.mjs'

const here = path.dirname(fileURLToPath(import.meta.url))

function writeFileEnsuring(file, content) {
  mkdirSync(path.dirname(file), { recursive: true })
  writeFileSync(file, content)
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
  const results = await runSuites(suites, { env, outDir, runner: deps.runner ?? defaultRunner, cwd: deps.cwd ?? repoRoot })
  const verdict = evaluate(results, allowlist)
  writeSummary(results, verdict, allowlist, outDir, { writeFile: writeFileEnsuring })
  log(`release gate: ${verdict.ok ? 'PASS' : 'FAIL'}`)
  for (const reason of verdict.reasons) log(`  ${reason}`)
  log(`summary: ${path.join(outDir, 'summary.md')}`)
  return verdict.ok ? 0 : 1
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main(process.argv.slice(2)).then((code) => process.exit(code))
}
