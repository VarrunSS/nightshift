// The Claude Code adapter: runs the `claude` CLI once per call with a prompt on stdin, streams its
// stream-json output into the transcript, and reads the final `result` event.
//
// Flags, each checked against `claude --help` (CLI 2.1.x):
//   -p, --print                   non-interactive; the prompt is read from stdin when not an argument
//   --output-format stream-json   one JSON event per line (needs --verbose with -p)
//   --verbose
//   --setting-sources user        ignore the repo's project and local settings (they are untrusted)
//   --strict-mcp-config           use only MCP servers named by --mcp-config (none), ignoring repo config
//   --settings <file>             the session settings: the guard hook and deny rules
//   --permission-mode bypassPermissions
//   --model <name>                only when one is set; otherwise the CLI's own default applies
//   -r, --resume <session-id>     continue the earlier session for feedback rounds
import { mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import type { CredentialPolicy } from "../credentials.js";
import { renderSessionSettingsJson } from "../guard/settings.js";
import { launcherFor, resolveExecutable } from "../resolve.js";
import { runProcess } from "../git.js";
import type { Env } from "../scrub.js";
import { LineSplitter } from "../transcript.js";
import type { AgentAdapter, AgentOutcome, AgentRunRequest } from "./adapter.js";

export const CLAUDE_CODE_CREDENTIALS: CredentialPolicy = {
  forbiddenAlways: [
    "ANTHROPIC_BASE_URL",
    "ANTHROPIC_AUTH_TOKEN",
    "CLAUDE_CODE_USE_BEDROCK",
    "CLAUDE_CODE_USE_VERTEX",
    "CLAUDE_CODE_USE_FOUNDRY",
    "ANTHROPIC_BEDROCK_BASE_URL",
    "ANTHROPIC_VERTEX_BASE_URL",
  ],
  modes: {
    "host-login": { require: [], forbid: ["ANTHROPIC_API_KEY"] },
    subscription: { require: ["CLAUDE_CODE_OAUTH_TOKEN"], forbid: ["ANTHROPIC_API_KEY"] },
    "api-key": { require: ["ANTHROPIC_API_KEY"], forbid: ["CLAUDE_CODE_OAUTH_TOKEN"] },
  },
};

export interface ClaudeCodeOptions {
  /** Where the session settings file is written. Must be outside the agent's checkout. */
  scratchDir: string;
  /** The compiled guard hook, as an absolute path. */
  guardHookPath: string;
  /** The environment used to find the binary and read NIGHTSHIFT_CLAUDE_* overrides. */
  env: Env;
  /** The model, as a full name or an alias. Unset leaves the choice to the CLI. */
  model?: string | undefined;
  /** Kill the CLI after this long. Default one hour. */
  timeoutMs?: number;
}

/** Parses NIGHTSHIFT_CLAUDE_ARGS_PREFIX: a JSON array of strings, or one argument. */
export function parseArgsPrefix(value: string | undefined): string[] {
  if (value === undefined || value === "") return [];
  if (value.trimStart().startsWith("[")) {
    const parsed: unknown = JSON.parse(value);
    if (!Array.isArray(parsed) || !parsed.every((p) => typeof p === "string")) {
      throw new Error("NIGHTSHIFT_CLAUDE_ARGS_PREFIX must be a JSON array of strings or a single argument");
    }
    return parsed as string[];
  }
  return [value];
}

function secondsToIso(seconds: unknown): string | undefined {
  if (typeof seconds !== "number" || !Number.isFinite(seconds)) return undefined;
  const ms = seconds < 1e11 ? seconds * 1000 : seconds;
  const date = new Date(ms);
  return Number.isNaN(date.getTime()) ? undefined : date.toISOString();
}

const LIMIT_TEXT = /usage limit|rate.?limit|\b429\b|limit reached|too many requests/i;

/** The reset time in a "usage limit reached|<epoch seconds>" style message, as ISO 8601. */
export function resetTimeFromText(text: string): string | undefined {
  const epoch = /\|\s*(\d{10})\b/.exec(text);
  return epoch?.[1] === undefined ? undefined : secondsToIso(Number(epoch[1]));
}

export class ClaudeCodeAdapter implements AgentAdapter {
  readonly name = "claude-code";
  readonly credentials = CLAUDE_CODE_CREDENTIALS;
  private settingsPath: string | undefined;

  constructor(private readonly options: ClaudeCodeOptions) {}

  private ensureSettings(): string {
    if (this.settingsPath === undefined) {
      mkdirSync(this.options.scratchDir, { recursive: true });
      const path = join(this.options.scratchDir, "session-settings.json");
      writeFileSync(path, renderSessionSettingsJson(this.options.guardHookPath));
      this.settingsPath = path;
    }
    return this.settingsPath;
  }

  /** The program and leading arguments that start the CLI. */
  private launcher(): { command: string; prefixArgs: string[] } {
    const env = this.options.env;
    const bin = env["NIGHTSHIFT_CLAUDE_BIN"] ?? "claude";
    const resolved = resolveExecutable(bin, env);
    if (resolved === undefined) {
      throw new Error(`the claude binary was not found (looked for "${bin}"); install Claude Code or set NIGHTSHIFT_CLAUDE_BIN`);
    }
    const launcher = launcherFor(resolved, env);
    return { command: launcher.command, prefixArgs: [...launcher.prefixArgs, ...parseArgsPrefix(env["NIGHTSHIFT_CLAUDE_ARGS_PREFIX"])] };
  }

  /** The arguments after the program, exposed for tests. */
  buildArgs(resumeSessionId?: string): string[] {
    const args = [
      "-p",
      "--output-format", "stream-json",
      "--verbose",
      "--setting-sources", "user",
      "--strict-mcp-config",
      "--settings", this.ensureSettings(),
      "--permission-mode", "bypassPermissions",
    ];
    if (this.options.model !== undefined) args.push("--model", this.options.model);
    if (resumeSessionId !== undefined) args.push("--resume", resumeSessionId);
    return args;
  }

  async run(request: AgentRunRequest): Promise<AgentOutcome> {
    const { command, prefixArgs } = this.launcher();
    const args = [...prefixArgs, ...this.buildArgs(request.resumeSessionId)];

    let resultEvent: Record<string, unknown> | undefined;
    let rateLimited = false;
    let resetsAt: string | undefined;
    let sessionId: string | undefined;
    let model: string | undefined;

    const onLine = (line: string): void => {
      request.transcript.line(line);
      let event: unknown;
      try {
        event = JSON.parse(line);
      } catch {
        return;
      }
      if (typeof event !== "object" || event === null) return;
      const e = event as Record<string, unknown>;
      if (typeof e["session_id"] === "string") sessionId = e["session_id"];
      if (e["type"] === "system" && e["subtype"] === "init" && typeof e["model"] === "string") model = e["model"].slice(0, 100);
      if (e["type"] === "result") resultEvent = e;
      if (e["type"] === "rate_limit_event") {
        const info = e["rate_limit_info"];
        if (typeof info === "object" && info !== null) {
          const i = info as Record<string, unknown>;
          if (i["status"] === "rejected" || i["status"] === "blocked") {
            rateLimited = true;
            resetsAt = secondsToIso(i["resetsAt"]) ?? resetsAt;
          }
        }
      }
    };
    const splitter = new LineSplitter(onLine, (n) => request.transcript.overlong(n));

    const result = await runProcess(command, args, {
      cwd: request.workdir,
      env: request.env,
      input: request.prompt,
      timeoutMs: request.timeoutMs ?? this.options.timeoutMs ?? 60 * 60 * 1000,
      captureLimit: 16 * 1024,
      onStdout: (chunk) => splitter.push(chunk),
    });
    splitter.end();

    const text = typeof resultEvent?.["result"] === "string" ? (resultEvent["result"] as string) : undefined;
    const isError = resultEvent?.["is_error"] === true || (typeof resultEvent?.["subtype"] === "string" && resultEvent["subtype"] !== "success");
    if ((isError || resultEvent === undefined) && text !== undefined && LIMIT_TEXT.test(text)) {
      rateLimited = true;
      resetsAt = resetTimeFromText(text) ?? resetsAt;
    }

    const base = { summary: text, sessionId, model, rateLimited, rateLimitResetsAt: resetsAt };
    if (result.timedOut) return { ok: false, failure: "the agent timed out", ...base };
    if (resultEvent === undefined) {
      const stderr = result.stderr.trim().split(/\r?\n/).slice(-5).join(" | ").slice(0, 500);
      return {
        ok: false,
        failure: `the agent exited (code ${result.exitCode ?? "none"}) without a result${stderr ? `: ${stderr}` : ""}`,
        ...base,
      };
    }
    if (isError) return { ok: false, failure: rateLimited ? "the agent hit a usage limit" : "the agent reported an error", ...base };
    if (result.exitCode !== 0) return { ok: false, failure: `the agent exited with code ${result.exitCode ?? "none"}`, ...base };
    return { ok: true, ...base };
  }
}
