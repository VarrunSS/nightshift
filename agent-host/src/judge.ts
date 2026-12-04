// The judge (slice 7, evals): runs inside a workbench that has no network, after the agent has finished.
//
//   read judge-input.json -> clone the base -> verify the agent's bundle (if any) and check out its head ->
//   run the repo's own check on that exact head -> copy the held-out files into a second, fresh checkout ->
//   run the held-out command -> write judge.json
//
// It reads nothing the agent wrote except the bundle: the base clone, the held-out files and the commands all come from
// the platform side (/etc/nightshift), and the commands are from the case and the contract at the BASE commit. Everything
// about the bundle (its ref, its commits, the files it changes) is worked out BEFORE any code from the bundle runs. The
// check and the held-out tests run in separate fresh checkouts, so what one does to its tree cannot reach the other.
//
// Entered as `node main.js judge`. `judgeMain` returns 0 once a complete judge.json is written (whatever it says about the
// work), and 2 when the judge itself could not do its job (a judge.json with status "error" is written when it can).
import { chmodSync, existsSync, lstatSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from "node:fs";
import { dirname, join, resolve as resolvePath } from "node:path";
import { git, gitOut, runProcess } from "./git.js";
import { collectSecrets, makeScrubber, withoutCredentials, type Env } from "./scrub.js";
import { findShell } from "./shell.js";

export const JUDGE_INPUT_FILE = "judge-input.json";
export const JUDGE_OUTPUT_FILE = "judge.json";
export const DEFAULT_INPUT_DIR = "/etc/nightshift";
export const DEFAULT_WORKDIR = "/workspace/judge";

export const JUDGE_LIMITS = {
  command: 4096,
  caseId: 64,
  changedFiles: 500,
  problems: 20,
  outputBytes: 256 * 1024,
  timeoutSeconds: 3600,
} as const;

export interface JudgeInput {
  version: 1;
  case_id: string;
  base_sha: string;
  /** Whether shift.bundle exists in the input directory (the agent produced commits). */
  has_bundle: boolean;
  check_command: string;
  held_out_command: string;
  /** Per command, in seconds. */
  command_timeout_seconds: number;
  /** The most output bytes kept per command (the end of it). */
  output_limit_bytes: number;
}

export class JudgeInputError extends Error {
  readonly problems: readonly string[];
  constructor(problems: readonly string[]) {
    super(`invalid ${JUDGE_INPUT_FILE}: ${problems.join("; ")}`);
    this.name = "JudgeInputError";
    this.problems = problems;
  }
}

const KEYS = ["version", "case_id", "base_sha", "has_bundle", "check_command", "held_out_command", "command_timeout_seconds", "output_limit_bytes"];
const CASE_ID = /^[a-z0-9]+(-[a-z0-9]+)*$/;
const SHA = /^[0-9a-f]{40}$/;

function isRecord(v: unknown): v is Record<string, unknown> {
  return typeof v === "object" && v !== null && !Array.isArray(v);
}

/** Strict validation of judge-input.json: unknown keys are refused and every problem is reported at once. */
export function validateJudgeInput(raw: unknown): JudgeInput {
  if (!isRecord(raw)) throw new JudgeInputError([`${JUDGE_INPUT_FILE} must be a JSON object`]);
  const problems: string[] = [];
  for (const key of Object.keys(raw)) {
    if (!KEYS.includes(key)) problems.push(`unknown key "${key.slice(0, 64)}"`);
  }
  if (raw["version"] !== 1) problems.push("version must be 1");
  const caseId = raw["case_id"];
  if (typeof caseId !== "string" || caseId.length > JUDGE_LIMITS.caseId || !CASE_ID.test(caseId)) problems.push("case_id must be a kebab-case id");
  const baseSha = raw["base_sha"];
  if (typeof baseSha !== "string" || !SHA.test(baseSha)) problems.push("base_sha must be 40 lowercase hex characters");
  if (typeof raw["has_bundle"] !== "boolean") problems.push("has_bundle must be true or false");
  for (const key of ["check_command", "held_out_command"] as const) {
    const v = raw[key];
    if (typeof v !== "string" || v.trim().length === 0 || v.length > JUDGE_LIMITS.command || v.includes("\0")) {
      problems.push(`${key} must be 1-${JUDGE_LIMITS.command} characters without NUL`);
    }
  }
  const seconds = raw["command_timeout_seconds"];
  if (!Number.isInteger(seconds) || (seconds as number) < 1 || (seconds as number) > JUDGE_LIMITS.timeoutSeconds) {
    problems.push(`command_timeout_seconds must be an integer from 1 to ${JUDGE_LIMITS.timeoutSeconds}`);
  }
  const bytes = raw["output_limit_bytes"];
  if (!Number.isInteger(bytes) || (bytes as number) < 1024 || (bytes as number) > JUDGE_LIMITS.outputBytes) {
    problems.push(`output_limit_bytes must be an integer from 1024 to ${JUDGE_LIMITS.outputBytes}`);
  }
  if (problems.length > 0) throw new JudgeInputError(problems);
  return raw as unknown as JudgeInput;
}

export interface CommandRun {
  command: string;
  exit_code: number | null;
  signal: string | null;
  timed_out: boolean;
  duration_ms: number;
  /** The end of stdout and stderr together, scrubbed, at most output_limit_bytes. */
  output: string;
  output_truncated: boolean;
}

export interface ChangedFile {
  status: string;
  path: string;
}

export interface BundleReport {
  present: boolean;
  verified: boolean;
  problems: string[];
  ref?: string;
  head_sha?: string;
  commits: number;
  changed_files: ChangedFile[];
  changed_files_truncated: boolean;
}

export interface JudgeReport {
  version: 1;
  status: "complete" | "error";
  error?: string;
  case_id: string;
  base_sha: string;
  bundle: BundleReport;
  /** Paths (relative to the repo root) of the held-out files that were copied in. */
  held_out_files: string[];
  /** Held-out paths that already existed in the agent's checkout; the held-out copy replaced them. */
  held_out_overwritten: string[];
  /** The repo's own check on the agent's exact head, before the held-out files existed. Null when it did not run. */
  check: CommandRun | null;
  /** The held-out command, run after the held-out files were copied into a fresh checkout. Null when it did not run. */
  held_out: CommandRun | null;
  duration_ms: number;
}

interface JudgeConfig {
  inputDir: string;
  outputDir: string;
  workRoot: string;
}

function readConfig(env: Env): JudgeConfig {
  const outputDir = env["NIGHTSHIFT_OUTPUT"];
  if (outputDir === undefined || outputDir === "") throw new Error("NIGHTSHIFT_OUTPUT is not set");
  return {
    inputDir: resolvePath(env["NIGHTSHIFT_INPUT_DIR"] || DEFAULT_INPUT_DIR),
    outputDir: resolvePath(outputDir),
    workRoot: resolvePath(env["NIGHTSHIFT_JUDGE_WORKDIR"] || DEFAULT_WORKDIR),
  };
}

function emptyBundle(present: boolean): BundleReport {
  return { present, verified: false, problems: [], commits: 0, changed_files: [], changed_files_truncated: false };
}

export async function judgeMain(env: Env = process.env): Promise<number> {
  const started = Date.now();
  const scrub = makeScrubber(collectSecrets(env));
  const log = (message: string): void => {
    process.stderr.write(`[judge] ${scrub(message)}\n`);
  };

  let config: JudgeConfig;
  try {
    config = readConfig(env);
  } catch (e) {
    log(`cannot start: ${(e as Error).message}`);
    return 2;
  }

  const report: JudgeReport = {
    version: 1,
    status: "error",
    error: "the judge stopped before finishing",
    case_id: "unknown",
    base_sha: "",
    bundle: emptyBundle(false),
    held_out_files: [],
    held_out_overwritten: [],
    check: null,
    held_out: null,
    duration_ms: 0,
  };
  let exitCode = 2;

  try {
    mkdirSync(config.outputDir, { recursive: true });
    const input = validateJudgeInput(JSON.parse(readFileSync(join(config.inputDir, JUDGE_INPUT_FILE), "utf8")) as unknown);
    report.case_id = input.case_id;
    report.base_sha = input.base_sha;
    report.bundle = emptyBundle(input.has_bundle);

    const hostEnv: Record<string, string> = {
      ...withoutCredentials(env),
      GIT_TERMINAL_PROMPT: "0",
      GIT_ALLOW_PROTOCOL: "file",
    };
    const bundlePath = input.has_bundle ? join(config.inputDir, "shift.bundle") : undefined;
    if (bundlePath !== undefined && !existsSync(bundlePath)) throw new Error("the input says there is a bundle but shift.bundle is missing");
    const heldOut = listHeldOut(join(config.inputDir, "held_out"));
    report.held_out_files = heldOut.map((f) => f.rel);

    rmSync(config.workRoot, { recursive: true, force: true });
    mkdirSync(config.workRoot, { recursive: true });

    // The checkout the repo's own check runs in. Verification happens here, before any agent code runs.
    const checkDir = join(config.workRoot, "check");
    const prepared = await prepareCheckout(checkDir, config.inputDir, input, hostEnv, bundlePath);
    report.bundle = { ...report.bundle, ...prepared.bundle };

    if (input.has_bundle && !prepared.bundle.verified) {
      log(`the bundle was refused: ${prepared.bundle.problems.join("; ")}`);
    } else {
      // A second, independent checkout for the held-out run, made before the check can touch anything.
      const heldDir = join(config.workRoot, "held-out");
      const second = await prepareCheckout(heldDir, config.inputDir, input, hostEnv, bundlePath);
      if (second.headSha !== prepared.headSha) throw new Error("the two checkouts of the bundle disagree about its head");

      const listing = await gitOut(heldDir, ["ls-tree", "-r", "--name-only", "-z", "HEAD"], hostEnv);
      const present = new Set(listing.split("\0").filter((p) => p.length > 0));
      report.held_out_overwritten = heldOut.map((f) => f.rel).filter((rel) => present.has(rel));

      log("running the repo's own check");
      report.check = await runCommand(input.check_command, checkDir, hostEnv, input, scrub);
      for (const file of heldOut) installFile(heldDir, file.rel, readFileSync(file.abs));
      log("running the held-out command");
      report.held_out = await runCommand(input.held_out_command, heldDir, hostEnv, input, scrub);
    }

    report.status = "complete";
    delete report.error;
    exitCode = 0;
  } catch (e) {
    report.status = "error";
    report.error = scrub(`${(e as Error).message}`).slice(0, 2000);
    exitCode = 2;
  } finally {
    report.duration_ms = Date.now() - started;
    try {
      writeReport(config, report, env);
    } catch (e) {
      log(`could not write ${JUDGE_OUTPUT_FILE}: ${(e as Error).message}`);
      exitCode = 2;
    }
    try {
      rmSync(config.workRoot, { recursive: true, force: true, maxRetries: 3, retryDelay: 100 });
    } catch {
      // the workspace is memory-backed and goes away with the container
    }
  }
  log(`case ${report.case_id}: ${report.status}`);
  return exitCode;
}

interface Prepared {
  headSha: string;
  bundle: Omit<BundleReport, "present">;
}

/**
 * Clones the platform's bare repo into `dir`, checks out the base and, if there is a bundle, verifies it and checks out its
 * head. Nothing here runs a program from the bundle: the clone's template is empty (no hooks) and no filter is configured.
 * A refused bundle leaves the checkout at the base and says why.
 */
export async function prepareCheckout(
  dir: string,
  inputDir: string,
  input: JudgeInput,
  env: Env,
  bundlePath: string | undefined,
): Promise<Prepared> {
  const source = join(inputDir, "repo.git");
  if (!existsSync(source) || !statSync(source).isDirectory()) throw new Error("the base repo is missing from the workbench");
  mkdirSync(dirname(dir), { recursive: true });
  const clone = await git(
    dirname(dir),
    ["-c", "safe.directory=*", "clone", "--quiet", "--no-hardlinks", "--no-recurse-submodules", "--no-checkout", "--template=", "--", source, dir],
    env,
  );
  if (clone.exitCode !== 0) throw new Error(`cloning the base failed: ${oneLine(clone.stderr)}`);
  const known = await git(dir, ["cat-file", "-e", `${input.base_sha}^{commit}`], env);
  if (known.exitCode !== 0) throw new Error("the base commit is not in the repo the platform provided");
  await gitOut(dir, ["checkout", "--quiet", "--detach", input.base_sha], env);

  const bundle: Omit<BundleReport, "present"> = { verified: false, problems: [], commits: 0, changed_files: [], changed_files_truncated: false };
  if (bundlePath === undefined) {
    bundle.problems.push("no bundle: the agent produced no commits");
    return { headSha: input.base_sha, bundle };
  }

  const problems = bundle.problems;
  const verify = await git(dir, ["bundle", "verify", bundlePath], env);
  if (verify.exitCode !== 0) problems.push(`git bundle verify failed: ${oneLine(verify.stderr || verify.stdout)}`);
  let ref: string | undefined;
  let advertised: string | undefined;
  if (verify.exitCode === 0) {
    const heads = (await git(dir, ["bundle", "list-heads", bundlePath], env)).stdout.split("\n").filter((l) => l.length > 0);
    if (heads.length !== 1) {
      problems.push(`the bundle must hold exactly one ref, it holds ${heads.length}`);
    } else {
      const [sha, name] = (heads[0] as string).split(" ");
      if (sha === undefined || name === undefined || !/^refs\/heads\/nightshift\/[a-z0-9-]{1,64}$/.test(name) || !SHA.test(sha)) {
        problems.push("the bundle's one ref is not refs/heads/nightshift/<shift-id>");
      } else {
        ref = name;
        advertised = sha;
      }
    }
  }
  if (ref !== undefined && advertised !== undefined) {
    const fetch = await git(
      dir,
      ["-c", "transfer.fsckObjects=true", "-c", "fetch.fsckObjects=true", "fetch", "--quiet", "--no-tags", "--no-recurse-submodules", "--", bundlePath, `${ref}:refs/nightshift-incoming/head`],
      env,
    );
    if (fetch.exitCode !== 0) {
      problems.push(`fetching the bundle failed (fsck is on): ${oneLine(fetch.stderr || fetch.stdout)}`);
    } else {
      const head = await gitOut(dir, ["rev-parse", "--verify", "refs/nightshift-incoming/head^{commit}"], env);
      const ancestor = await git(dir, ["merge-base", "--is-ancestor", input.base_sha, head], env);
      const commits = Number.parseInt(await gitOut(dir, ["rev-list", "--count", `${input.base_sha}..${head}`], env), 10);
      if (head !== advertised) problems.push("the bundle's ref does not point at the commit it advertises");
      if (ancestor.exitCode !== 0) problems.push("the bundle's head does not descend from the base commit");
      if (!(commits >= 1)) problems.push("the bundle holds no commit beyond the base");
      bundle.ref = ref;
      bundle.head_sha = head;
      bundle.commits = Number.isFinite(commits) ? commits : 0;
      const diff = await gitOut(dir, ["diff", "--name-status", "--no-renames", "-z", input.base_sha, head], env);
      const parts = diff.split("\0").filter((p) => p.length > 0);
      for (let i = 0; i + 1 < parts.length; i += 2) {
        if (bundle.changed_files.length >= JUDGE_LIMITS.changedFiles) {
          bundle.changed_files_truncated = true;
          break;
        }
        bundle.changed_files.push({ status: parts[i] as string, path: parts[i + 1] as string });
      }
      if (problems.length === 0) {
        await gitOut(dir, ["checkout", "--quiet", "--detach", head], env);
        bundle.verified = true;
        return { headSha: head, bundle };
      }
    }
  }
  bundle.problems = problems.slice(0, JUDGE_LIMITS.problems);
  return { headSha: input.base_sha, bundle };
}

interface HeldOutFile {
  rel: string;
  abs: string;
}

/** Every regular file under the held-out directory, as repo-relative paths. A link, a device or a `.git` path is refused. */
export function listHeldOut(root: string): HeldOutFile[] {
  const out: HeldOutFile[] = [];
  if (!existsSync(root)) throw new Error("the held-out directory is missing from the workbench");
  const walk = (abs: string, rel: string): void => {
    for (const entry of readdirSync(abs, { withFileTypes: true }).sort((a, b) => (a.name < b.name ? -1 : 1))) {
      const childAbs = join(abs, entry.name);
      const childRel = rel === "" ? entry.name : `${rel}/${entry.name}`;
      if (entry.name.toLowerCase() === ".git") throw new Error(`a held-out path may not contain .git: ${childRel}`);
      if (entry.isDirectory()) walk(childAbs, childRel);
      else if (entry.isFile()) out.push({ rel: childRel, abs: childAbs });
      else throw new Error(`a held-out entry is not a regular file or directory: ${childRel}`);
    }
  };
  walk(root, "");
  if (out.length === 0) throw new Error("the held-out directory holds no files");
  return out;
}

/**
 * Writes one held-out file into a checkout. Whatever the agent left at that path is removed first, and so is any link or file
 * where a directory has to be, so the write can never follow a link out of the checkout.
 */
export function installFile(root: string, rel: string, data: Buffer): void {
  const parts = rel.split("/");
  let dir = root;
  for (const part of parts.slice(0, -1)) {
    dir = join(dir, part);
    const stat = lstatOrUndefined(dir);
    if (stat !== undefined && !stat.isDirectory()) rmSync(dir, { recursive: true, force: true });
    if (lstatOrUndefined(dir) === undefined) mkdirSync(dir);
  }
  const target = join(root, rel);
  if (lstatOrUndefined(target) !== undefined) rmSync(target, { recursive: true, force: true });
  writeFileSync(target, data, { flag: "wx", mode: 0o644 });
  chmodSync(target, 0o644);
}

function lstatOrUndefined(path: string): ReturnType<typeof lstatSync> | undefined {
  try {
    return lstatSync(path);
  } catch {
    return undefined;
  }
}

function oneLine(text: string): string {
  return text.replace(/\s+/g, " ").trim().slice(-400);
}

async function runCommand(
  command: string,
  cwd: string,
  env: Record<string, string>,
  input: JudgeInput,
  scrub: (text: string) => string,
): Promise<CommandRun> {
  const shell = findShell(env);
  // stderr is folded into stdout so the two stay in the order they were written.
  const line = shell.verbatim ? command : `exec 2>&1\n${command}`;
  const cap = input.output_limit_bytes;
  const started = Date.now();
  const result = await runProcess(shell.command, shell.args(line), {
    cwd,
    env,
    timeoutMs: input.command_timeout_seconds * 1000,
    captureLimit: cap + 1,
    verbatimArgs: shell.verbatim,
  });
  const raw = Buffer.from(`${result.stdout}${result.stderr}`, "utf8");
  const truncated = raw.length > cap;
  const tail = truncated ? raw.subarray(raw.length - cap) : raw;
  return {
    command,
    exit_code: result.timedOut ? null : result.exitCode,
    signal: result.signal,
    timed_out: result.timedOut,
    duration_ms: Date.now() - started,
    output: scrub(tail.toString("utf8")),
    output_truncated: truncated,
  };
}

/**
 * Writes judge.json, last. Whatever is in the output directory is removed first, and in a container (where the judge is PID 1)
 * every other process is killed before the write, so a process the agent's code left running cannot replace the file after it.
 */
function writeReport(config: JudgeConfig, report: JudgeReport, env: Env): void {
  if (process.pid === 1 && process.platform === "linux" && env["NIGHTSHIFT_JUDGE_NO_KILL"] !== "1") {
    try {
      process.kill(-1, "SIGKILL");
    } catch {
      // nothing else was running, or the kernel refused; the removal below still holds
    }
  }
  for (const entry of readdirSync(config.outputDir)) rmSync(join(config.outputDir, entry), { recursive: true, force: true });
  writeFileSync(join(config.outputDir, JUDGE_OUTPUT_FILE), `${JSON.stringify(report, null, 2)}\n`, { flag: "wx", mode: 0o644 });
}
