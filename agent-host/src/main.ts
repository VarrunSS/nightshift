// Entry point of the agent host: one shift, start to finish.
//
//   validate env and input -> fail-closed credential check -> branch at the base commit ->
//   run the repo's setup (installs its git hooks) -> run the agent -> commit leftovers ->
//   rehearse the push (feeding hook failures back, a few times) -> write the outputs.
//
// `main` returns an exit code and never throws: 0 for `changes` and `no_changes`, 1 for a shift
// that failed (the reason is in result.json), 2 when the host itself could not run (bad
// environment or input). result.json is always written once the output directory is known.
import { mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, statSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve as resolvePath } from "node:path";
import { fileURLToPath } from "node:url";
import { ClaudeCodeAdapter } from "./adapters/claude-code.js";
import type { AgentAdapter, AgentOutcome } from "./adapters/adapter.js";
import { CredentialError, assertCredentials, policyNames } from "./credentials.js";
import { git, gitOut } from "./git.js";
import { InputError, parseInput, type ShiftInput } from "./input.js";
import { judgeMain } from "./judge.js";
import { buildFeedbackPrompt, buildPrompt, promptSha256 } from "./prompt.js";
import { REHEARSAL_TIMEOUT_MS, rehearsalEnv, rehearsePush } from "./rehearsal.js";
import { collectSecrets, makeScrubber, type Env } from "./scrub.js";
import { runShellCommand } from "./shell.js";
import { TranscriptWriter } from "./transcript.js";

export type Status = "changes" | "no_changes" | "failed";

export interface ShiftResult {
  shift_id: string;
  status: Status;
  reason?: string;
  base_sha: string;
  head_sha?: string;
  commits: number;
  summary?: string;
  rehearsals: Array<{ attempt: number; ok: boolean }>;
  rate_limited: boolean;
  rate_limit_resets_at?: string;
  adapter: string;
  auth: string;
  transcript_truncated?: boolean;
}

/** A shift that ends in failure for a reason worth telling the owner. Exit code 1. */
export class ShiftFailure extends Error {}
/** The host could not run at all. Exit code 2. */
export class MachineryError extends Error {}

const SUMMARY_MAX = 4000;
const SETUP_TIMEOUT_MS = 10 * 60 * 1000;
const AGENT_TIMEOUT_MS = 60 * 60 * 1000;
const DEFAULT_GIT_NAME = "Nightshift";
const DEFAULT_GIT_EMAIL = "nightshift@localhost";

export interface MainOverrides {
  /** The compiled guard hook. Defaults to dist/guard/guard-hook.js next to this file. */
  guardHookPath?: string;
}

/** Where a sandbox-mode shift finds the bare repo the Dispatcher cloned (the workbench's input volume). */
export const SANDBOX_REPO_SOURCE = "/etc/nightshift/repo.git";

type Mode = "host" | "sandbox";

interface Config {
  mode: Mode;
  /** Sandbox mode only: the bare repo to clone into the workdir. */
  repoSource: string;
  inputPath: string;
  outputDir: string;
  workdir: string;
  agentTimeoutMs: number;
  setupTimeoutMs: number;
  rehearsalTimeoutMs: number;
}

function positiveInt(value: string | undefined, fallback: number): number {
  const n = value === undefined ? NaN : Number(value);
  return Number.isInteger(n) && n > 0 ? n : fallback;
}

function readConfig(env: Env): Config {
  const need = (name: string): string => {
    const v = env[name];
    if (v === undefined || v === "") throw new MachineryError(`${name} is not set`);
    return v;
  };
  const rawMode = need("NIGHTSHIFT_MODE");
  if (rawMode !== "host" && rawMode !== "sandbox") {
    throw new MachineryError(`NIGHTSHIFT_MODE must be "host" or "sandbox", got "${rawMode.slice(0, 20)}"`);
  }
  const mode: Mode = rawMode;
  const workdir = resolvePath(need("NIGHTSHIFT_WORKDIR"));
  if (mode === "host") {
    try {
      if (!statSync(workdir).isDirectory()) throw new Error("not a directory");
    } catch {
      throw new MachineryError("NIGHTSHIFT_WORKDIR is not a directory");
    }
  }
  return {
    mode,
    repoSource: resolvePath(env["NIGHTSHIFT_REPO_SOURCE"] || SANDBOX_REPO_SOURCE),
    inputPath: resolvePath(need("NIGHTSHIFT_INPUT")),
    outputDir: resolvePath(need("NIGHTSHIFT_OUTPUT")),
    workdir,
    agentTimeoutMs: positiveInt(env["NIGHTSHIFT_AGENT_TIMEOUT_MS"], AGENT_TIMEOUT_MS),
    setupTimeoutMs: positiveInt(env["NIGHTSHIFT_SETUP_TIMEOUT_MS"], SETUP_TIMEOUT_MS),
    rehearsalTimeoutMs: positiveInt(env["NIGHTSHIFT_REHEARSAL_TIMEOUT_MS"], REHEARSAL_TIMEOUT_MS),
  };
}

function defaultGuardHookPath(): string {
  return fileURLToPath(new URL("./guard/guard-hook.js", import.meta.url));
}

function tailText(text: string, max: number): string {
  const t = text.trim();
  return t.length <= max ? t : `...${t.slice(t.length - max)}`;
}

function oneLine(text: string): string {
  return text.replace(/\s+/g, " ").trim();
}

export async function main(env: Env = process.env, overrides: MainOverrides = {}): Promise<number> {
  let scrub = makeScrubber(collectSecrets(env));
  const log = (message: string): void => {
    process.stderr.write(`[agent-host] ${scrub(message)}\n`);
  };

  let config: Config;
  try {
    config = readConfig(env);
  } catch (e) {
    log(`cannot start: ${(e as Error).message}`);
    return 2;
  }

  const result: ShiftResult = {
    shift_id: "unknown",
    status: "failed",
    reason: "the agent host stopped before finishing",
    base_sha: "",
    commits: 0,
    rehearsals: [],
    rate_limited: false,
    adapter: "",
    auth: "",
  };
  let exitCode = 1;
  let machinery = false;
  let branch: string | undefined;
  let transcript: TranscriptWriter | undefined;
  const scratch = mkdtempSync(join(tmpdir(), "nightshift-host-"));
  let hostEnv: Env = env;

  try {
    mkdirSync(config.outputDir, { recursive: true });

    let input: ShiftInput;
    try {
      input = parseInput(readFileSync(config.inputPath, "utf8"));
    } catch (e) {
      machinery = true;
      const raw = tryRawId(config.inputPath);
      if (raw !== undefined) result.shift_id = raw;
      throw new ShiftFailure(e instanceof InputError ? e.message : `cannot read input.json: ${(e as Error).message}`);
    }
    result.shift_id = input.shift_id;
    result.base_sha = input.base_sha;
    result.adapter = input.adapter;
    result.auth = input.auth;

    // Fail closed on credentials before anything else is touched.
    const adapter = createAdapter(input.adapter, { env, scratch, config, overrides });
    scrub = makeScrubber(collectSecrets(env, policyNames(adapter.credentials)));
    try {
      assertCredentials(adapter.name, adapter.credentials, input.auth, env);
    } catch (e) {
      if (e instanceof CredentialError) throw new ShiftFailure(e.message);
      throw e;
    }
    const slotNames = policyNames(adapter.credentials);
    // Everything the host runs itself (git, hooks, setup) gets no credentials.
    hostEnv = rehearsalEnv(env, slotNames);

    if (config.mode === "sandbox") {
      // ADR 0005: the sandbox only ever runs with a model credential; the owner's own login is host mode's.
      if (input.auth === "host-login") throw new ShiftFailure("sandbox mode requires auth subscription or api-key, not host-login");
      await cloneIntoWorkdir(config, input, hostEnv, env);
    }

    branch = `nightshift/${input.shift_id}`;
    await prepareBranch(config.workdir, input, branch, hostEnv, env);

    log("running the repo's setup command");
    const setup = await runShellCommand(input.commands["setup"] as string, {
      cwd: config.workdir,
      env: hostEnv,
      timeoutMs: config.setupTimeoutMs,
    });
    if (setup.timedOut) throw new ShiftFailure("the setup command timed out");
    if (setup.exitCode !== 0) {
      throw new ShiftFailure(`the setup command failed (exit ${setup.exitCode ?? "none"}): ${tailText(`${setup.stdout}\n${setup.stderr}`, 1000)}`);
    }
    const dirty = await gitOut(config.workdir, ["status", "--porcelain"], hostEnv);
    if (dirty !== "") log("warning: the setup command left changes in the working tree; they will be attributed to the agent");

    transcript = new TranscriptWriter(join(config.outputDir, "transcript.jsonl"), (t) => scrub(t));
    const agentEnv: Env = { ...env, GIT_TERMINAL_PROMPT: "0" };
    delete agentEnv["NIGHTSHIFT_INPUT"];
    delete agentEnv["NIGHTSHIFT_OUTPUT"];

    let sessionId: string | undefined;
    const runAgent = async (prompt: string, label: string): Promise<void> => {
      transcript?.note("agent_call", { label });
      log(`running the agent (${label})`);
      let outcome: AgentOutcome;
      try {
        outcome = await adapter.run({ prompt, workdir: config.workdir, env: agentEnv, transcript: transcript as TranscriptWriter, resumeSessionId: sessionId });
      } catch (e) {
        throw new ShiftFailure(`could not run the agent: ${(e as Error).message}`);
      }
      sessionId = outcome.sessionId ?? sessionId;
      if (outcome.summary !== undefined) result.summary = outcome.summary;
      if (outcome.rateLimited) {
        result.rate_limited = true;
        if (outcome.rateLimitResetsAt !== undefined) result.rate_limit_resets_at = outcome.rateLimitResetsAt;
      }
      if (!outcome.ok) throw new ShiftFailure(outcome.failure ?? "the agent failed");
    };

    await runAgent(buildPrompt(input), "task");
    await commitLeftovers(config.workdir, branch, hostEnv, scrub);

    if ((await countCommits(config.workdir, input.base_sha, branch, hostEnv)) === 0) {
      result.status = "no_changes";
      delete result.reason;
      exitCode = 0;
    } else {
      for (let attempt = 1; ; attempt++) {
        log(`rehearsing the push (attempt ${attempt})`);
        const outcome = await rehearsePush({ workdir: config.workdir, env, credentialNames: slotNames, timeoutMs: config.rehearsalTimeoutMs });
        result.rehearsals.push({ attempt, ok: outcome.ok });
        if (outcome.ok) break;
        const feedback = scrub(outcome.output);
        log(`the repo's pre-push hook failed:\n${tailText(feedback, 2000)}`);
        if (attempt > input.max_rehearsals) throw new ShiftFailure("rehearsal failed");
        transcript.note("feedback_round", { attempt });
        await runAgent(buildFeedbackPrompt(input, feedback, attempt, input.max_rehearsals), `feedback ${attempt}`);
        await commitLeftovers(config.workdir, branch, hostEnv, scrub);
      }
      const commits = await countCommits(config.workdir, input.base_sha, branch, hostEnv);
      result.status = commits === 0 ? "no_changes" : "changes";
      delete result.reason;
      exitCode = 0;
    }
  } catch (e) {
    result.status = "failed";
    if (e instanceof ShiftFailure) {
      result.reason = e.message;
    } else {
      result.reason = `unexpected error: ${(e as Error).message}`;
      machinery = true;
    }
    exitCode = machinery ? 2 : 1;
  } finally {
    transcript?.close();
    if (transcript?.truncated === true) result.transcript_truncated = true;
    if (branch !== undefined) {
      try {
        await exportWork(config, result, branch, hostEnv);
      } catch (e) {
        log(`could not export the work: ${(e as Error).message}`);
      }
    }
    try {
      writeResult(config.outputDir, result, scrub);
    } catch (e) {
      log(`could not write result.json: ${(e as Error).message}`);
      exitCode = 2;
    }
    rmSync(scratch, { recursive: true, force: true, maxRetries: 3, retryDelay: 100 });
  }
  log(`shift ${result.shift_id}: ${result.status}${result.reason ? ` (${result.reason})` : ""}`);
  return exitCode;
}

function tryRawId(inputPath: string): string | undefined {
  try {
    const raw = JSON.parse(readFileSync(inputPath, "utf8")) as { shift_id?: unknown };
    return typeof raw.shift_id === "string" && /^[a-z0-9-]{1,64}$/.test(raw.shift_id) ? raw.shift_id : undefined;
  } catch {
    return undefined;
  }
}

function createAdapter(
  name: string,
  ctx: { env: Env; scratch: string; config: Config; overrides: MainOverrides },
): AgentAdapter {
  if (name === "claude-code") {
    return new ClaudeCodeAdapter({
      scratchDir: ctx.scratch,
      guardHookPath: ctx.overrides.guardHookPath ?? defaultGuardHookPath(),
      env: ctx.env,
      timeoutMs: ctx.config.agentTimeoutMs,
    });
  }
  throw new ShiftFailure(`unknown adapter "${name}"`);
}

/**
 * Sandbox mode: the Dispatcher's bare clone arrives read-only in the input volume. The checkout is made here, inside
 * the workbench, from a local clone of it: nothing from the repo is checked out on the host (ADR 0003, amendment 6).
 * An empty template keeps any hook of the source out of the clone; the repo's own hooks arrive with the files and
 * are installed by its setup command, as in host mode.
 */
async function cloneIntoWorkdir(config: Config, input: ShiftInput, hostEnv: Env, env: Env): Promise<void> {
  const home = env["HOME"];
  if (home) mkdirSync(home, { recursive: true, mode: 0o700 });
  try {
    if (!statSync(config.repoSource).isDirectory()) throw new Error("not a directory");
  } catch {
    throw new ShiftFailure("the repo the Dispatcher provides is missing from the workbench");
  }
  const parent = dirname(config.workdir);
  mkdirSync(parent, { recursive: true });
  const clone = await git(
    parent,
    [
      "-c",
      "safe.directory=*",
      "clone",
      "--quiet",
      "--no-hardlinks",
      "--no-recurse-submodules",
      "--no-checkout",
      "--template=",
      "--",
      config.repoSource,
      config.workdir,
    ],
    hostEnv,
  );
  if (clone.exitCode !== 0) throw new ShiftFailure(`cloning the repo inside the workbench failed: ${oneLine(clone.stderr).slice(-400)}`);
  const known = await git(config.workdir, ["cat-file", "-e", `${input.base_sha}^{commit}`], hostEnv);
  if (known.exitCode !== 0) throw new ShiftFailure("the base commit is not in the repo the Dispatcher provided");
  // The empty template leaves no hooks directory; hook installers and `cp x .git/hooks/y` setups expect one.
  mkdirSync(join(config.workdir, ".git", "hooks"), { recursive: true });
  // The base commit is checked out by prepareBranch, which creates the shift branch at it.
}

async function prepareBranch(workdir: string, input: ShiftInput, branch: string, hostEnv: Env, env: Env): Promise<void> {
  const inside = await git(workdir, ["rev-parse", "--is-inside-work-tree"], hostEnv);
  if (inside.exitCode !== 0 || inside.stdout.trim() !== "true") throw new ShiftFailure("NIGHTSHIFT_WORKDIR is not a git work tree");
  const known = await git(workdir, ["cat-file", "-e", `${input.base_sha}^{commit}`], hostEnv);
  if (known.exitCode !== 0) throw new ShiftFailure("the base commit is not in the work directory");
  await gitOut(workdir, ["checkout", "--quiet", "-b", branch, input.base_sha], hostEnv);
  const name = env["NIGHTSHIFT_GIT_NAME"] || DEFAULT_GIT_NAME;
  const email = env["NIGHTSHIFT_GIT_EMAIL"] || DEFAULT_GIT_EMAIL;
  await gitOut(workdir, ["config", "--local", "user.name", name], hostEnv);
  await gitOut(workdir, ["config", "--local", "user.email", email], hostEnv);
  // A signing key or prompt on the owner's machine must not hang an unattended commit.
  await gitOut(workdir, ["config", "--local", "commit.gpgsign", "false"], hostEnv);
  await gitOut(workdir, ["config", "--local", "tag.gpgsign", "false"], hostEnv);
}

async function countCommits(workdir: string, baseSha: string, branch: string, env: Env): Promise<number> {
  const out = await gitOut(workdir, ["rev-list", "--count", `${baseSha}..refs/heads/${branch}`], env);
  return Number.parseInt(out, 10);
}

/** Commits whatever the agent left uncommitted. The repo's commit hooks run as usual. */
async function commitLeftovers(workdir: string, branch: string, env: Env, scrub: (t: string) => string): Promise<void> {
  const head = await git(workdir, ["symbolic-ref", "-q", "HEAD"], env);
  if (head.stdout.trim() !== `refs/heads/${branch}`) {
    throw new ShiftFailure(`the agent left the checkout somewhere other than the branch ${branch}`);
  }
  await gitOut(workdir, ["add", "-A"], env);
  const staged = await git(workdir, ["diff", "--cached", "--quiet"], env);
  if (staged.exitCode === 0) return;
  if (staged.exitCode !== 1) throw new ShiftFailure(`git diff failed: ${staged.stderr.trim()}`);
  const commit = await git(workdir, ["commit", "--quiet", "-m", "Apply remaining agent changes"], env);
  if (commit.exitCode !== 0) {
    throw new ShiftFailure(
      `committing the agent's remaining changes failed (a commit hook may have rejected it): ${oneLine(scrub(tailText(`${commit.stdout}\n${commit.stderr}`, 800)))}`,
    );
  }
}

/** Writes changes.patch and shift.bundle when the branch has commits beyond the base. */
async function exportWork(config: Config, result: ShiftResult, branch: string, env: Env): Promise<void> {
  const exists = await git(config.workdir, ["rev-parse", "--verify", "--quiet", `refs/heads/${branch}`], env);
  if (exists.exitCode !== 0) return;
  const commits = await countCommits(config.workdir, result.base_sha, branch, env);
  if (commits === 0) return;
  result.commits = commits;
  result.head_sha = await gitOut(config.workdir, ["rev-parse", `refs/heads/${branch}`], env);
  const patch = await git(
    config.workdir,
    ["format-patch", "--stdout", "--binary", `${result.base_sha}..refs/heads/${branch}`],
    env,
    { stdoutFile: join(config.outputDir, "changes.patch") },
  );
  if (patch.exitCode !== 0) throw new Error(`git format-patch failed: ${patch.stderr.trim()}`);
  // The base is excluded, so the bundle holds exactly one ref and only the agent's commits.
  await gitOut(config.workdir, ["bundle", "create", join(config.outputDir, "shift.bundle"), `refs/heads/${branch}`, `^${result.base_sha}`], env);
}

function writeResult(outputDir: string, result: ShiftResult, scrub: (t: string) => string): void {
  const out: ShiftResult = { ...result };
  if (out.reason !== undefined) out.reason = scrub(out.reason);
  if (out.summary !== undefined) out.summary = scrub(out.summary).slice(0, SUMMARY_MAX);
  writeFileSync(join(outputDir, "result.json"), `${JSON.stringify(out, null, 2)}\n`);
}

function isMainModule(): boolean {
  const entry = process.argv[1];
  if (entry === undefined) return false;
  try {
    return realpathSync(fileURLToPath(import.meta.url)) === realpathSync(resolvePath(entry));
  } catch {
    return false;
  }
}

/**
 * Subcommands of the same entry point (the workbench image has one entrypoint): `judge` runs the eval judge (slice 7) and
 * `prompt-hash <input.json>` prints the SHA-256 of the first prompt that input would produce. Anything else runs a shift.
 */
async function entry(argv: readonly string[]): Promise<number> {
  const [, , sub, arg] = argv;
  if (sub === "judge") return judgeMain();
  if (sub === "prompt-hash") {
    if (arg === undefined) {
      process.stderr.write("usage: main.js prompt-hash <input.json>\n");
      return 2;
    }
    try {
      process.stdout.write(`${promptSha256(parseInput(readFileSync(resolvePath(arg), "utf8")))}\n`);
      return 0;
    } catch (e) {
      process.stderr.write(`[agent-host] prompt-hash: ${(e as Error).message}\n`);
      return 2;
    }
  }
  return main();
}

if (isMainModule()) {
  entry(process.argv).then(
    (code) => {
      process.exitCode = code;
    },
    (e: unknown) => {
      process.stderr.write(`[agent-host] fatal: ${(e as Error).message}\n`);
      process.exitCode = 2;
    },
  );
}
