export interface ChildLike {
  pid?: number
  stderr?: { on(event: 'data', cb: (chunk: Buffer) => void): void } | null
  on(event: 'exit', cb: (code: number | null) => void): void
  on(event: 'error', cb: (err: Error) => void): void
  kill(signal?: NodeJS.Signals): void
}

export interface SpawnOptions {
  env?: Record<string, string>
  cwd?: string
  inheritEnv?: boolean
}

export type SpawnFn = (command: string, args: string[], options?: SpawnOptions) => ChildLike

export interface PathModule {
  join(...parts: string[]): string
  dirname(p: string): string
}

export class ChildExitError extends Error {
  constructor(
    message: string,
    readonly code: number | null,
  ) {
    super(message)
    this.name = 'ChildExitError'
  }
}
