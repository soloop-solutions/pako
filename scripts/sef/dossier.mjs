import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { defaultRunner, gateEnv, repoRoot as defaultRoot, runSuites } from './run-suites.mjs'

const here = path.dirname(fileURLToPath(import.meta.url))

const RUNBOOKS = ['docs/SEF_CUTOVER.md', 'docs/STOCK_SYNC.md', 'docs/AUDIT_TRAIL.md']
const AUDIT_FILE = 'docs/ATK_CERTIFICATION_AUDIT.md'
const CLIENT_FILE = 'packages/shared/src/generated/api-client.ts'
const CONTRACTS_DIR = 'sef/src/Sef.Contracts'

export class DossierError extends Error {
  constructor(problems) {
    super(problems.join('\n'))
    this.problems = problems
  }
}

function sha256(content) {
  return createHash('sha256').update(content).digest('hex')
}

function normalized(text) {
  return text.replace(/\r\n/g, '\n')
}

function readNormalized(file) {
  return normalized(readFileSync(file, 'utf8'))
}

function defaultGit(args, cwd) {
  return execFileSync('git', args, { cwd, encoding: 'utf8' }).trim()
}

function defaultVersions() {
  const tool = (command, args) => {
    try {
      return execFileSync(command, args, { encoding: 'utf8' }).trim().split('\n')[0]
    } catch {
      return 'unavailable'
    }
  }
  return { node: process.version, dotnet: tool('dotnet', ['--version']), pnpm: tool('pnpm', ['--version']) }
}

function listFiles(dir) {
  return readdirSync(dir, { withFileTypes: true })
    .filter((e) => e.name !== 'bin' && e.name !== 'obj')
    .flatMap((e) => (e.isDirectory() ? listFiles(path.join(dir, e.name)) : [path.join(dir, e.name)]))
    .sort()
}

function section(markdown, number) {
  const lines = normalized(markdown).split('\n')
  const start = lines.findIndex((l) => new RegExp(`^## ${number}\\.`).test(l))
  if (start < 0) return null
  const end = lines.findIndex((l, i) => i > start && /^## /.test(l))
  return `${lines.slice(start, end < 0 ? lines.length : end).join('\n').trimEnd()}\n`
}

function partialClassNames(file) {
  try {
    return [...readFileSync(file, 'utf8').matchAll(/\bpartial\s+class\s+(\w+)/g)].map((m) => m[1])
  } catch {
    return []
  }
}

function testMatches(root, file, method, fqn) {
  const classNames = [path.basename(file).replace(/\.cs$/, ''), ...partialClassNames(path.join(root, file))]
  return classNames.some((className) => {
    const suffix = `.${className}.${method}`
    return fqn === `${className}.${method}` || fqn.endsWith(suffix) || fqn.includes(`${suffix}(`)
  })
}

function readJsonOrNull(file) {
  try {
    return JSON.parse(readFileSync(file, 'utf8'))
  } catch {
    return null
  }
}

export function loadEvidence(resultsDir, { sha, allowStaleCommit = false, allowDirty = false }) {
  const nested = path.join(resultsDir, 'results')
  const base = existsSync(nested) ? nested : resultsDir
  const summary = readJsonOrNull(path.join(base === nested ? resultsDir : path.dirname(resultsDir), 'summary.json'))
  const problems = []
  if (!summary) problems.push(`results: no summary.json next to ${base}: run pnpm sef:release-gate first`)
  else {
    if (summary.verdict !== 'pass') problems.push(`results: release gate verdict is ${summary.verdict ?? 'missing'}, not pass`)
    if (!summary.commit) problems.push('results: summary.json does not name the commit it ran on')
    else if (summary.commit !== sha && !allowStaleCommit) problems.push(`results: gate ran on ${summary.commit}, HEAD is ${sha}: re-run the gate or pass --allow-stale-commit`)
    if (summary.dirty && !allowDirty) problems.push('results: gate ran on a dirty working tree: pass --allow-dirty to accept')
  }
  const evidence = {}
  for (const file of readdirSync(base).filter((f) => f.endsWith('.json') && f !== 'summary.json').sort()) {
    const data = JSON.parse(readFileSync(path.join(base, file), 'utf8'))
    if (!data.name || !Array.isArray(data.tests)) continue
    if (summary && (data.commit !== summary.commit || data.verdict !== summary.verdict)) problems.push(`results: ${file} is from another gate run than summary.json`)
    evidence[data.name] = data.tests.map((t) => ({ name: t.name, outcome: t.outcome }))
  }
  if (problems.length > 0) throw new DossierError(problems.sort())
  return { evidence, commit: summary.commit }
}

export function validateControls(controls, evidence, root) {
  const problems = []
  const all = Object.values(evidence).flat()
  for (const control of controls) {
    if (control.status === 'pending') continue
    if (!control.tests || control.tests.length === 0) {
      problems.push(`control ${control.id}: no test mapped`)
      continue
    }
    if (!control.code || control.code.length === 0) problems.push(`control ${control.id}: no code path mapped`)
    for (const codePath of control.code ?? []) {
      if (!existsSync(path.join(root, codePath))) problems.push(`control ${control.id}: code path missing: ${codePath}`)
    }
    for (const ref of control.tests) {
      const [file, method] = ref.split('::')
      const full = path.join(root, file ?? '')
      if (!method || !existsSync(full)) {
        problems.push(`control ${control.id}: test file missing: ${file}`)
        continue
      }
      if (!readFileSync(full, 'utf8').includes(`${method}(`)) {
        problems.push(`control ${control.id}: test not found in ${file}: ${method}`)
        continue
      }
      const found = all.filter((t) => testMatches(root, file, method, t.name))
      if (found.length === 0) problems.push(`control ${control.id}: test missing from results: ${ref}`)
      else if (found.some((t) => t.outcome === 'skipped')) problems.push(`control ${control.id}: test skipped: ${ref}`)
      else if (found.some((t) => t.outcome !== 'passed')) problems.push(`control ${control.id}: test did not pass: ${ref}`)
    }
  }
  return problems.sort()
}

function contractHashes(root) {
  const client = path.join(root, CLIENT_FILE)
  const dir = path.join(root, CONTRACTS_DIR)
  const sefFiles = existsSync(dir) ? listFiles(dir).filter((f) => !/\.(dll|pdb)$/.test(f)) : []
  const sef = sefFiles.map((f) => ({ file: path.relative(root, f).split(path.sep).join('/'), sha256: sha256(readNormalized(f)) }))
  return {
    apiClient: { file: CLIENT_FILE, sha256: existsSync(client) ? sha256(readNormalized(client)) : null },
    sefContracts: { files: sef, sha256: sha256(sef.map((e) => `${e.sha256}  ${e.file}`).join('\n')) },
  }
}

function controlsMarkdown(controls, evidence, root) {
  const all = Object.values(evidence).flat()
  const lines = ['# Controls', '']
  for (const c of controls) {
    lines.push(`## ${c.id}`, '', c.title, '', `Article: ${c.article}`, '')
    if (c.status === 'pending') {
      lines.push(`Status: ${c.pendingNote ?? 'pending'}`, '')
      continue
    }
    lines.push('Code:', ...c.code.map((p) => `- ${p}`), '', 'Tests:')
    for (const ref of c.tests) {
      const [file, method] = ref.split('::')
      const found = all.find((t) => testMatches(root, file, method, t.name))
      lines.push(`- ${ref}: ${found ? found.outcome : 'missing'}`)
    }
    lines.push('')
  }
  return lines.join('\n')
}

function checklistMarkdown(items, root) {
  const lines = ['# ATK application checklist', '', '| Item | Status | Covered by |', '| --- | --- | --- |']
  for (const i of items) lines.push(`| ${i.title} | ${i.status} | ${i.doc} |`)
  const pending = items.filter((i) => i.status !== 'done')
  lines.push('', `## Pending (${pending.length})`, '')
  for (const i of pending) lines.push(`- ${i.title}: ${i.status}`)
  lines.push('')
  const missing = items.filter((i) => !existsSync(path.join(root, i.doc))).map((i) => `checklist ${i.id}: doc missing: ${i.doc}`)
  return { text: lines.join('\n'), missing }
}

function manifestOf(files) {
  return `${Object.keys(files)
    .sort()
    .map((rel) => `${sha256(files[rel])}  ${rel}`)
    .join('\n')}\n`
}

export async function buildDossier({
  root = defaultRoot,
  outRoot = path.join(root, 'artifacts', 'sef', 'dossier'),
  resultsDir = null,
  allowDirty = false,
  allowStaleCommit = false,
  git = defaultGit,
  versions = defaultVersions,
  runner = defaultRunner,
  suites = JSON.parse(readFileSync(path.join(here, 'suites.json'), 'utf8')),
  controlsFile = path.join(root, 'docs', 'certification', 'controls.json'),
  checklistFile = path.join(root, 'docs', 'certification', 'atk-checklist.json'),
} = {}) {
  const dirty = git(['status', '--porcelain', '--untracked-files=no'], root) !== ''
  if (dirty && !allowDirty) throw new DossierError(['working tree is dirty: commit first or pass --allow-dirty'])
  const sha = git(['rev-parse', 'HEAD'], root)
  const commitDate = git(['show', '-s', '--format=%cI', 'HEAD'], root)
  const short = sha.slice(0, 9)

  const controls = JSON.parse(readFileSync(controlsFile, 'utf8')).controls
  const items = JSON.parse(readFileSync(checklistFile, 'utf8')).items

  let evidence
  let resultsCommit = sha
  if (resultsDir) ({ evidence, commit: resultsCommit } = loadEvidence(resultsDir, { sha, allowStaleCommit, allowDirty }))
  else {
    const scratchDir = path.join(outRoot, '.run')
    const fiscal = suites.filter((s) => s.fiscal)
    const results = await runSuites(fiscal, { env: gateEnv(), outDir: scratchDir, runner, cwd: root })
    evidence = Object.fromEntries(results.map((r) => [r.name, r.tests.map((t) => ({ name: t.name, outcome: t.outcome }))]))
    rmSync(scratchDir, { recursive: true, force: true })
  }

  const checklist = checklistMarkdown(items, root)
  const problems = [...validateControls(controls, evidence, root), ...checklist.missing]
  if (problems.length > 0) throw new DossierError(problems)

  const files = {}
  files['build.json'] = `${JSON.stringify({ commit: sha, commitDate, dirty, resultsCommit, staleResults: resultsCommit !== sha, versions: versions() }, null, 2)}\n`
  files['contract.json'] = `${JSON.stringify(contractHashes(root), null, 2)}\n`
  for (const name of Object.keys(evidence).sort()) {
    const tests = [...evidence[name]].sort((a, b) => a.name.localeCompare(b.name))
    files[`evidence/${name}.json`] = `${JSON.stringify({ suite: name, tests }, null, 2)}\n`
  }
  files['controls.md'] = controlsMarkdown(controls, evidence, root)
  files['atk-checklist.md'] = checklist.text
  for (const doc of RUNBOOKS) files[`runbooks/${path.basename(doc)}`] = readNormalized(path.join(root, doc))
  const audit = section(readFileSync(path.join(root, AUDIT_FILE), 'utf8'), 18)
  if (audit === null) throw new DossierError([`${AUDIT_FILE}: section 18 not found`])
  files['runbooks/ATK_CERTIFICATION_AUDIT_section18.md'] = audit

  const outDir = path.join(outRoot, short)
  rmSync(outDir, { recursive: true, force: true })
  for (const [rel, content] of Object.entries(files)) {
    const target = path.join(outDir, rel)
    mkdirSync(path.dirname(target), { recursive: true })
    writeFileSync(target, content)
  }
  writeFileSync(path.join(outDir, 'MANIFEST.sha256'), manifestOf(files))
  return { outDir, short, dirty }
}

export async function main(argv, deps = {}) {
  const log = deps.log ?? ((line) => console.log(line))
  const resultsIndex = argv.indexOf('--results')
  try {
    const built = await buildDossier({
      ...deps,
      resultsDir: resultsIndex >= 0 ? path.resolve(argv[resultsIndex + 1]) : null,
      allowDirty: argv.includes('--allow-dirty'),
      allowStaleCommit: argv.includes('--allow-stale-commit'),
    })
    log(`dossier: ${built.outDir}`)
    return 0
  } catch (error) {
    if (!(error instanceof DossierError)) throw error
    for (const problem of error.problems) log(`dossier: ${problem}`)
    return 1
  }
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main(process.argv.slice(2)).then((code) => process.exit(code))
}
