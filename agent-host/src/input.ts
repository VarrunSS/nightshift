// Strict validation of input.json, the contract between the Dispatcher (or `run-local`) and the
// agent host. Everything here is checked as if a stranger wrote it: unknown keys are refused, and
// every problem is reported at once.
import { AUTH_MODES, type AuthMode } from "./credentials.js";

export interface ShiftInput {
  shift_id: string;
  repo: string;
  base_ref: string;
  base_sha: string;
  issue: { number: number; title: string; body: string };
  commands: Record<string, string>;
  adapter: string;
  auth: AuthMode;
  max_rehearsals: number;
}

export class InputError extends Error {
  readonly problems: readonly string[];
  constructor(problems: readonly string[]) {
    super(`invalid input.json: ${problems.join("; ")}`);
    this.name = "InputError";
    this.problems = problems;
  }
}

export const LIMITS = {
  title: 1000,
  body: 256 * 1024,
  command: 4096,
  commands: 32,
  repo: 200,
  ref: 255,
  maxRehearsals: 10,
} as const;

const ID = /^[a-z0-9-]{1,64}$/;
const SHA = /^[0-9a-f]{40}$/;
const COMMAND_NAME = /^[A-Za-z0-9_-]{1,64}$/;
// eslint-disable-next-line no-control-regex
const CONTROL = /[\u0000-\u001f\u007f]/;

const TOP_KEYS = ["shift_id", "repo", "base_ref", "base_sha", "issue", "commands", "adapter", "auth", "max_rehearsals"];
const ISSUE_KEYS = ["number", "title", "body"];

function isRecord(v: unknown): v is Record<string, unknown> {
  return typeof v === "object" && v !== null && !Array.isArray(v);
}

/** Ref sanity: a plain branch or tag name, as `git check-ref-format` would accept, and no leading dash. */
export function isSaneRef(ref: string): boolean {
  if (ref.length === 0 || ref.length > LIMITS.ref) return false;
  if (CONTROL.test(ref) || /[\s~^:?*[\\]/.test(ref)) return false;
  if (ref.startsWith("-") || ref.startsWith("/") || ref.endsWith("/") || ref.endsWith(".")) return false;
  if (ref.includes("..") || ref.includes("@{") || ref.includes("//") || ref === "@") return false;
  if (ref.endsWith(".lock")) return false;
  return ref.split("/").every((part) => part.length > 0 && !part.startsWith(".") && !part.endsWith(".lock"));
}

function unknownKeys(obj: Record<string, unknown>, allowed: readonly string[], where: string, problems: string[]): void {
  for (const key of Object.keys(obj)) {
    if (!allowed.includes(key)) problems.push(`${where}: unknown key "${key.slice(0, 64)}"`);
  }
}

function str(obj: Record<string, unknown>, key: string, where: string, problems: string[]): string | undefined {
  const v = obj[key];
  if (typeof v !== "string") {
    problems.push(`${where}${key} must be a string`);
    return undefined;
  }
  return v;
}

export function validateInput(raw: unknown): ShiftInput {
  const problems: string[] = [];
  if (!isRecord(raw)) throw new InputError(["input.json must be a JSON object"]);
  unknownKeys(raw, TOP_KEYS, "input", problems);

  const shiftId = str(raw, "shift_id", "", problems);
  if (shiftId !== undefined && !ID.test(shiftId)) problems.push("shift_id must match ^[a-z0-9-]{1,64}$");

  const repo = str(raw, "repo", "", problems);
  if (repo !== undefined && (repo.length === 0 || repo.length > LIMITS.repo || CONTROL.test(repo))) {
    problems.push(`repo must be 1-${LIMITS.repo} printable characters`);
  }

  const baseRef = str(raw, "base_ref", "", problems);
  if (baseRef !== undefined && !isSaneRef(baseRef)) problems.push("base_ref is not a plain ref name");

  const baseSha = str(raw, "base_sha", "", problems);
  if (baseSha !== undefined && !SHA.test(baseSha)) problems.push("base_sha must be 40 lowercase hex characters");

  const adapter = str(raw, "adapter", "", problems);
  if (adapter !== undefined && !ID.test(adapter)) problems.push("adapter must match ^[a-z0-9-]{1,64}$");

  const auth = str(raw, "auth", "", problems);
  if (auth !== undefined && !(AUTH_MODES as readonly string[]).includes(auth)) {
    problems.push(`auth must be one of ${AUTH_MODES.join(", ")}`);
  }

  const maxRehearsals = raw["max_rehearsals"];
  if (!Number.isInteger(maxRehearsals) || (maxRehearsals as number) < 0 || (maxRehearsals as number) > LIMITS.maxRehearsals) {
    problems.push(`max_rehearsals must be an integer from 0 to ${LIMITS.maxRehearsals}`);
  }

  let issue: ShiftInput["issue"] | undefined;
  const rawIssue = raw["issue"];
  if (!isRecord(rawIssue)) {
    problems.push("issue must be an object");
  } else {
    unknownKeys(rawIssue, ISSUE_KEYS, "issue", problems);
    const number = rawIssue["number"];
    if (!Number.isInteger(number) || (number as number) < 0 || (number as number) > Number.MAX_SAFE_INTEGER) {
      problems.push("issue.number must be a non-negative integer");
    }
    const title = str(rawIssue, "title", "issue.", problems);
    if (title !== undefined && (title.trim().length === 0 || title.length > LIMITS.title)) {
      problems.push(`issue.title must be 1-${LIMITS.title} characters`);
    }
    const body = str(rawIssue, "body", "issue.", problems);
    if (body !== undefined && body.length > LIMITS.body) problems.push(`issue.body is longer than ${LIMITS.body} characters`);
    if (typeof number === "number" && title !== undefined && body !== undefined) issue = { number, title, body };
  }

  const commands: Record<string, string> = {};
  const rawCommands = raw["commands"];
  if (!isRecord(rawCommands)) {
    problems.push("commands must be an object");
  } else {
    const names = Object.keys(rawCommands);
    if (names.length > LIMITS.commands) problems.push(`commands has more than ${LIMITS.commands} entries`);
    for (const name of names) {
      const value = rawCommands[name];
      if (!COMMAND_NAME.test(name)) problems.push(`commands: bad name "${name.slice(0, 64)}"`);
      else if (typeof value !== "string") problems.push(`commands.${name} must be a string`);
      else if (value.trim().length === 0 || value.length > LIMITS.command || value.includes("\0")) {
        problems.push(`commands.${name} must be 1-${LIMITS.command} characters without NUL`);
      } else commands[name] = value;
    }
    for (const required of ["setup", "check"]) {
      if (!(required in commands)) problems.push(`commands.${required} is required`);
    }
  }

  if (problems.length > 0 || issue === undefined) throw new InputError(problems);
  return {
    shift_id: shiftId as string,
    repo: repo as string,
    base_ref: baseRef as string,
    base_sha: baseSha as string,
    issue,
    commands,
    adapter: adapter as string,
    auth: auth as AuthMode,
    max_rehearsals: maxRehearsals as number,
  };
}

export function parseInput(json: string): ShiftInput {
  let raw: unknown;
  try {
    raw = JSON.parse(json);
  } catch {
    throw new InputError(["input.json is not valid JSON"]);
  }
  return validateInput(raw);
}
