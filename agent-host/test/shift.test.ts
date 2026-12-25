import { spawnSync } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { afterAll, describe, expect, it } from "vitest";
import { cleanTempDirs, git, installPrePush, makeFixture, runShift } from "./helpers.js";

afterAll(cleanTempDirs);

const TOKEN = "sk-ant-oat01-0123456789abcdefSECRETVALUE";

describe("a shift that changes the repo", () => {
  it("produces a bundle that git accepts and that holds exactly one ref", async () => {
    const run = await runShift({ env: { FAKE_MODE: "edit" } });
    expect(run.code).toBe(0);
    expect(run.result.status).toBe("changes");
    expect(run.result.commits).toBe(1);
    expect(run.has("shift.bundle")).toBe(true);

    const bundle = join(run.fixture.outDir, "shift.bundle");
    // Verify against a clone of the base, the way a Gatekeeper would.
    const verifier = join(run.fixture.inDir, "verifier");
    git(run.fixture.inDir, "clone", "-q", "--no-local", run.fixture.workdir, verifier);
    git(verifier, "checkout", "-q", "--detach", run.fixture.baseSha);
    const verify = spawnSync("git", ["bundle", "verify", bundle], { cwd: verifier, encoding: "utf8" });
    expect(verify.status, verify.stderr).toBe(0);
    const heads = git(verifier, "bundle", "list-heads", bundle).split("\n").filter(Boolean);
    expect(heads).toHaveLength(1);
    expect(heads[0]).toContain("refs/heads/nightshift/local-test-1");
    expect(run.result.head_sha).toBe(heads[0]?.split(" ")[0]);
  });

  it("writes a patch, a transcript and the summary", async () => {
    const run = await runShift({ env: { FAKE_MODE: "edit" } });
    expect(run.out("changes.patch")).toContain("agent-change.txt");
    expect(run.out("changes.patch")).toContain("Subject: [PATCH] Add agent change");
    expect(run.out("transcript.jsonl")).toContain('"type":"result"');
    expect(run.result.summary).toBe("Edited agent-change.txt");
    expect(run.result.rehearsals).toEqual([{ attempt: 1, ok: true }]);
    expect(run.result.adapter).toBe("claude-code");
    expect(run.result.auth).toBe("host-login");
    expect(run.result.rate_limited).toBe(false);
  });

  it("commits what the agent left uncommitted and records the shift identity", async () => {
    const run = await runShift({ env: { FAKE_MODE: "leak" } });
    expect(run.result.status).toBe("changes");
    expect(git(run.fixture.workdir, "log", "-1", "--format=%s%n%an <%ae>")).toBe(
      "Apply remaining agent changes\nNightshift <nightshift@localhost>",
    );
  });

  it("works on a branch named after the shift, starting at the base commit", async () => {
    const run = await runShift({ env: { FAKE_MODE: "edit" } });
    expect(git(run.fixture.workdir, "rev-parse", "--abbrev-ref", "HEAD")).toBe("nightshift/local-test-1");
    expect(git(run.fixture.workdir, "rev-parse", "HEAD~1")).toBe(run.fixture.baseSha);
  });
});

describe("a shift that changes nothing", () => {
  it("ends as no_changes and writes no bundle", async () => {
    const run = await runShift({ env: { FAKE_MODE: "noop" } });
    expect(run.code).toBe(0);
    expect(run.result.status).toBe("no_changes");
    expect(run.result.commits).toBe(0);
    expect(run.has("shift.bundle")).toBe(false);
    expect(run.has("changes.patch")).toBe(false);
    expect(run.has("result.json")).toBe(true);
    expect(run.result.rehearsals).toEqual([]);
  });
});

describe("the rehearsal", () => {
  it("feeds a failing pre-push hook back to the agent and accepts the fix", async () => {
    const fixture = makeFixture();
    installPrePush(
      fixture.workdir,
      'git cat-file -e HEAD:fixed.txt 2>/dev/null || { echo "hook says: fixed.txt is missing"; exit 1; }',
    );
    const run = await runShift({ fixture, env: { FAKE_MODE: "fix-on-feedback" } });
    expect(run.result.status).toBe("changes");
    expect(run.result.rehearsals).toEqual([
      { attempt: 1, ok: false },
      { attempt: 2, ok: true },
    ]);
    expect(run.result.commits).toBe(2);
    expect(run.invocations).toHaveLength(2);
    const feedback = run.invocations[1]!;
    expect(feedback.argv).toContain("--resume");
    expect(feedback.argv).toContain("fake-session");
    expect(feedback.stdin).toContain("<check-output>");
    expect(feedback.stdin).toContain("hook says: fixed.txt is missing");
  });

  it("ends as failed after three rounds of feedback when the hook never passes", async () => {
    const fixture = makeFixture();
    installPrePush(fixture.workdir, 'echo "always failing"; exit 1');
    const run = await runShift({ fixture, env: { FAKE_MODE: "edit" } });
    expect(run.code).toBe(1);
    expect(run.result.status).toBe("failed");
    expect(run.result.reason).toBe("rehearsal failed");
    // One push, then three rounds of feedback, each followed by a push.
    expect(run.result.rehearsals).toHaveLength(4);
    expect(run.result.rehearsals.every((r) => !r.ok)).toBe(true);
    expect(run.invocations).toHaveLength(4);
    // The work is still exported for inspection; the status is what gates it.
    expect(run.has("shift.bundle")).toBe(true);
  });

  it("runs the hook with no credential variables and with git limited to local transports", async () => {
    const fixture = makeFixture({ auth: "subscription" });
    const dump = join(fixture.inDir, "hook-env.txt");
    installPrePush(fixture.workdir, 'env | cut -d= -f1 > "$HOOK_ENV_DUMP"\nexit 0');
    const run = await runShift({
      fixture,
      env: {
        FAKE_MODE: "edit",
        CLAUDE_CODE_OAUTH_TOKEN: TOKEN,
        MY_SERVICE_SECRET: "another-secret-value",
        GITHUB_TOKEN: "ghp_0123456789abcdef",
        SOME_API_KEY: "key-0123456789",
        DB_PASSWORD: "hunter2hunter2",
        HOOK_ENV_DUMP: dump,
      },
    });
    expect(run.result.status).toBe("changes");
    const names = readFileSync(dump, "utf8").split(/\r?\n/).filter(Boolean);
    for (const credential of ["CLAUDE_CODE_OAUTH_TOKEN", "MY_SERVICE_SECRET", "GITHUB_TOKEN", "SOME_API_KEY", "DB_PASSWORD"]) {
      expect(names, credential).not.toContain(credential);
    }
    expect(names).toContain("GIT_TERMINAL_PROMPT");
    expect(names).toContain("GIT_ALLOW_PROTOCOL");
    expect(names).toContain("HOOK_ENV_DUMP");
  });

  it("kills a hook that never finishes and treats it as a failure", async () => {
    const fixture = makeFixture({ max_rehearsals: 0 });
    installPrePush(fixture.workdir, "sleep 60");
    const started = Date.now();
    const run = await runShift({ fixture, env: { FAKE_MODE: "edit", NIGHTSHIFT_REHEARSAL_TIMEOUT_MS: "1500" } });
    expect(Date.now() - started).toBeLessThan(30_000);
    expect(run.result.status).toBe("failed");
    expect(run.result.reason).toBe("rehearsal failed");
    expect(run.result.rehearsals).toEqual([{ attempt: 1, ok: false }]);
  });
});

describe("the agent process", () => {
  it("is started with the repo's settings ignored, MCP config ignored and the guard installed", async () => {
    const run = await runShift({ env: { FAKE_MODE: "noop" } });
    const { argv, settings, stdin, cwd } = run.invocations[0]!;
    expect(argv).toEqual(expect.arrayContaining(["-p", "--verbose", "--strict-mcp-config"]));
    expect(argv[argv.indexOf("--setting-sources") + 1]).toBe("user");
    expect(argv[argv.indexOf("--output-format") + 1]).toBe("stream-json");
    expect(argv[argv.indexOf("--permission-mode") + 1]).toBe("bypassPermissions");
    expect(argv).toContain("--settings");
    expect(argv).not.toContain("--resume");
    expect(stdin).toContain("<issue-title>\nFix the thing\n</issue-title>");
    expect(cwd.replace(/\\/g, "/").toLowerCase()).toBe(run.fixture.workdir.replace(/\\/g, "/").toLowerCase());
    expect(settings?.permissions.deny).toContain("Bash(git commit --no-ve*)");
    expect(JSON.stringify(settings?.hooks)).toContain("/opt/nightshift/dist/guard/guard-hook.js");
  });

  it("runs the model it is told to, and the result records the one the agent reported", async () => {
    const run = await runShift({ env: { FAKE_MODE: "noop", NIGHTSHIFT_MODEL: "claude-sonnet-5-5" } });
    const { argv } = run.invocations[0]!;
    expect(argv[argv.indexOf("--model") + 1]).toBe("claude-sonnet-5-5");
    expect(run.result.model).toBe("claude-sonnet-5-5");
  });

  it("leaves the model to the agent when none is set, and still records it", async () => {
    const run = await runShift({ env: { FAKE_MODE: "noop", NIGHTSHIFT_MODEL: "" } });
    expect(run.invocations[0]!.argv).not.toContain("--model");
    expect(run.result.model).toBe("fake-default");
  });

  it("refuses to start with a model that would read as another option", async () => {
    const fixture = makeFixture();
    await expect(runShift({ fixture, env: { FAKE_MODE: "noop", NIGHTSHIFT_MODEL: "--resume" } })).rejects.toThrow(/result\.json/);
    expect(existsSync(join(fixture.inDir, "record.jsonl"))).toBe(false);
  });

  it("does not see the input or output locations", async () => {
    const run = await runShift({ env: { FAKE_MODE: "noop" } });
    const names = run.invocations[0]!.envNames;
    expect(names).not.toContain("NIGHTSHIFT_INPUT");
    expect(names).not.toContain("NIGHTSHIFT_OUTPUT");
  });
});

describe("failures", () => {
  it("writes result.json even when the agent crashes", async () => {
    const run = await runShift({ env: { FAKE_MODE: "error" } });
    expect(run.code).toBe(1);
    expect(run.result.status).toBe("failed");
    expect(run.result.reason).toMatch(/without a result/);
    expect(run.result.reason).toMatch(/fake agent crashed/);
    expect(run.has("shift.bundle")).toBe(false);
  });

  it("fails when the agent reports an error", async () => {
    const run = await runShift({ env: { FAKE_MODE: "iserror" } });
    expect(run.result.status).toBe("failed");
    expect(run.result.reason).toMatch(/reported an error/);
    expect(run.result.rate_limited).toBe(false);
  });

  it("records a rate limit and its reset time", async () => {
    const run = await runShift({ env: { FAKE_MODE: "ratelimit" } });
    expect(run.result.status).toBe("failed");
    expect(run.result.rate_limited).toBe(true);
    expect(run.result.rate_limit_resets_at).toBe("2030-01-01T00:00:00.000Z");
  });

  it("fails clearly when the claude binary cannot be found", async () => {
    const run = await runShift({ env: { NIGHTSHIFT_CLAUDE_BIN: "definitely-not-a-real-binary-name" } });
    expect(run.result.status).toBe("failed");
    expect(run.result.reason).toMatch(/claude binary was not found/);
  });

  it("fails when the setup command fails", async () => {
    const run = await runShift({ input: { commands: { setup: "exit 3", check: "true" } }, env: { FAKE_MODE: "edit" } });
    expect(run.result.status).toBe("failed");
    expect(run.result.reason).toMatch(/setup command failed \(exit 3\)/);
    expect(run.invocations).toHaveLength(0);
  });

  it("exits 2 and still writes result.json when input.json is invalid", async () => {
    const fixture = makeFixture();
    const { writeFileSync } = await import("node:fs");
    writeFileSync(fixture.inputPath, JSON.stringify({ shift_id: "bad-input", extra: 1 }));
    const run = await runShift({ fixture, env: { FAKE_MODE: "edit" } });
    expect(run.code).toBe(2);
    expect(run.result.status).toBe("failed");
    expect(run.result.shift_id).toBe("bad-input");
    expect(run.result.reason).toMatch(/invalid input.json/);
    expect(run.invocations).toHaveLength(0);
  });

  it("exits 2 without writing anything when the environment is incomplete", async () => {
    const { main } = await import("../src/main.js");
    expect(await main({ NIGHTSHIFT_MODE: "host" })).toBe(2);
  });
});

describe("the fail-closed credential check", () => {
  it("refuses ANTHROPIC_API_KEY in host-login mode before the agent runs", async () => {
    const run = await runShift({ env: { FAKE_MODE: "edit", ANTHROPIC_API_KEY: "sk-ant-api03-0123456789abcdef" } });
    expect(run.code).toBe(1);
    expect(run.result.status).toBe("failed");
    expect(run.result.reason).toContain("ANTHROPIC_API_KEY");
    expect(run.result.reason).not.toContain("sk-ant-api03");
    expect(run.invocations).toHaveLength(0);
    // Nothing was touched: the branch was never created.
    expect(git(run.fixture.workdir, "rev-parse", "--abbrev-ref", "HEAD")).toBe("main");
  });

  it("refuses ANTHROPIC_BASE_URL in every mode", async () => {
    for (const auth of ["host-login", "subscription", "api-key"] as const) {
      const run = await runShift({
        input: { auth },
        env: {
          FAKE_MODE: "edit",
          ANTHROPIC_BASE_URL: "https://example.invalid",
          CLAUDE_CODE_OAUTH_TOKEN: TOKEN,
          ANTHROPIC_API_KEY: auth === "api-key" ? "sk-ant-api03-0123456789abcdef" : "",
        },
      });
      expect(run.result.status, auth).toBe("failed");
      expect(run.result.reason, auth).toContain("ANTHROPIC_BASE_URL");
      expect(run.invocations, auth).toHaveLength(0);
    }
  });

  it("requires the subscription token in subscription mode", async () => {
    const run = await runShift({ input: { auth: "subscription" }, env: { FAKE_MODE: "edit" } });
    expect(run.result.reason).toMatch(/requires CLAUDE_CODE_OAUTH_TOKEN/);
    expect(run.invocations).toHaveLength(0);
  });

  it("refuses the subscription token in api-key mode", async () => {
    const run = await runShift({
      input: { auth: "api-key" },
      env: { FAKE_MODE: "edit", ANTHROPIC_API_KEY: "sk-ant-api03-0123456789abcdef", CLAUDE_CODE_OAUTH_TOKEN: TOKEN },
    });
    expect(run.result.reason).toMatch(/CLAUDE_CODE_OAUTH_TOKEN is set/);
  });

  it("refuses an unknown adapter", async () => {
    const run = await runShift({ input: { adapter: "no-such-adapter" }, env: { FAKE_MODE: "edit" } });
    expect(run.result.reason).toMatch(/unknown adapter/);
  });
});

describe("scrubbing", () => {
  it("redacts credential values from the transcript, the summary and the result", async () => {
    const run = await runShift({
      input: { auth: "subscription" },
      env: { FAKE_MODE: "edit", CLAUDE_CODE_OAUTH_TOKEN: TOKEN, FAKE_PRINT_ENV: "CLAUDE_CODE_OAUTH_TOKEN" },
    });
    const transcript = run.out("transcript.jsonl");
    expect(transcript).not.toContain(TOKEN);
    expect(transcript).toContain("[redacted:CLAUDE_CODE_OAUTH_TOKEN]");
    expect(run.out("result.json")).not.toContain(TOKEN);
  });

  it("redacts a credential from hook output sent back to the agent", async () => {
    const fixture = makeFixture({ auth: "subscription" });
    // A hook that echoes a secret it should not have: it is not in the hook's environment, so the
    // secret has to be one the hook can read from a file in the repo.
    installPrePush(fixture.workdir, `echo "leaked ${TOKEN}"; exit 1`);
    const run = await runShift({ fixture, env: { FAKE_MODE: "edit", CLAUDE_CODE_OAUTH_TOKEN: TOKEN } });
    for (const invocation of run.invocations.slice(1)) {
      expect(invocation.stdin).not.toContain(TOKEN);
      expect(invocation.stdin).toContain("[redacted:CLAUDE_CODE_OAUTH_TOKEN]");
    }
    expect(existsSync(join(fixture.outDir, "result.json"))).toBe(true);
    expect(run.out("transcript.jsonl")).not.toContain(TOKEN);
  });
});
