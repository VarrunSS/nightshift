import { spawnSync } from "node:child_process";
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { main, type ShiftResult } from "../src/main.js";
import type { ShiftInput } from "../src/input.js";

export const FAKE_CLAUDE = join(dirname(fileURLToPath(import.meta.url)), "fixtures", "fake-claude.mjs");

const made: string[] = [];

export function tempDir(prefix = "nightshift-test-"): string {
  const dir = mkdtempSync(join(tmpdir(), prefix));
  made.push(dir);
  return dir;
}

export function cleanTempDirs(): void {
  for (const dir of made.splice(0)) rmSync(dir, { recursive: true, force: true, maxRetries: 3, retryDelay: 100 });
}

export function git(cwd: string, ...args: string[]): string {
  const r = spawnSync("git", args, { cwd, encoding: "utf8" });
  if (r.status !== 0) throw new Error(`git ${args.join(" ")} failed: ${r.stderr}`);
  return r.stdout.trim();
}

export interface Fixture {
  workdir: string;
  inDir: string;
  outDir: string;
  baseSha: string;
  inputPath: string;
}

/** A real repository with one commit, an input.json for it and an empty output directory. */
export function makeFixture(overrides: Partial<ShiftInput> = {}): Fixture {
  const root = tempDir();
  const workdir = join(root, "repo");
  mkdirSync(workdir);
  git(workdir, "init", "-q", "-b", "main");
  git(workdir, "config", "user.name", "Test");
  git(workdir, "config", "user.email", "test@example.com");
  writeFileSync(join(workdir, "README.md"), "# fixture\n");
  git(workdir, "add", "-A");
  git(workdir, "commit", "-q", "-m", "Initial commit");
  const baseSha = git(workdir, "rev-parse", "HEAD");
  const inDir = join(root, "in");
  const outDir = join(root, "out");
  mkdirSync(inDir);
  const input: ShiftInput = {
    shift_id: "local-test-1",
    repo: "fixture",
    base_ref: "main",
    base_sha: baseSha,
    issue: { number: 7, title: "Fix the thing", body: "It is broken." },
    commands: { setup: "echo setup", check: "echo check" },
    adapter: "claude-code",
    auth: "host-login",
    max_rehearsals: 3,
    ...overrides,
  };
  const inputPath = join(inDir, "input.json");
  writeFileSync(inputPath, JSON.stringify(input));
  return { workdir, inDir, outDir, baseSha, inputPath };
}

/** Installs a pre-push hook (a /bin/sh script, which Git for Windows runs too). */
export function installPrePush(workdir: string, script: string): void {
  const path = join(workdir, ".git", "hooks", "pre-push");
  mkdirSync(dirname(path), { recursive: true });
  writeFileSync(path, `#!/bin/sh\n${script}\n`);
  chmodSync(path, 0o755);
}

export interface RunOptions {
  env?: Record<string, string>;
  fixture?: Fixture;
  input?: Partial<ShiftInput>;
}

export interface Invocation {
  argv: string[];
  stdin: string;
  cwd: string;
  envNames: string[];
  settings: { permissions: { deny: string[] }; hooks: unknown } | null;
}

export interface Run {
  code: number;
  result: ShiftResult;
  fixture: Fixture;
  invocations: Invocation[];
  recordPath: string;
  out: (name: string) => string;
  has: (name: string) => boolean;
}

/** Runs one shift in-process with the fake claude on the seam NIGHTSHIFT_CLAUDE_BIN/ARGS_PREFIX. */
export async function runShift(options: RunOptions = {}): Promise<Run> {
  const fixture = options.fixture ?? makeFixture(options.input);
  const recordPath = join(fixture.inDir, "record.jsonl");
  const env: Record<string, string> = {
    ...(process.env as Record<string, string>),
    NIGHTSHIFT_INPUT: fixture.inputPath,
    NIGHTSHIFT_OUTPUT: fixture.outDir,
    NIGHTSHIFT_WORKDIR: fixture.workdir,
    NIGHTSHIFT_MODE: "host",
    NIGHTSHIFT_CLAUDE_BIN: process.execPath,
    NIGHTSHIFT_CLAUDE_ARGS_PREFIX: FAKE_CLAUDE,
    FAKE_RECORD: recordPath,
    ...options.env,
  };
  const code = await main(env, { guardHookPath: "/opt/nightshift/dist/guard/guard-hook.js" });
  const resultPath = join(fixture.outDir, "result.json");
  const result = JSON.parse(readFileSync(resultPath, "utf8")) as ShiftResult;
  const invocations = existsSync(recordPath)
    ? readFileSync(recordPath, "utf8").split("\n").filter(Boolean).map((l) => JSON.parse(l) as Invocation)
    : [];
  return {
    code,
    result,
    fixture,
    invocations,
    recordPath,
    out: (name) => readFileSync(join(fixture.outDir, name), "utf8"),
    has: (name) => existsSync(join(fixture.outDir, name)),
  };
}
