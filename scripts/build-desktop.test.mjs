import assert from 'node:assert/strict'
import path from 'node:path'
import { test } from 'node:test'
import { readFileSync } from 'node:fs'
import { ATK_TEST_HOST, DEV_LICENSE_PUBLIC_KEY, SEF_PUBLISHED_FILES, atkConfigGuard, isAtkTestHost, VC_RUNTIME_DLLS, buildPaths, cscLinkIsPath, dotnetPublishArgs, electronBuilderEnv, licenseKeyGuard, parseLicensePublicKey, planSteps, pnpmCommand, runSteps, signingEnv, vcRuntimeDir, webBuildEnv } from './build-desktop.mjs'

const root = path.join(path.sep, 'repo with space')
const paths = buildPaths(root)

function recorder({ failOn } = {}) {
  const calls = []
  const record = (entry) => {
    calls.push(entry)
    if (failOn && entry.includes(failOn)) throw new Error(`boom at ${failOn}`)
  }
  const run = async (command, args, opts) => record(`run ${command} ${args.join(' ')} @${path.relative(root, opts.cwd) || '.'}${opts.env.VITE_API_BASE_URL === '/' ? ' VITE_API_BASE_URL=/' : ''}`)
  const files = {
    remove: async (p) => record(`remove ${path.relative(root, p)}`),
    copyDir: async (from, to) => record(`copy ${path.relative(root, from)} -> ${path.relative(root, to)}`),
    requireFile: async (p) => record(`require ${path.relative(root, p)}`),
    copyFile: async (from, to) => record(`copyFile ${from} -> ${path.relative(root, to)}`),
    writeFile: async (p, content) => record(`write ${path.relative(root, p)} ${content}`),
  }
  const fetchPg = async ({ outDir }) => record(`fetch-postgres ${path.relative(root, outDir)}`)
  const fetchSef = async ({ version, sha256, outDir, token }) => record(`fetch-sef ${version} ${sha256} ${path.relative(root, outDir)} token=${token}`)
  return { calls, run, files, fetchPg, fetchSef }
}

const env = { PATH: '/bin', npm_execpath: '/pnpm/bin/pnpm.cjs', PAKO_VCRUNTIME_DIR: '/crt' }

function keySource(bytes) {
  const hex = bytes.map((b) => `0x${b.toString(16).padStart(2, '0')}`).join(', ')
  return `namespace Pako.Domain.Desktop;\n\npublic static class LicensePublicKey\n{\n    public static ReadOnlySpan<byte> Value => new byte[]\n    {\n        ${hex}\n    };\n}\n`
}

const productionKey = DEV_LICENSE_PUBLIC_KEY.map((b, i) => (b + 17 * (i + 1)) % 256)
const readLicenseKey = () => keySource(productionKey)
const sefVersion = { version: '9.9.9', localZipSha256: 'c'.repeat(64) }
const getToken = () => 'tok'

test('Build_RunsStepsInOrder', async () => {
  const r = recorder()
  await runSteps(planSteps({ paths, env, run: r.run, files: r.files, fetchPg: r.fetchPg, fetchSef: r.fetchSef, sefVersion, getToken, readLicenseKey, log: () => {} }), () => {})

  const api = path.join('apps', 'desktop', 'resources', 'api')
  const sef = path.join('apps', 'desktop', 'resources', 'sef')
  assert.deepEqual(r.calls, [
    `remove ${api}`,
    `run dotnet publish ${paths.apiProject} -r win-x64 --self-contained -c Release -o ${paths.apiOut} @.`,
    `require ${path.join(api, 'Pako.Api.exe')}`,
    `run ${process.execPath} /pnpm/bin/pnpm.cjs --filter web exec vite build @. VITE_API_BASE_URL=/`,
    `require ${path.join('apps', 'web', 'dist', 'index.html')}`,
    `remove ${path.join(api, 'wwwroot')}`,
    `copy ${path.join('apps', 'web', 'dist')} -> ${path.join(api, 'wwwroot')}`,
    `remove ${sef}`,
    `fetch-sef 9.9.9 ${'c'.repeat(64)} ${sef} token=tok`,
    `require ${path.join(sef, 'Sef.Local.exe')}`,
    `require ${path.join(sef, 'e_sqlite3.dll')}`,
    `fetch-postgres ${path.join('apps', 'desktop', 'resources', 'pg')}`,
    ...['vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll'].map(
      (dll) => `copyFile ${path.join('/crt', dll)} -> ${path.join('apps', 'desktop', 'resources', 'pg', 'bin', dll)}`,
    ),
    `run ${process.execPath} /pnpm/bin/pnpm.cjs --filter @pako/desktop build @.`,
    `run ${process.execPath} /pnpm/bin/pnpm.cjs exec electron-builder --win nsis --x64 --publish never --config electron-builder.yml @${path.join('apps', 'desktop')}`,
  ])
})

test('Build_FailsFast_NamingTheStep', async () => {
  const r = recorder({ failOn: '--filter web exec vite build' })
  await assert.rejects(
    runSteps(planSteps({ paths, env, run: r.run, files: r.files, fetchPg: r.fetchPg, fetchSef: r.fetchSef, sefVersion, getToken, readLicenseKey, log: () => {} }), () => {}),
    /step "build web \(VITE_API_BASE_URL=\/, same origin\)" failed: boom/,
  )
  assert.equal(r.calls.some((c) => c.startsWith('copy') || c.startsWith('fetch-postgres') || c.includes('electron-builder')), false)
})

test('Build_PublishArgs_AreSelfContainedWinX64Release', () => {
  assert.deepEqual(dotnetPublishArgs(paths).slice(0, 7), [
    'publish',
    path.join(root, 'backend', 'Pako.Api', 'Pako.Api.csproj'),
    '-r',
    'win-x64',
    '--self-contained',
    '-c',
    'Release',
  ])
})

test('Build_WebEnv_SetsTheSameOriginSentinel_WithoutMutatingInput', () => {
  const input = { VITE_API_BASE_URL: 'http://127.0.0.1:5248', X: '1' }
  assert.deepEqual(webBuildEnv(input), { VITE_API_BASE_URL: '/', X: '1' })
  assert.notEqual(webBuildEnv(input).VITE_API_BASE_URL, '')
  assert.equal(input.VITE_API_BASE_URL, 'http://127.0.0.1:5248')
})

test('Build_Signing_SkipsWithLoudWarning_WhenNoCertificate', () => {
  const unsigned = signingEnv({ PATH: '/bin' })
  assert.match(unsigned.warning, /NOT be signed/)
  assert.equal(unsigned.env.CSC_IDENTITY_AUTO_DISCOVERY, 'false')

  const signed = signingEnv({ WIN_CSC_LINK: 'C:\\certs\\pako.pfx', WIN_CSC_KEY_PASSWORD: 'pw' })
  assert.equal(signed.warning, null)
  assert.equal(signed.env.WIN_CSC_LINK, 'C:\\certs\\pako.pfx')

  assert.throws(() => signingEnv({ WIN_CSC_LINK: 'C:\\certs\\pako.pfx' }), /WIN_CSC_KEY_PASSWORD/)
})

test('Build_SignedBuild_RequiresTheCertificateFile', async () => {
  const r = recorder()
  const signedEnv = { ...env, WIN_CSC_LINK: '/certs/pako.pfx', WIN_CSC_KEY_PASSWORD: 'pw' }
  const steps = planSteps({ paths, env: signedEnv, run: r.run, files: r.files, fetchPg: r.fetchPg, fetchSef: r.fetchSef, sefVersion, getToken, readLicenseKey, log: () => {} })
  await steps.at(-1).run()
  assert.deepEqual(r.calls.slice(0, 1), [`require ${path.relative(root, '/certs/pako.pfx')}`])
})

test('Build_PnpmCommand_UsesTheRunningPnpm', () => {
  assert.deepEqual(pnpmCommand({ npm_execpath: '/x/pnpm.cjs' }, '/node'), { command: '/node', prefix: ['/x/pnpm.cjs'] })
  assert.deepEqual(pnpmCommand({}, '/node'), { command: 'pnpm', prefix: [] })
  assert.deepEqual(pnpmCommand({ npm_execpath: '/x/npm-cli.js' }, '/node'), { command: 'pnpm', prefix: [] })
})

test('Build_VcRuntime_ComesFromEnvironment_OrFailsBeforeAnyWork', async () => {
  assert.deepEqual(VC_RUNTIME_DLLS, ['vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll'])
  assert.equal(vcRuntimeDir({ PAKO_VCRUNTIME_DIR: '/crt' }), '/crt')
  assert.equal(
    vcRuntimeDir({ VCToolsRedistDir: 'C:/VS/VC/Redist/MSVC/14.40.33807/' }),
    path.join('C:/VS/VC/Redist/MSVC/14.40.33807/', 'x64', 'Microsoft.VC143.CRT'),
  )
  assert.equal(vcRuntimeDir({}), null)

  const r = recorder()
  const { PAKO_VCRUNTIME_DIR, ...noRuntime } = env
  assert.throws(
    () => planSteps({ paths, env: noRuntime, run: r.run, files: r.files, fetchPg: r.fetchPg, fetchSef: r.fetchSef, sefVersion, getToken, readLicenseKey, log: () => {} }),
    /PAKO_VCRUNTIME_DIR/,
  )
  assert.deepEqual(r.calls, [])
})

test('Build_CscLink_OnlyAPathIsCheckedOnDisk', async () => {
  assert.equal(cscLinkIsPath('C:\\certs\\pako.pfx'), true)
  assert.equal(cscLinkIsPath('/certs/pako.p12'), true)
  assert.equal(cscLinkIsPath('./pako.pfx'), true)
  assert.equal(cscLinkIsPath('https://vault.example/pako.pfx'), false)
  assert.equal(cscLinkIsPath('MIIKcQIBAzCCCjcGCSqGSIb3DQEHAaCCCigEggokMIIKIDCCBNcGCSqGSIb3DQEHBqCCBMgw/+abc=='), false)

  const r = recorder()
  const base64Env = { ...env, WIN_CSC_LINK: 'MIIKcQIBAzCCCjcGCSqGSIb3DQEHAa/+==', WIN_CSC_KEY_PASSWORD: 'pw' }
  await planSteps({ paths, env: base64Env, run: r.run, files: r.files, fetchPg: r.fetchPg, fetchSef: r.fetchSef, sefVersion, getToken, readLicenseKey, log: () => {} }).at(-1).run()
  assert.equal(r.calls.some((c) => c.startsWith('require')), false)
  assert.equal(r.calls.length, 1)
})

test('Build_LicenseKey_ParsesTheCommittedKeyFile', () => {
  const committed = readFileSync(new URL('../backend/Pako.Domain/Desktop/LicensePublicKey.cs', import.meta.url), 'utf8')
  assert.equal(parseLicensePublicKey(committed).length, 32)
  assert.deepEqual(parseLicensePublicKey(keySource(productionKey)), productionKey)
})

test('Build_LicenseKey_RefusesTheDevelopmentKey_BeforeAnyWork', () => {
  const r = recorder()
  assert.throws(
    () => planSteps({ paths, env, run: r.run, files: r.files, fetchPg: r.fetchPg, fetchSef: r.fetchSef, sefVersion, getToken, readLicenseKey: () => keySource(DEV_LICENSE_PUBLIC_KEY), log: () => {} }),
    /development license public key.*PAKO_ALLOW_DEV_LICENSE_KEY=1/s,
  )
  assert.deepEqual(r.calls, [])
})

test('Build_LicenseKey_DevelopmentKeyAllowedWithOverride_WarnsLoudly', () => {
  const logs = []
  const r = recorder()
  const steps = planSteps({
    paths,
    env: { ...env, PAKO_ALLOW_DEV_LICENSE_KEY: '1' },
    run: r.run,
    files: r.files,
    fetchPg: r.fetchPg,
    fetchSef: r.fetchSef,
    sefVersion,
    getToken,
    readLicenseKey: () => keySource(DEV_LICENSE_PUBLIC_KEY),
    log: (m) => logs.push(m),
  })
  assert.ok(steps.length > 0)
  assert.match(logs.join('\n'), /WARNING.*development license public key/s)
  assert.throws(() => licenseKeyGuard({ source: keySource(DEV_LICENSE_PUBLIC_KEY), env: { PAKO_ALLOW_DEV_LICENSE_KEY: 'yes' } }), /development/)
})

test('Build_LicenseKey_ProductionKeyPasses_MalformedFileFails', () => {
  assert.equal(licenseKeyGuard({ source: keySource(productionKey), env: {} }), null)
  assert.throws(() => licenseKeyGuard({ source: 'public static class LicensePublicKey {}', env: {} }), /32 bytes/)
  assert.throws(() => licenseKeyGuard({ source: keySource(productionKey.slice(0, 31)), env: {} }), /32 bytes/)
})

const atkEnv = {
  PAKO_DESKTOP_SEF_ATK_APPLICATION_ID: '4711',
  PAKO_DESKTOP_SEF_ATK_BASE_URL: 'https://fiskalizimi.atk-ks.org/api',
}

test('planSteps fetches the released Sef.Local instead of publishing it', async () => {
  const r = recorder()
  const steps = planSteps({ paths, env, run: r.run, files: r.files, fetchPg: r.fetchPg, fetchSef: r.fetchSef, sefVersion, getToken, readLicenseKey, log: () => {} })
  const names = steps.map((s) => s.name)
  const fetchStep = 'fetch Sef.Local release (win-x64, pinned in sef.version.json)'
  assert.ok(names.includes(fetchStep))
  assert.ok(names.indexOf(fetchStep) < names.indexOf('electron-builder (NSIS installer)'))
  await runSteps(steps, () => {})
  assert.equal(r.calls.some((c) => c.includes('Sef.Local') && c.startsWith('run dotnet')), false)
  assert.equal(r.calls.some((c) => c.startsWith('run dotnet') && c.includes('sef')), false)
  assert.deepEqual(SEF_PUBLISHED_FILES, ['Sef.Local.exe', 'e_sqlite3.dll'])
})

test('Build_SefFetch_MissingFile_FailsTheStep', async () => {
  const r = recorder()
  r.files.requireFile = async (p) => {
    if (p.endsWith('e_sqlite3.dll')) throw new Error('expected file is missing')
  }
  await assert.rejects(
    runSteps(planSteps({ paths, env, run: r.run, files: r.files, fetchPg: r.fetchPg, fetchSef: r.fetchSef, sefVersion, getToken, readLicenseKey, log: () => {} }), () => {}),
    /fetch Sef\.Local release.*missing/,
  )
})

test('atkConfigGuard: missing env warns and writes nothing', async () => {
  const guard = atkConfigGuard({ env: {} })
  assert.equal(guard.config, null)
  assert.match(guard.warning, /fiscal signing disabled in this build/)

  const r = recorder()
  const logs = []
  const steps = planSteps({ paths, env, run: r.run, files: r.files, fetchPg: r.fetchPg, fetchSef: r.fetchSef, sefVersion, getToken, readLicenseKey, log: (m) => logs.push(m) })
  await runSteps(steps, () => {})
  assert.equal(r.calls.some((c) => c.startsWith('write')), false)
  assert.match(logs.join('\n'), /fiscal signing disabled in this build/)
})

test('atkConfigGuard: test host refused without the allow flag', () => {
  const testEnv = { ...atkEnv, PAKO_DESKTOP_SEF_ATK_BASE_URL: `https://${ATK_TEST_HOST}/api` }
  assert.throws(() => atkConfigGuard({ env: testEnv }), /PAKO_DESKTOP_SEF_ALLOW_TEST_ATK=1/)
  assert.throws(() => atkConfigGuard({ env: { ...testEnv, PAKO_DESKTOP_SEF_ALLOW_TEST_ATK: 'yes' } }), /test host/)
  assert.equal(atkConfigGuard({ env: { ...testEnv, PAKO_DESKTOP_SEF_ALLOW_TEST_ATK: '1' } }).config.baseUrl, testEnv.PAKO_DESKTOP_SEF_ATK_BASE_URL)

  const r = recorder()
  assert.throws(() => planSteps({ paths, env: { ...env, ...testEnv }, run: r.run, files: r.files, fetchPg: r.fetchPg, fetchSef: r.fetchSef, sefVersion, getToken, readLicenseKey, log: () => {} }), /test host/)
  assert.deepEqual(r.calls, [])
})

test('atkConfigGuard: test host spelled with case, userinfo, port or trailing dots is still refused', () => {
  for (const baseUrl of [
    'https://FISKALIZIMI-TEST.ATK-KS.ORG/api',
    'https://user:pass@fiskalizimi-test.atk-ks.org/api',
    'https://fiskalizimi-test.atk-ks.org:8443/api',
    'https://fiskalizimi-test.atk-ks.org./api',
    'https://fiskalizimi-test.atk-ks.org../api',
  ]) {
    assert.equal(isAtkTestHost(baseUrl), true, baseUrl)
    assert.throws(() => atkConfigGuard({ env: { ...atkEnv, PAKO_DESKTOP_SEF_ATK_BASE_URL: baseUrl } }), /test host/, baseUrl)
  }
  for (const baseUrl of ['https://fiskalizimi.atk-ks.org', 'https://fiskalizimi-test.atk-ks.org.evil.example']) {
    assert.equal(isAtkTestHost(baseUrl), false, baseUrl)
  }
})

test('atkConfigGuard: writes atk.json with the given values', async () => {
  const pem = '-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----'
  const r = recorder()
  const steps = planSteps({
    paths,
    env: { ...env, ...atkEnv, PAKO_DESKTOP_SEF_ATK_CA_ROOT_PEM: pem },
    run: r.run,
    files: r.files,
    fetchPg: r.fetchPg,
    fetchSef: r.fetchSef,
    sefVersion,
    getToken,
    readLicenseKey,
    log: () => {},
  })
  await runSteps(steps, () => {})
  const written = r.calls.find((c) => c.startsWith('write'))
  const [, file, ...rest] = written.split(' ')
  assert.equal(file, path.join('apps', 'desktop', 'resources', 'sef', 'atk.json'))
  assert.deepEqual(JSON.parse(rest.join(' ')), { applicationId: '4711', baseUrl: 'https://fiskalizimi.atk-ks.org/api', caRootPem: pem })
  const sefPublish = r.calls.findIndex((c) => c.includes('Sef.Local.exe'))
  assert.ok(r.calls.indexOf(written) > sefPublish)

  const without = atkConfigGuard({ env: atkEnv })
  assert.deepEqual(without.config, { applicationId: '4711', baseUrl: 'https://fiskalizimi.atk-ks.org/api' })
})

test('atkConfigGuard: malformed values are refused', () => {
  const bad = (patch) => () => atkConfigGuard({ env: { ...atkEnv, ...patch } })
  assert.throws(bad({ PAKO_DESKTOP_SEF_ATK_APPLICATION_ID: '0' }), /applicationId/)
  assert.throws(bad({ PAKO_DESKTOP_SEF_ATK_APPLICATION_ID: '12a' }), /applicationId/)
  assert.throws(bad({ PAKO_DESKTOP_SEF_ATK_APPLICATION_ID: '18446744073709551616' }), /applicationId/)
  assert.doesNotThrow(bad({ PAKO_DESKTOP_SEF_ATK_APPLICATION_ID: '18446744073709551615' }))
  assert.throws(bad({ PAKO_DESKTOP_SEF_ATK_BASE_URL: 'http://fiskalizimi.atk-ks.org' }), /https/)
  assert.throws(bad({ PAKO_DESKTOP_SEF_ATK_BASE_URL: 'not a url' }), /https/)
  assert.throws(bad({ PAKO_DESKTOP_SEF_ATK_CA_ROOT_PEM: 'junk' }), /PEM/)
  assert.throws(() => atkConfigGuard({ env: { PAKO_DESKTOP_SEF_ATK_APPLICATION_ID: '5' } }), /both/)
  assert.throws(() => atkConfigGuard({ env: { PAKO_DESKTOP_SEF_ATK_BASE_URL: 'https://x.example' } }), /both/)
})

test('Build_SefConfig_BundlesTheFolderAndStaysUncommitted', () => {
  const builder = readFileSync(new URL('../apps/desktop/electron-builder.yml', import.meta.url), 'utf8')
  assert.match(builder, /- from: resources\/sef\r?\n\s+to: sef/)
  const ignore = readFileSync(new URL('../.gitignore', import.meta.url), 'utf8')
  assert.match(ignore, /^apps\/desktop\/resources\/$/m)
  const nsis = readFileSync(new URL('../apps/desktop/build/installer.nsh', import.meta.url), 'utf8')
  assert.match(nsis, /fiscal coupons not yet sent to ATK and this PC's fiscal signing keys/)
})

test('electron-builder gets no GitHub token, so it never tries to publish', () => {
  const env = electronBuilderEnv({ PATH: '/bin', GH_TOKEN: 'ghp_x', GITHUB_TOKEN: 'ghs_y', CSC_IDENTITY_AUTO_DISCOVERY: 'false' })
  assert.deepEqual(env, { PATH: '/bin', CSC_IDENTITY_AUTO_DISCOVERY: 'false' })
})
