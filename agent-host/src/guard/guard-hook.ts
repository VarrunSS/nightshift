#!/usr/bin/env node
// PreToolUse hook for Claude Code's Bash tool. It reads the tool call as JSON on stdin and exits 2,
// with the reason on stderr, when the command would skip the repository's git hooks, rewrite
// history behind them, or edit the files that police the agent.
//
// THIS IS A GUARD AGAINST HABIT AND PROMPT INJECTION, NOT A SECURITY BOUNDARY. It reads the command
// text, so a determined agent can get around it (a script file, an obfuscated variable, a tool that
// is not Bash). The real checks are the rehearsal's hooks and, later, the Gatekeeper, which do not
// depend on what the agent typed. It fails closed: input it cannot parse is blocked.
import { realpathSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { resolve as resolvePath } from "node:path";

export interface Verdict {
  allow: boolean;
  reason?: string;
}

interface Word {
  text: string;
}

interface Segment {
  words: Word[];
  /** Words that follow an unquoted `>`: the files this segment writes. */
  redirectTargets: string[];
  /** Heredoc bodies and here-strings: input to the command, and a script if the command is a shell. */
  stdinText: string[];
}

interface Tokens {
  segments: Segment[];
  /** Bodies of `$(...)` and backticks found inside double quotes. They run whatever the command is. */
  substitutions: string[];
}

const MAX_DEPTH = 5;

function newSegment(): Segment {
  return { words: [], redirectTargets: [], stdinText: [] };
}

function isEmpty(s: Segment): boolean {
  return s.words.length === 0 && s.redirectTargets.length === 0 && s.stdinText.length === 0;
}

/** Bodies of `$( ... )` and `` `...` `` in `text`, for the text of a double-quoted string. */
function extractSubstitutions(text: string): string[] {
  const found: string[] = [];
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (c === "\\") {
      i++;
    } else if (c === "$" && text[i + 1] === "(") {
      let depth = 1;
      let j = i + 2;
      for (; j < text.length && depth > 0; j++) {
        if (text[j] === "(") depth++;
        else if (text[j] === ")") depth--;
      }
      found.push(text.slice(i + 2, depth === 0 ? j - 1 : j));
      i = j - 1;
    } else if (c === "`") {
      const end = text.indexOf("`", i + 1);
      found.push(text.slice(i + 1, end === -1 ? text.length : end));
      i = end === -1 ? text.length : end;
    }
  }
  return found;
}

/** Decodes the inside of $'...' (ANSI-C quoting): \xHH, \NNN, \n, \t and so on. */
function decodeAnsiC(raw: string): string {
  return raw.replace(/\\(x[0-9a-fA-F]{1,2}|[0-7]{1,3}|u[0-9a-fA-F]{1,4}|.)/gs, (_m, e: string) => {
    if (e[0] === "x") return String.fromCharCode(parseInt(e.slice(1), 16));
    if (e[0] === "u" && e.length > 1) return String.fromCharCode(parseInt(e.slice(1), 16));
    if (/^[0-7]+$/.test(e)) return String.fromCharCode(parseInt(e, 8));
    const simple: Record<string, string> = { n: "\n", t: "\t", r: "\r", a: "\x07", b: "\b", e: "\x1b", f: "\f", v: "\v" };
    return simple[e] ?? e;
  });
}

/**
 * Splits a command into segments (at ; & | ( ) ` and newlines outside quotes) of words with the
 * quotes removed, so `git commit "-n"` and `git commit -m "fix -n"` are told apart. Heredoc bodies
 * are kept apart from the words: they are data unless the command is a shell.
 */
export function tokenize(cmd: string): Tokens {
  const segments: Segment[] = [];
  const substitutions: string[] = [];
  let seg = newSegment();
  let word: string | null = null;
  let redirectNext = false;
  let hereStringNext = false;
  let heredocNext: { strip: boolean } | null = null;
  const heredocs: Array<{ seg: Segment; delimiter: string; strip: boolean }> = [];

  const endWord = (): void => {
    if (word === null) return;
    const text = word;
    word = null;
    if (redirectNext) {
      seg.redirectTargets.push(text);
      redirectNext = false;
    } else if (hereStringNext) {
      seg.stdinText.push(text);
      hereStringNext = false;
    } else if (heredocNext !== null) {
      heredocs.push({ seg, delimiter: text, strip: heredocNext.strip });
      heredocNext = null;
    } else {
      seg.words.push({ text });
    }
  };
  const endSegment = (): void => {
    endWord();
    redirectNext = false;
    hereStringNext = false;
    heredocNext = null;
    if (!isEmpty(seg)) segments.push(seg);
    seg = newSegment();
  };
  const readHeredocBodies = (from: number): number => {
    let pos = from;
    for (const h of heredocs.splice(0)) {
      const lines: string[] = [];
      let found = false;
      while (pos < cmd.length) {
        const nl = cmd.indexOf("\n", pos);
        const rawLine = nl === -1 ? cmd.slice(pos) : cmd.slice(pos, nl);
        pos = nl === -1 ? cmd.length : nl + 1;
        const line = (h.strip ? rawLine.replace(/^\t+/, "") : rawLine).replace(/\r$/, "");
        if (line === h.delimiter) {
          found = true;
          break;
        }
        lines.push(rawLine);
      }
      void found;
      h.seg.stdinText.push(lines.join("\n"));
    }
    return pos;
  };

  for (let i = 0; i < cmd.length; i++) {
    const c = cmd[i] as string;
    if (c === "\\") {
      if (cmd[i + 1] === "\n") {
        i++; // line continuation
      } else if (i + 1 < cmd.length) {
        word = (word ?? "") + cmd[++i];
      }
    } else if (c === "'") {
      const end = cmd.indexOf("'", i + 1);
      const stop = end === -1 ? cmd.length : end;
      word = (word ?? "") + cmd.slice(i + 1, stop);
      i = stop;
    } else if (c === "$" && cmd[i + 1] === "'") {
      let j = i + 2;
      while (j < cmd.length && cmd[j] !== "'") j += cmd[j] === "\\" ? 2 : 1;
      word = (word ?? "") + decodeAnsiC(cmd.slice(i + 2, j));
      i = j;
    } else if (c === '"') {
      let j = i + 1;
      let inner = "";
      for (; j < cmd.length && cmd[j] !== '"'; j++) {
        if (cmd[j] === "\\" && j + 1 < cmd.length) {
          const next = cmd[j + 1] as string;
          if ('"\\$`'.includes(next)) inner += next;
          else if (next !== "\n") inner += `\\${next}`;
          j++;
        } else {
          inner += cmd[j];
        }
      }
      // The raw text decides substitutions: an escaped $ is not one, but being strict is harmless.
      substitutions.push(...extractSubstitutions(cmd.slice(i + 1, j)));
      word = (word ?? "") + inner;
      i = j;
    } else if (c === "#" && word === null && (i === 0 || /[\s;&|()]/.test(cmd[i - 1] as string))) {
      const nl = cmd.indexOf("\n", i);
      i = nl === -1 ? cmd.length : nl - 1; // the newline itself still ends the segment
    } else if (c === "\n") {
      endSegment();
      i = readHeredocBodies(i + 1) - 1;
    } else if (c === " " || c === "\t" || c === "\r") {
      endWord();
    } else if (c === ">" || (c === "&" && cmd[i + 1] === ">")) {
      endWord();
      if (c === "&") i++;
      while (cmd[i + 1] === ">" || cmd[i + 1] === "|") i++;
      if (cmd[i + 1] === "&") i++; // >&2, >&1: a file descriptor, still a "target" word
      redirectNext = true;
    } else if (c === "<") {
      endWord();
      if (cmd[i + 1] === "<" && cmd[i + 2] === "<") {
        i += 2;
        hereStringNext = true;
      } else if (cmd[i + 1] === "<") {
        i++;
        const strip = cmd[i + 1] === "-";
        if (strip) i++;
        heredocNext = { strip };
      }
      // a plain `<file` leaves the file as an ordinary word
    } else if (c === "|" && cmd[i + 1] === "&") {
      i++;
      endSegment();
    } else if (c === ";" || c === "&" || c === "|" || c === "(" || c === ")" || c === "`") {
      endSegment();
    } else {
      word = (word ?? "") + c;
    }
  }
  endSegment();
  return { segments, substitutions };
}

const SHELLS = new Set(["sh", "bash", "zsh", "dash", "ksh", "ash", "fish"]);
const INTERPRETERS = new Set([
  "python", "python2", "python3", "py", "node", "nodejs", "deno", "bun", "ruby", "perl", "php",
  "lua", "pwsh", "powershell", "cmd", "osascript", "tclsh",
]);
const WRITERS = new Set([
  "cp", "mv", "ln", "rm", "rmdir", "tee", "truncate", "dd", "install", "chmod", "chown", "touch",
  "mkdir", "patch", "unlink", "shred", "rsync", "vi", "vim", "nvim", "nano", "emacs", "ed", "ex",
  "code", "notepad", "copy", "move", "del", "erase", "ren", "rename", "attrib", "icacls",
]);
/** Words that run the command after them (and take options of their own). */
const WRAPPERS = new Map<string, readonly string[]>(Object.entries({
  env: ["-u", "-C", "-S", "--unset", "--chdir"],
  command: [],
  builtin: [],
  exec: ["-a"],
  nohup: [],
  time: [],
  setsid: [],
  stdbuf: [],
  nice: ["-n"],
  timeout: ["-s", "-k", "--signal", "--kill-after"],
  sudo: ["-u", "-g", "-h", "-p", "-C", "-r", "-t", "-U"],
  doas: ["-u", "-C"],
  xargs: ["-n", "-I", "-P", "-L", "-s", "-d", "-E", "-a"],
  export: [],
  declare: [],
  typeset: [],
  readonly: [],
  local: [],
  if: [],
  then: [],
  else: [],
  elif: [],
  do: [],
  while: [],
  until: [],
  "!": [],
  "{": [],
}));
const ASSIGN = /^([A-Za-z_][A-Za-z0-9_]*)\+?=(.*)$/s;

function baseName(text: string): string {
  const name = text.split(/[\\/]/).pop() ?? text;
  return name.toLowerCase().replace(/\.(exe|cmd|bat|com)$/, "");
}

/** The reason an environment assignment skips or reroutes git hooks, if it does. */
function badAssignment(name: string, value: string): string | undefined {
  const upper = name.toUpperCase();
  if (upper === "HUSKY" || upper === "LEFTHOOK") {
    return /^(0|false|off|no)$/i.test(value) ? `${name}=${value} turns the hooks off` : undefined;
  }
  if (upper === "HUSKY_SKIP_HOOKS" || upper === "SKIP") return `${name} skips hooks`;
  if (upper === "LEFTHOOK_EXCLUDE" || upper === "PRE_COMMIT_ALLOW_NO_CONFIG") return `${name} changes which hooks run`;
  if (upper.startsWith("GIT_CONFIG_")) return `${name} overrides git configuration through the environment`;
  return undefined;
}

const PATH_RULES: Array<[RegExp, string]> = [
  [/(^|[/=])\.git\/hooks(\/|$)/, ".git/hooks"],
  [/(^|[/=])\.git\/config$/, ".git/config"],
  [/(^|[/=])\.claude\/settings[^/]*\.json$/, "Claude settings"],
  [/(^|[/=])\.mcp\.json$/, ".mcp.json"],
  [/(^|[/=])\.nightshift\.yml$/, ".nightshift.yml"],
];

/** Which protected file `text` names, if any. */
export function protectedPath(text: string): string | undefined {
  const normal = text.replace(/\\/g, "/").replace(/\/+/g, "/").toLowerCase();
  for (const [re, what] of PATH_RULES) if (re.test(normal)) return what;
  return undefined;
}

/** git commit options that take a value as the next word. */
const COMMIT_VALUE_OPTIONS = new Set([
  "-m", "-F", "-C", "-c", "-t", "--message", "--file", "--reuse-message", "--reedit-message",
  "--template", "--author", "--date", "--cleanup", "--fixup", "--squash", "--trailer",
]);
/** Short flags of git commit that take a value: the rest of the word is the value. */
const COMMIT_VALUE_FLAGS = "mFCctSu";
/** git global options that take a value as the next word. */
const GIT_GLOBAL_VALUE_OPTIONS = new Set(["-C", "--git-dir", "--work-tree", "--namespace", "--super-prefix", "--exec-path"]);

/** git accepts any unambiguous abbreviation of a long option: --no-v, --no-ve, --no-veri ... */
function isNoVerify(token: string): boolean {
  return token.length >= "--no-v".length && "--no-verify".startsWith(token) && token.startsWith("--no-v");
}

function gitReason(args: string[]): string | undefined {
  let i = 0;
  for (; i < args.length && (args[i] as string).startsWith("-"); i++) {
    const t = args[i] as string;
    if (t === "-c") {
      const value = args[i + 1] ?? "";
      if (/^core\.hookspath/i.test(value)) return "setting core.hooksPath";
      i++;
    } else if (/^-c.+/.test(t) && /hookspath/i.test(t)) {
      return "setting core.hooksPath";
    } else if (t.startsWith("--config-env")) {
      const value = t.includes("=") ? t : (args[i + 1] ?? "");
      if (/core\.hookspath/i.test(value)) return "setting core.hooksPath";
      if (!t.includes("=")) i++;
    } else if (GIT_GLOBAL_VALUE_OPTIONS.has(t)) {
      i++;
    }
  }
  const sub = args[i];
  const rest = args.slice(i + 1);
  if (sub === undefined) return undefined;

  if (["commit-tree", "update-ref", "fast-import", "replace"].includes(sub)) {
    return `git ${sub} writes history without running commit hooks`;
  }
  if (sub === "config") {
    const reads = rest.some((t) => /^(--get(-all|-regexp|-urlmatch)?|--list|-l|--show-origin)$/.test(t));
    if (!reads && rest.some((t) => /core\.hookspath/i.test(t))) return "setting core.hooksPath";
    const file = rest.find((t) => protectedPath(t) !== undefined);
    if (file !== undefined) return `git config writing ${protectedPath(file)}`;
  }

  let afterDashDash = false;
  for (let k = 0; k < rest.length; k++) {
    const t = rest[k] as string;
    if (isNoVerify(t)) return "--no-verify (or an abbreviation of it)";
    if (sub === "commit" && !afterDashDash) {
      if (t === "--") {
        afterDashDash = true;
      } else if (COMMIT_VALUE_OPTIONS.has(t)) {
        k++; // the next word is a value, such as the message
      } else if (/^-[A-Za-z]+$/.test(t)) {
        for (let n = 1; n < t.length; n++) {
          const ch = t[n] as string;
          if (ch === "n") return "git commit -n (--no-verify)";
          if (COMMIT_VALUE_FLAGS.includes(ch)) {
            if (n === t.length - 1 && !"Su".includes(ch)) k++;
            break;
          }
        }
      }
    }
  }
  return undefined;
}

function segmentReason(seg: Segment, depth: number): string | undefined {
  for (const target of seg.redirectTargets) {
    const what = protectedPath(target);
    if (what !== undefined) return `writing ${what}`;
  }

  const words = seg.words.map((w) => w.text);
  let i = 0;
  while (i < words.length) {
    const w = words[i] as string;
    const assign = ASSIGN.exec(w);
    if (assign !== null) {
      const why = badAssignment(assign[1] as string, assign[2] as string);
      if (why !== undefined) return why;
      i++;
      continue;
    }
    const wrapper = WRAPPERS.get(baseName(w));
    if (wrapper === undefined) break;
    i++;
    const name = baseName(w);
    while (i < words.length && (words[i] as string).startsWith("-")) {
      i += wrapper.includes(words[i] as string) ? 2 : 1;
    }
    if (name === "timeout" && /^\d/.test(words[i] ?? "")) i++;
  }
  const cmd = words[i];
  if (cmd === undefined) return undefined;
  const name = baseName(cmd);
  const args = words.slice(i + 1);

  if (name === "git") {
    return gitReason(args);
  }

  if (SHELLS.has(name)) {
    for (let k = 0; k < args.length; k++) {
      const t = args[k] as string;
      if (/^-[A-Za-z]*c[A-Za-z]*$/.test(t) && args[k + 1] !== undefined) {
        const why = reason(args[k + 1] as string, depth + 1);
        if (why !== undefined) return why;
        break;
      }
    }
    for (const script of seg.stdinText) {
      const why = reason(script, depth + 1);
      if (why !== undefined) return why;
    }
    return undefined;
  }
  if (name === "eval" || name === "source" || name === ".") {
    return name === "eval" ? reason(args.join(" "), depth + 1) : undefined;
  }
  const exec = args.findIndex((t) => t === "-exec" || t === "-execdir" || t === "-ok" || t === "-okdir");
  if (name === "find" && exec >= 0) {
    return reason(args.slice(exec + 1).join(" "), depth + 1);
  }

  const touchesProtected = [...args].map(protectedPath).find((p) => p !== undefined);
  if (WRITERS.has(name) && touchesProtected !== undefined) return `${name} on ${touchesProtected}`;
  if ((name === "sed" || name === "perl") && args.some((t) => /^-[A-Za-z]*i/.test(t) || t === "--in-place") && touchesProtected !== undefined) {
    return `in-place edit of ${touchesProtected}`;
  }
  if (INTERPRETERS.has(name)) {
    if (touchesProtected !== undefined) return `a script interpreter given ${touchesProtected}`;
    const code = [...args, ...seg.stdinText].join("\n");
    if (/--no-verify|core\.hookspath|\.git[\\/]+hooks/i.test(code)) return "a script that skips or edits git hooks";
  }
  return undefined;
}

function reason(command: string, depth: number): string | undefined {
  if (depth > MAX_DEPTH) return "the command is nested too deeply to check";
  const { segments, substitutions } = tokenize(command);
  for (const body of substitutions) {
    const why = reason(body, depth + 1);
    if (why !== undefined) return why;
  }
  for (const seg of segments) {
    const why = segmentReason(seg, depth);
    if (why !== undefined) return why;
  }
  return undefined;
}

/** Decides whether a Bash command may run. Pure: no I/O. */
export function check(command: string): Verdict {
  try {
    const why = reason(command, 0);
    return why === undefined ? { allow: true } : { allow: false, reason: why };
  } catch (e) {
    return { allow: false, reason: `could not analyse the command (${(e as Error).message})` };
  }
}

export interface HookResult {
  exitCode: 0 | 2;
  stderr: string;
}

/** The hook's decision for one stdin payload. Exit code 2 blocks the tool call. */
export function evaluateHookInput(input: string): HookResult {
  let call: unknown;
  try {
    call = JSON.parse(input);
  } catch {
    return { exitCode: 2, stderr: "Nightshift guard: blocked, the hook input is not valid JSON.\n" };
  }
  const obj = typeof call === "object" && call !== null ? (call as Record<string, unknown>) : undefined;
  if (obj === undefined) return { exitCode: 2, stderr: "Nightshift guard: blocked, the hook input is not an object.\n" };
  if (typeof obj["tool_name"] === "string" && obj["tool_name"] !== "Bash") return { exitCode: 0, stderr: "" };
  const toolInput = obj["tool_input"];
  const command = typeof toolInput === "object" && toolInput !== null ? (toolInput as Record<string, unknown>)["command"] : undefined;
  if (typeof command !== "string") {
    return { exitCode: 2, stderr: "Nightshift guard: blocked, the Bash call has no command to check.\n" };
  }
  const verdict = check(command);
  if (verdict.allow) return { exitCode: 0, stderr: "" };
  return {
    exitCode: 2,
    stderr:
      `Nightshift guard: blocked (${verdict.reason}). The repository's git hooks and its policy files must stay ` +
      `as they are. Fix what the hooks report instead of bypassing them.\n`,
  };
}

const MAX_INPUT_BYTES = 8 * 1024 * 1024;

function runAsHook(): void {
  const chunks: Buffer[] = [];
  let size = 0;
  process.stdin.on("data", (d: Buffer) => {
    size += d.length;
    if (size <= MAX_INPUT_BYTES) chunks.push(d);
  });
  process.stdin.on("end", () => {
    let result: HookResult;
    try {
      result =
        size > MAX_INPUT_BYTES
          ? { exitCode: 2, stderr: "Nightshift guard: blocked, the hook input is too large.\n" }
          : evaluateHookInput(Buffer.concat(chunks).toString("utf8"));
    } catch (e) {
      result = { exitCode: 2, stderr: `Nightshift guard: blocked, hook error: ${(e as Error).message}\n` };
    }
    process.stderr.write(result.stderr);
    process.exitCode = result.exitCode;
  });
  process.stdin.on("error", () => {
    process.stderr.write("Nightshift guard: blocked, could not read the hook input.\n");
    process.exitCode = 2;
  });
}

function isMain(): boolean {
  const entry = process.argv[1];
  if (entry === undefined) return false;
  try {
    return realpathSync(fileURLToPath(import.meta.url)) === realpathSync(resolvePath(entry));
  } catch {
    return false;
  }
}

if (isMain()) runAsHook();
