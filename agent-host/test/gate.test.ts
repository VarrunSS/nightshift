// What decides that a shift's work is good enough: the repo's pre-push hook, its check command when
// it has no such hook, and its commit hooks.
import { chmodSync, existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { afterAll, describe, expect, it } from "vitest";
import { cleanTempDirs, git, installPrePush, makeFixture, runShift } from "./helpers.js";

afterAll(cleanTempDirs);

const NEEDS_FIXED = "test -f fixed.txt || { echo 'check says: fixed.txt is missing'; exit 1; }";

describe("a repo with no pre-push hook", () => {
  it("has its check command run, and a failure goes back to the agent", async () => {
    const run = await runShift({
      input: { commands: { setup: "echo setup", check: NEEDS_FIXED } },
      env: { FAKE_MODE: "fix-on-feedback" },
    });
    expect(run.result.status).toBe("changes");
    expect(run.result.rehearsals).toEqual([
      { attempt: 1, ok: false },
      { attempt: 2, ok: true },
    ]);
    expect(run.invocations[1]!.stdin).toContain("check says: fixed.txt is missing");
    expect(run.invocations[1]!.stdin).toContain("check command");
  });

  it("fails when the check never passes", async () => {
    const run = await runShift({
      input: { commands: { setup: "echo setup", check: "exit 1" }, max_rehearsals: 1 },
      env: { FAKE_MODE: "edit" },
    });
    expect(run.result.status).toBe("failed");
    expect(run.result.reason).toBe("rehearsal failed");
    expect(run.result.rehearsals).toHaveLength(2);
  });

  it("runs the check with no credential variables", async () => {
    const fixture = makeFixture({
      auth: "subscription",
      commands: { setup: "echo setup", check: 'env | cut -d= -f1 > "$CHECK_ENV_DUMP"' },
    });
    const dump = join(fixture.inDir, "check-env.txt");
    await runShift({
      fixture,
      env: {
        FAKE_MODE: "edit",
        CLAUDE_CODE_OAUTH_TOKEN: "sk-ant-oat01-0123456789",
        MY_SERVICE_SECRET: "another-secret-value",
        CHECK_ENV_DUMP: dump,
      },
    });
    const names = readFileSync(dump, "utf8").split(/\r?\n/);
    expect(names).toContain("CHECK_ENV_DUMP");
    expect(names).not.toContain("CLAUDE_CODE_OAUTH_TOKEN");
    expect(names).not.toContain("MY_SERVICE_SECRET");
  });
});

describe("a repo with a pre-push hook", () => {
  it("is judged by the hook alone", async () => {
    const fixture = makeFixture({ commands: { setup: "echo setup", check: "touch ../check-ran; exit 1" } });
    installPrePush(fixture.workdir, "exit 0");
    const run = await runShift({ fixture, env: { FAKE_MODE: "edit" } });
    expect(run.result.status).toBe("changes");
    expect(existsSync(join(fixture.workdir, "..", "check-ran"))).toBe(false);
  });

  it("is recognised when the hook lives under core.hooksPath", async () => {
    const fixture = makeFixture({ commands: { setup: "git config core.hooksPath custom", check: "exit 1" } });
    mkdirSync(join(fixture.workdir, "custom"));
    writeFileSync(join(fixture.workdir, "custom", "pre-push"), "#!/bin/sh\nexit 0\n");
    chmodSync(join(fixture.workdir, "custom", "pre-push"), 0o755);
    const run = await runShift({ fixture, env: { FAKE_MODE: "edit" } });
    expect(run.result.status).toBe("changes");
  });
});

describe("a repo that uses husky 9", () => {
  // husky installs a stub for every hook under .husky/_; a stub does nothing unless .husky/<hook> exists.
  const huskyFixture = (): ReturnType<typeof makeFixture> => {
    const fixture = makeFixture({ commands: { setup: "git config core.hooksPath .husky/_", check: "echo 'check ran'; exit 1" }, max_rehearsals: 0 });
    const stubs = join(fixture.workdir, ".husky", "_");
    mkdirSync(stubs, { recursive: true });
    writeFileSync(join(stubs, "h"), '#!/bin/sh\ns="$(dirname "$(dirname "$0")")/$(basename "$0")"\n[ ! -f "$s" ] && exit 0\nsh -e "$s" "$@"\n');
    writeFileSync(join(stubs, "pre-push"), '#!/bin/sh\n. "$(dirname "$0")/h"\n');
    chmodSync(join(stubs, "h"), 0o755);
    chmodSync(join(stubs, "pre-push"), 0o755);
    return fixture;
  };

  it("has its check run when only husky's own pre-push stub is there", async () => {
    const run = await runShift({ fixture: huskyFixture(), env: { FAKE_MODE: "edit" } });
    expect(run.result.status).toBe("failed");
    expect(run.result.reason).toBe("rehearsal failed");
  });

  it("is judged by its pre-push hook when it has one", async () => {
    const fixture = huskyFixture();
    writeFileSync(join(fixture.workdir, ".husky", "pre-push"), "exit 0\n");
    const run = await runShift({ fixture, env: { FAKE_MODE: "edit" } });
    expect(run.result.status).toBe("changes");
  });
});

/** Accepts only messages like `fix: ...`, so the agent host's own commit of leftovers is refused. */
function installCommitMsg(workdir: string): void {
  const hooks = join(workdir, ".git", "hooks");
  mkdirSync(hooks, { recursive: true });
  const path = join(hooks, "commit-msg");
  writeFileSync(
    path,
    "#!/bin/sh\ngrep -qE '^(feat|fix): ' \"$1\" || { echo 'hook says: use a conventional message'; exit 1; }\n",
  );
  chmodSync(path, 0o755);
}

describe("a commit hook that refuses the leftover changes", () => {
  it("is reported to the agent, which commits them itself", async () => {
    const fixture = makeFixture();
    installCommitMsg(fixture.workdir);
    const run = await runShift({ fixture, env: { FAKE_MODE: "commit-on-feedback" } });
    expect(run.result.status).toBe("changes");
    expect(run.invocations).toHaveLength(2);
    expect(run.invocations[1]!.stdin).toContain("hook says: use a conventional message");
    expect(run.invocations[1]!.stdin).toContain("commit hooks");
    expect(git(fixture.workdir, "log", "-1", "--format=%s")).toBe("fix: commit what was left");
    expect(run.result.rehearsals).toEqual([{ attempt: 1, ok: true }]);
  });

  it("ends the shift after the allowed rounds, with the changes kept", async () => {
    const fixture = makeFixture({ max_rehearsals: 2 });
    installCommitMsg(fixture.workdir);
    const run = await runShift({ fixture, env: { FAKE_MODE: "leak" } });
    expect(run.result.status).toBe("failed");
    expect(run.result.reason).toMatch(/commit hook may have rejected it/);
    expect(run.invocations).toHaveLength(3);
    expect(run.out("changes.patch")).toContain("uncommitted.txt");
  });
});
