import { spawn } from 'node:child_process'
import nodePath from 'node:path'
import { createLogWriter, type LogWriter } from './logWriter'
import type { SpawnFn, SpawnOptions } from './types'

const INHERITED_WHEN_ISOLATED = [
  'SystemRoot',
  'windir',
  'PATH',
  'TEMP',
  'TMP',
  'USERPROFILE',
  'LOCALAPPDATA',
  'APPDATA',
  'ProgramData',
  'COMPUTERNAME',
  'ComSpec',
  'PATHEXT',
  'NUMBER_OF_PROCESSORS',
  'PROCESSOR_ARCHITECTURE',
  'DOTNET_ROOT',
  'DOTNET_CLI_HOME',
  'SystemDrive',
  'ProgramFiles',
  'ProgramFiles(x86)',
  'ProgramW6432',
  'USERNAME',
  'HOMEDRIVE',
  'HOMEPATH',
  'OS',
].map((k) => k.toLowerCase())

export function buildChildEnv(parent: NodeJS.ProcessEnv, options?: SpawnOptions): NodeJS.ProcessEnv {
  if (options?.inheritEnv === false) {
    const base: NodeJS.ProcessEnv = {}
    for (const [key, value] of Object.entries(parent)) {
      if (value !== undefined && INHERITED_WHEN_ISOLATED.includes(key.toLowerCase())) base[key] = value
    }
    return { ...base, ...options.env }
  }
  return options?.env ? { ...parent, ...options.env } : parent
}

export const defaultSpawn: SpawnFn = (command, args, options) =>
  spawn(command, args, {
    shell: false,
    windowsHide: true,
    stdio: 'ignore',
    env: buildChildEnv(process.env, options),
    cwd: options?.cwd,
  })

export function createLoggedSpawn(logDir: string): SpawnFn {
  const writers = new Map<string, LogWriter>()
  const writerFor = (command: string): LogWriter => {
    const name = nodePath.basename(command).replace(/\.exe$/i, '')
    let writer = writers.get(name)
    if (!writer) {
      writer = createLogWriter(logDir, name)
      writers.set(name, writer)
    }
    return writer
  }
  return (command, args, options) => {
    const child = spawn(command, args, {
      shell: false,
      windowsHide: true,
      stdio: ['ignore', 'pipe', 'pipe'],
      env: buildChildEnv(process.env, options),
      cwd: options?.cwd,
    })
    const writer = writerFor(command)
    const sink = (chunk: Buffer) => {
      try {
        writer.write(chunk)
      } catch {}
    }
    child.stdout.on('data', sink)
    child.stderr.on('data', sink)
    return child
  }
}
