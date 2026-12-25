import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterAll, describe, expect, it } from "vitest";
import { ClaudeCodeAdapter, CLAUDE_CODE_CREDENTIALS, parseArgsPrefix, resetTimeFromText } from "../src/adapters/claude-code.js";
import { credentialProblems, policyNames } from "../src/credentials.js";
import { renderSessionSettings, renderSessionSettingsJson } from "../src/guard/settings.js";
import { killTree, runProcess } from "../src/git.js";
import { launcherFor, resolveExecutable } from "../src/resolve.js";
import { collectSecrets, isCredentialName, makeScrubber, withoutCredentials } from "../src/scrub.js";
import { LineSplitter, TranscriptWriter } from "../src/transcript.js";
import { cleanTempDirs, tempDir } from "./helpers.js";

afterAll(cleanTempDirs);

describe("session settings", () => {
  const settings = renderSessionSettings("D:\\nightshift\\agent-host\\dist\\guard\\guard-hook.js");

  it("denies the hook-skipping git commands and edits to the policy files", () => {
    expect(settings.permissions.deny).toEqual(
      expect.arrayContaining([
        "Bash(git commit --no-ve*)",
        "Bash(git commit * --no-ve*)",
        "Bash(git commit -n*)",
        "Bash(git push --no-ve*)",
        "Edit(**/.claude/settings*.json)",
        "Edit(**/.mcp.json)",
        "Edit(**/.git/hooks/**)",
        "Edit(**/.nightshift.yml)",
      ]),
    );
  });

  it("runs the guard hook for Bash with a quoted absolute path", () => {
    const entry = settings.hooks.PreToolUse[0]!;
    expect(entry.matcher).toBe("Bash");
    expect(entry.hooks[0]).toEqual({ type: "command", command: 'node "D:/nightshift/agent-host/dist/guard/guard-hook.js"' });
  });

  it("renders valid JSON", () => {
    expect(JSON.parse(renderSessionSettingsJson("/a b/guard.js")).hooks.PreToolUse[0].hooks[0].command).toBe('node "/a b/guard.js"');
  });
});

describe("the credential policy", () => {
  const problems = (mode: string, env: Record<string, string>): string[] =>
    credentialProblems("claude-code", CLAUDE_CODE_CREDENTIALS, mode, env);

  it.each([
    "ANTHROPIC_BASE_URL",
    "ANTHROPIC_AUTH_TOKEN",
    "CLAUDE_CODE_USE_BEDROCK",
    "CLAUDE_CODE_USE_VERTEX",
    "CLAUDE_CODE_USE_FOUNDRY",
    "ANTHROPIC_BEDROCK_BASE_URL",
    "ANTHROPIC_VERTEX_BASE_URL",
  ])("refuses %s in every mode", (name) => {
    const env = { [name]: "x", CLAUDE_CODE_OAUTH_TOKEN: "t", ANTHROPIC_API_KEY: "k" };
    for (const mode of ["host-login", "subscription", "api-key"]) {
      expect(problems(mode, env).join(" ")).toContain(name);
    }
  });

  it("ignores empty values", () => {
    expect(problems("host-login", { ANTHROPIC_BASE_URL: "" })).toEqual([]);
  });

  it("accepts the clean configuration of each mode", () => {
    expect(problems("host-login", {})).toEqual([]);
    expect(problems("subscription", { CLAUDE_CODE_OAUTH_TOKEN: "t" })).toEqual([]);
    expect(problems("api-key", { ANTHROPIC_API_KEY: "k" })).toEqual([]);
  });

  it("never puts a value in a message", () => {
    const secret = "super-secret-value-123";
    const text = problems("host-login", { ANTHROPIC_API_KEY: secret, ANTHROPIC_BASE_URL: secret }).join(" ");
    expect(text).not.toContain(secret);
  });

  it("lists the slots the adapter declares", () => {
    expect(policyNames(CLAUDE_CODE_CREDENTIALS)).toEqual(
      expect.arrayContaining(["ANTHROPIC_API_KEY", "CLAUDE_CODE_OAUTH_TOKEN", "ANTHROPIC_BASE_URL"]),
    );
  });
});

describe("scrubbing", () => {
  it("treats names that look like credentials as credentials", () => {
    for (const name of ["GITHUB_TOKEN", "my_secret", "AWS_SECRET_ACCESS_KEY", "DB_PASSWORD", "API_KEY"]) {
      expect(isCredentialName(name), name).toBe(true);
    }
    expect(isCredentialName("PATH")).toBe(false);
    expect(isCredentialName("HOME")).toBe(false);
    expect(isCredentialName("CUSTOM", ["custom"])).toBe(true);
  });

  it("strips credentials and the adapter's slots from an environment", () => {
    const out = withoutCredentials({ PATH: "/bin", GITHUB_TOKEN: "x", ANTHROPIC_BASE_URL: "y", HOME: "/h" }, ["ANTHROPIC_BASE_URL"]);
    expect(Object.keys(out).sort()).toEqual(["HOME", "PATH"]);
  });

  it("redacts values of eight or more characters, longest first, and the JSON-escaped form", () => {
    const secrets = collectSecrets({ A_TOKEN: "abcdefgh", B_TOKEN: "abcdefghijkl", SHORT_TOKEN: "abc", Q_SECRET: 'x"y\\zzzzzz', PATH: "zyxwvutsrqponm" });
    const scrub = makeScrubber(secrets);
    expect(scrub("v=abcdefghijkl and abcdefgh and abc")).toBe("v=[redacted:B_TOKEN] and [redacted:A_TOKEN] and abc");
    expect(scrub(JSON.stringify('x"y\\zzzzzz'))).toBe('"[redacted:Q_SECRET]"');
    expect(scrub("zyxwvutsrqponm")).toBe("zyxwvutsrqponm");
  });
});

describe("the transcript", () => {
  it("splits lines across chunks and multi-byte characters", () => {
    const lines: string[] = [];
    const splitter = new LineSplitter((l) => lines.push(l), () => undefined);
    const bytes = Buffer.from('{"a":"héllo"}\n{"b":2}\r\n{"c":3}', "utf8");
    splitter.push(bytes.subarray(0, 9));
    splitter.push(bytes.subarray(9, 12));
    splitter.push(bytes.subarray(12));
    splitter.end();
    expect(lines).toEqual(['{"a":"héllo"}', '{"b":2}', '{"c":3}']);
  });

  it("drops a line that is too long and carries on", () => {
    const lines: string[] = [];
    const dropped: number[] = [];
    const splitter = new LineSplitter((l) => lines.push(l), (n) => dropped.push(n), 10);
    splitter.push(Buffer.from(`ok\n${"x".repeat(25)}\nnext\n`));
    splitter.end();
    expect(lines).toEqual(["ok", "next"]);
    expect(dropped).toEqual([25]);
  });

  it("scrubs lines and stops at the size cap with a marker", () => {
    const dir = mkdtempSync(join(tmpdir(), "nightshift-transcript-"));
    try {
      const path = join(dir, "t.jsonl");
      const writer = new TranscriptWriter(path, (t) => t.replace("SECRETSECRET", "[x]"), 80);
      writer.line('{"n":1,"v":"SECRETSECRET"}');
      writer.line('{"n":2}');
      writer.line(`{"n":3,"pad":"${"p".repeat(100)}"}`);
      writer.line('{"n":4}');
      writer.close();
      const lines = readFileSync(path, "utf8").trim().split("\n");
      expect(lines[0]).toBe('{"n":1,"v":"[x]"}');
      expect(lines.at(-1)).toContain("transcript_truncated");
      expect(lines.join("\n")).not.toContain('"n":4');
      expect(writer.truncated).toBe(true);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });
});

describe("the claude adapter", () => {
  it("builds the documented command line", () => {
    const adapter = new ClaudeCodeAdapter({ scratchDir: tempDir(), guardHookPath: "/g.js", env: {} });
    const args = adapter.buildArgs();
    expect(args.slice(0, 6)).toEqual(["-p", "--output-format", "stream-json", "--verbose", "--setting-sources", "user"]);
    expect(args).toContain("--strict-mcp-config");
    expect(args).toContain("bypassPermissions");
    expect(adapter.buildArgs("abc")).toEqual([...args, "--resume", "abc"]);
  });

  it("names the model on every call when one is set", () => {
    const adapter = new ClaudeCodeAdapter({ scratchDir: tempDir(), guardHookPath: "/g.js", env: {}, model: "claude-sonnet-5-5" });
    for (const args of [adapter.buildArgs(), adapter.buildArgs("abc")]) {
      expect(args[args.indexOf("--model") + 1]).toBe("claude-sonnet-5-5");
    }
  });

  it("parses the test seam for extra leading arguments", () => {
    expect(parseArgsPrefix(undefined)).toEqual([]);
    expect(parseArgsPrefix("/a/script.mjs")).toEqual(["/a/script.mjs"]);
    expect(parseArgsPrefix('["--x","/a b/c.mjs"]')).toEqual(["--x", "/a b/c.mjs"]);
    expect(() => parseArgsPrefix("[1]")).toThrow();
  });

  it("reads a reset time out of a usage limit message", () => {
    expect(resetTimeFromText("Claude AI usage limit reached|1893456000")).toBe("2030-01-01T00:00:00.000Z");
    expect(resetTimeFromText("rate limited")).toBeUndefined();
  });
});

describe("finding executables", () => {
  const touch = (dir: string, name: string, text = ""): string => {
    const path = join(dir, name);
    writeFileSync(path, text);
    return path;
  };

  it("prefers claude.exe to a claude.cmd shim anywhere on the Windows PATH", () => {
    const first = tempDir();
    const second = tempDir();
    touch(first, "claude.cmd");
    const exe = touch(second, "claude.exe");
    expect(resolveExecutable("claude", { Path: `${first};${second}` }, "win32")).toBe(exe);
  });

  it("falls back to a .cmd shim and reads the program it starts", () => {
    const dir = tempDir();
    const cli = touch(dir, "cli.js", "");
    const shim = touch(dir, "claude.cmd", `@ECHO off\r\n"%_prog%"  "%dp0%\\cli.js" %*\r\n`);
    expect(resolveExecutable("claude", { PATH: dir }, "win32")).toBe(shim);
    const launcher = launcherFor(shim, { PATH: dir }, "win32");
    expect(launcher.prefixArgs).toEqual([cli]);
  });

  it("refuses a .cmd shim it cannot read", () => {
    const dir = tempDir();
    const shim = touch(dir, "claude.cmd", "@echo off\r\nsomething else\r\n");
    expect(() => launcherFor(shim, { PATH: dir }, "win32")).toThrow(/NIGHTSHIFT_CLAUDE_BIN/);
  });

  it("returns undefined for a name that is not there", () => {
    expect(resolveExecutable("nope-nope", { PATH: tempDir() })).toBeUndefined();
  });

  it("accepts a path with an extension as it is", () => {
    expect(resolveExecutable(process.execPath, {})).toBe(process.execPath);
  });
});

describe("killing a process tree", () => {
  const alive = (pid: number): boolean => {
    try {
      process.kill(pid, 0);
      return true;
    } catch {
      return false;
    }
  };

  it("kills a child and its grandchild when the timeout passes", async () => {
    const dir = tempDir();
    const pidFile = join(dir, "grandchild.pid");
    const script = [
      "const { spawn } = require('node:child_process');",
      "const fs = require('node:fs');",
      "const g = spawn(process.execPath, ['-e', 'setInterval(() => {}, 1000)'], { stdio: 'ignore' });",
      `fs.writeFileSync(${JSON.stringify(pidFile)}, String(g.pid));`,
      "setInterval(() => {}, 1000);",
    ].join("\n");
    const started = Date.now();
    const result = await runProcess(process.execPath, ["-e", script], { timeoutMs: 1500, closeGraceMs: 500 });
    expect(result.timedOut).toBe(true);
    expect(Date.now() - started).toBeLessThan(15_000);
    const grandchild = Number(readFileSync(pidFile, "utf8"));
    expect(grandchild).toBeGreaterThan(0);
    for (let i = 0; i < 20 && alive(grandchild); i++) await new Promise((r) => setTimeout(r, 200));
    expect(alive(grandchild)).toBe(false);
  });

  it("returns the output of a process that finishes in time", async () => {
    const r = await runProcess(process.execPath, ["-e", "console.log('out'); console.error('err'); process.exit(4)"], { timeoutMs: 20_000 });
    expect(r).toMatchObject({ exitCode: 4, timedOut: false });
    expect(r.stdout.trim()).toBe("out");
    expect(r.stderr.trim()).toBe("err");
  });

  it("keeps only the tail of a long output", async () => {
    const r = await runProcess(process.execPath, ["-e", "process.stdout.write('a'.repeat(5000) + 'END')"], { captureLimit: 100 });
    expect(r.stdout.length).toBeLessThanOrEqual(100);
    expect(r.stdout.endsWith("END")).toBe(true);
  });

  it("does nothing when asked to kill a process that is gone", () => {
    expect(() => killTree(2_000_000_000)).not.toThrow();
  });
});

describe("ignored hooks", () => {
  it("treats git's ignored-hook hint as a failed rehearsal", async () => {
    const { hookWasIgnored } = await import("../src/rehearsal.js");
    expect(
      hookWasIgnored(
        "hint: The '.git/hooks/pre-push' hook was ignored because it's not set as executable.\nhint: You can disable this warning",
      ),
    ).toBe(true);
    expect(hookWasIgnored("check: ok")).toBe(false);
  });
});
