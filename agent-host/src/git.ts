// Process spawning for git and for the commands the agent host runs. Every call captures the
// tail of stdout and stderr, can time out, and on timeout kills the whole process tree, so a
// hung hook cannot leave children behind. Windows: `taskkill /T /F`. POSIX: the child leads its
// own process group and the group is killed.
import { spawn, spawnSync, type ChildProcess } from "node:child_process";
import { closeSync, openSync } from "node:fs";
import type { Env } from "./scrub.js";

export interface ProcessOptions {
  cwd?: string;
  env?: Env;
  /** Written to stdin, then stdin is closed. Without it stdin is ignored. */
  input?: string;
  timeoutMs?: number;
  /** Bytes kept from the end of each stream. Default 1 MiB. */
  captureLimit?: number;
  /** Called with each stdout chunk as it arrives (stdout is still captured). */
  onStdout?: (chunk: Buffer) => void;
  /** Send stdout to this file instead of capturing it. */
  stdoutFile?: string;
  /** Windows only: do not quote the arguments (for `cmd /c`). */
  verbatimArgs?: boolean;
  /** How long to wait for the streams to close after the process exits. Default 2000. */
  closeGraceMs?: number;
}

export interface ProcessResult {
  exitCode: number | null;
  signal: NodeJS.Signals | null;
  stdout: string;
  stderr: string;
  timedOut: boolean;
}

/** Keeps the last `limit` bytes written to it. */
export class TailBuffer {
  private chunks: Buffer[] = [];
  private size = 0;
  constructor(private readonly limit: number) {}

  write(chunk: Buffer): void {
    this.chunks.push(chunk);
    this.size += chunk.length;
    if (this.size > this.limit * 2) this.compact();
  }

  private compact(): void {
    const all = Buffer.concat(this.chunks);
    const kept = all.subarray(Math.max(0, all.length - this.limit));
    this.chunks = [kept];
    this.size = kept.length;
  }

  toString(): string {
    const all = Buffer.concat(this.chunks);
    return all.subarray(Math.max(0, all.length - this.limit)).toString("utf8");
  }
}

/** Kills a process and everything it started. Safe to call on a process that has gone. */
export function killTree(pid: number): void {
  if (process.platform === "win32") {
    spawnSync("taskkill", ["/PID", String(pid), "/T", "/F"], { windowsHide: true, stdio: "ignore" });
    return;
  }
  try {
    process.kill(-pid, "SIGKILL");
  } catch {
    try {
      process.kill(pid, "SIGKILL");
    } catch {
      // already gone
    }
  }
}

export function runProcess(
  command: string,
  args: readonly string[],
  options: ProcessOptions = {},
): Promise<ProcessResult> {
  return new Promise((resolve, reject) => {
    const posix = process.platform !== "win32";
    const limit = options.captureLimit ?? 1024 * 1024;
    const out = new TailBuffer(limit);
    const err = new TailBuffer(limit);
    let outFd: number | undefined;
    let child: ChildProcess;
    try {
      if (options.stdoutFile !== undefined) outFd = openSync(options.stdoutFile, "w");
      child = spawn(command, [...args], {
        cwd: options.cwd,
        env: options.env as NodeJS.ProcessEnv | undefined,
        shell: false,
        detached: posix,
        windowsHide: true,
        windowsVerbatimArguments: options.verbatimArgs ?? false,
        stdio: [options.input === undefined ? "ignore" : "pipe", outFd ?? "pipe", "pipe"],
      });
    } catch (e) {
      if (outFd !== undefined) closeSync(outFd);
      reject(new Error(`could not start ${command}: ${(e as Error).message}`));
      return;
    }

    let timedOut = false;
    let settled = false;
    let exit: { code: number | null; signal: NodeJS.Signals | null } | undefined;
    let timer: NodeJS.Timeout | undefined;
    let graceTimer: NodeJS.Timeout | undefined;

    const finish = (): void => {
      if (settled) return;
      settled = true;
      if (timer) clearTimeout(timer);
      if (graceTimer) clearTimeout(graceTimer);
      if (outFd !== undefined) closeSync(outFd);
      child.stdout?.destroy();
      child.stderr?.destroy();
      resolve({
        exitCode: exit?.code ?? null,
        signal: exit?.signal ?? null,
        stdout: out.toString(),
        stderr: err.toString(),
        timedOut,
      });
    };

    child.on("error", (e) => {
      if (settled) return;
      settled = true;
      if (timer) clearTimeout(timer);
      if (graceTimer) clearTimeout(graceTimer);
      if (outFd !== undefined) closeSync(outFd);
      reject(new Error(`could not start ${command}: ${e.message}`));
    });

    child.stdout?.on("data", (chunk: Buffer) => {
      out.write(chunk);
      options.onStdout?.(chunk);
    });
    child.stderr?.on("data", (chunk: Buffer) => err.write(chunk));

    child.on("exit", (code, signal) => {
      exit = { code, signal };
      // A hook can leave a background process holding the pipes open. Do not wait for it forever.
      graceTimer = setTimeout(finish, options.closeGraceMs ?? 2000);
      if (posix && child.pid !== undefined) {
        try {
          process.kill(-child.pid, "SIGKILL"); // leftovers in the group
        } catch {
          // nothing left
        }
      }
    });
    child.on("close", finish);

    if (options.input !== undefined && child.stdin) {
      child.stdin.on("error", () => {
        // the child exited before reading everything; its exit status says what happened
      });
      child.stdin.end(options.input);
    }

    if (options.timeoutMs !== undefined && child.pid !== undefined) {
      const pid = child.pid;
      timer = setTimeout(() => {
        timedOut = true;
        killTree(pid);
      }, options.timeoutMs);
    }
  });
}

export class GitError extends Error {
  constructor(
    readonly args: readonly string[],
    readonly result: ProcessResult,
  ) {
    super(
      `git ${args.slice(0, 3).join(" ")} failed (exit ${result.exitCode ?? "none"}): ` +
        `${(result.stderr || result.stdout).trim().slice(-500)}`,
    );
    this.name = "GitError";
  }
}

/** Runs git. A non-zero exit is returned, not thrown. */
export function git(cwd: string, args: readonly string[], env: Env, extra: ProcessOptions = {}): Promise<ProcessResult> {
  return runProcess("git", args, { ...extra, cwd, env });
}

/** Runs git and returns trimmed stdout. A non-zero exit throws a GitError. */
export async function gitOut(cwd: string, args: readonly string[], env: Env, extra: ProcessOptions = {}): Promise<string> {
  const result = await git(cwd, args, env, extra);
  if (result.exitCode !== 0) throw new GitError(args, result);
  return result.stdout.trim();
}
