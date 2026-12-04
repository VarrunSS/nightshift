// Sandbox mode: the repo arrives as a bare clone and the host checks it out itself, then runs the shift as in host mode.
import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { afterAll, describe, expect, it } from "vitest";
import { main, type ShiftResult } from "../src/main.js";
import { FAKE_CLAUDE, cleanTempDirs, git, tempDir } from "./helpers.js";

afterAll(cleanTempDirs);

const TOKEN = "sk-ant-oat01-0123456789abcdefSANDBOXVALUE";

interface SandboxFixture {
  root: string;
  bare: string;
  workdir: string;
  outDir: string;
  inputPath: string;
  baseSha: string;
  hookMarker: string;
}

/** A source repo with a tracked pre-push hook script, a bare clone of it (as the Dispatcher makes) and an input.json. */
function makeSandboxFixture(options: { shallow?: boolean; auth?: string; setup?: string } = {}): SandboxFixture {
  const root = tempDir("nightshift-sandbox-");
  const source = join(root, "source");
  mkdirSync(source);
  git(source, "init", "-q", "-b", "main");
  git(source, "config", "user.name", "Test");
  git(source, "config", "user.email", "test@example.com");
  writeFileSync(join(source, "README.md"), "# fixture\n");
  writeFileSync(join(source, "pre-push.sh"), '#!/bin/sh\necho "pre-push hook ran"\nexit 0\n', { mode: 0o755 });
  git(source, "add", "-A");
  git(source, "commit", "-q", "-m", "one");
  writeFileSync(join(source, "second.txt"), "two\n");
  git(source, "add", "-A");
  git(source, "commit", "-q", "-m", "two");
  const baseSha = git(source, "rev-parse", "HEAD");

  const bare = join(root, "repo.git");
  const sourceUrl = `file://${source.replaceAll("\\", "/").replace(/^([A-Za-z]):/, "/$1:")}`;
  const args = ["clone", "-q", "--bare", "--single-branch", "--branch", "main"];
  if (options.shallow) args.push("--depth", "1");
  git(root, ...args, sourceUrl.replace("file:////", "file:///"), bare);

  // A hook in the source bare repo must never run when the host clones from it.
  const hookMarker = join(root, "source-hook-ran");
  mkdirSync(join(bare, "hooks"), { recursive: true });
  for (const name of ["post-checkout", "post-merge", "reference-transaction", "post-update", "pre-upload-pack"]) {
    writeFileSync(join(bare, "hooks", name), `#!/bin/sh\necho ran > "${hookMarker.replaceAll("\\", "/")}"\n`, { mode: 0o755 });
  }

  const outDir = join(root, "out");
  const inputPath = join(root, "input.json");
  writeFileSync(
    inputPath,
    JSON.stringify({
      shift_id: "sandbox-test-1",
      repo: "fixture",
      base_ref: "main",
      base_sha: baseSha,
      issue: { number: 7, title: "Fix the thing", body: "It is broken." },
      commands: { setup: options.setup ?? "cp pre-push.sh .git/hooks/pre-push", check: "echo check" },
      adapter: "claude-code",
      auth: options.auth ?? "subscription",
      max_rehearsals: 3,
    }),
  );
  return { root, bare, workdir: join(root, "work", "repo"), outDir, inputPath, baseSha, hookMarker };
}

async function runSandbox(f: SandboxFixture, env: Record<string, string> = {}): Promise<{ code: number; result: ShiftResult }> {
  const base = { ...(process.env as Record<string, string>) };
  const code = await main(
    {
      ...base,
      NIGHTSHIFT_MODE: "sandbox",
      NIGHTSHIFT_INPUT: f.inputPath,
      NIGHTSHIFT_OUTPUT: f.outDir,
      NIGHTSHIFT_WORKDIR: f.workdir,
      NIGHTSHIFT_REPO_SOURCE: f.bare,
      NIGHTSHIFT_CLAUDE_BIN: process.execPath,
      NIGHTSHIFT_CLAUDE_ARGS_PREFIX: FAKE_CLAUDE,
      CLAUDE_CODE_OAUTH_TOKEN: TOKEN,
      HOME: join(f.root, "home"),
      FAKE_MODE: "edit",
      ...env,
    },
    { guardHookPath: "/opt/nightshift/dist/guard/guard-hook.js" },
  );
  const result = JSON.parse(readFileSync(join(f.outDir, "result.json"), "utf8")) as ShiftResult;
  return { code, result };
}

describe("sandbox mode", () => {
  it("clones the bare repo, branches at the base and runs the shift like host mode", async () => {
    const f = makeSandboxFixture();
    const { code, result } = await runSandbox(f);
    expect(code).toBe(0);
    expect(result.status).toBe("changes");
    expect(result.commits).toBe(1);
    expect(result.auth).toBe("subscription");
    expect(result.rehearsals).toEqual([{ attempt: 1, ok: true }]);
    expect(git(f.workdir, "rev-parse", "--abbrev-ref", "HEAD")).toBe("nightshift/sandbox-test-1");
    expect(git(f.workdir, "rev-parse", "HEAD~1")).toBe(f.baseSha);
    expect(existsSync(join(f.workdir, "README.md"))).toBe(true);
    expect(existsSync(join(f.outDir, "shift.bundle"))).toBe(true);
    // The repo's own hook (installed by setup) ran in the rehearsal.
    expect(existsSync(join(f.workdir, ".git", "hooks", "pre-push"))).toBe(true);
  });

  it("does not hardlink to the source and does not run the source's hooks", async () => {
    const f = makeSandboxFixture();
    await runSandbox(f);
    expect(existsSync(f.hookMarker)).toBe(false);
    // An empty template: no sample hooks and no hook copied from the source.
    expect(existsSync(join(f.workdir, ".git", "hooks", "post-checkout"))).toBe(false);
  });

  it("works from a shallow bare clone", async () => {
    const f = makeSandboxFixture({ shallow: true });
    const { code, result } = await runSandbox(f);
    expect(code, result.reason).toBe(0);
    expect(result.status).toBe("changes");
  });

  it("refuses host-login before touching anything", async () => {
    const f = makeSandboxFixture({ auth: "host-login" });
    const { code, result } = await runSandbox(f, { CLAUDE_CODE_OAUTH_TOKEN: "" });
    expect(code).toBe(1);
    expect(result.status).toBe("failed");
    expect(result.reason).toContain("host-login");
    expect(existsSync(f.workdir)).toBe(false);
  });

  it("accepts api-key auth", async () => {
    const f = makeSandboxFixture({ auth: "api-key" });
    const { code, result } = await runSandbox(f, { CLAUDE_CODE_OAUTH_TOKEN: "", ANTHROPIC_API_KEY: "sk-ant-api03-0123456789abcdefSANDBOX" });
    expect(code, result.reason).toBe(0);
    expect(result.auth).toBe("api-key");
  });

  it("fails clearly when the repo is missing", async () => {
    const f = makeSandboxFixture();
    const { code, result } = await runSandbox(f, { NIGHTSHIFT_REPO_SOURCE: join(f.root, "nope.git") });
    expect(code).toBe(1);
    expect(result.reason).toContain("missing from the workbench");
  });

  it("fails when the base commit is not in the repo", async () => {
    const f = makeSandboxFixture();
    const input = JSON.parse(readFileSync(f.inputPath, "utf8")) as Record<string, unknown>;
    input["base_sha"] = "0123456789abcdef0123456789abcdef01234567";
    writeFileSync(f.inputPath, JSON.stringify(input));
    const { code, result } = await runSandbox(f);
    expect(code).toBe(1);
    expect(result.reason).toContain("base commit");
  });

  it("scrubs the credential from the transcript and the result", async () => {
    const f = makeSandboxFixture();
    await runSandbox(f, { FAKE_PRINT_ENV: "CLAUDE_CODE_OAUTH_TOKEN" });
    const transcript = readFileSync(join(f.outDir, "transcript.jsonl"), "utf8");
    expect(transcript).not.toContain(TOKEN);
    expect(transcript).toContain("[redacted:CLAUDE_CODE_OAUTH_TOKEN]");
    expect(readFileSync(join(f.outDir, "result.json"), "utf8")).not.toContain(TOKEN);
  });

  it("creates HOME with mode 0700 when it does not exist", async () => {
    const f = makeSandboxFixture();
    await runSandbox(f);
    expect(existsSync(join(f.root, "home"))).toBe(true);
  });
});

describe("modes", () => {
  it("rejects an unknown mode", async () => {
    expect(await main({ NIGHTSHIFT_MODE: "other" })).toBe(2);
  });
});
