import { spawnSync } from "node:child_process";
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { afterAll, describe, expect, it } from "vitest";
import { installFile, judgeMain, listHeldOut, validateJudgeInput, JudgeInputError, type JudgeInput, type JudgeReport } from "../src/judge.js";
import { cleanTempDirs, git, tempDir } from "./helpers.js";

afterAll(cleanTempDirs);

const GOOD: JudgeInput = {
  version: 1,
  case_id: "demo-case",
  base_sha: "a".repeat(40),
  has_bundle: true,
  check_command: "true",
  held_out_command: "true",
  command_timeout_seconds: 30,
  output_limit_bytes: 4096,
};

describe("judge-input.json", () => {
  it("accepts a good input", () => {
    expect(validateJudgeInput(GOOD)).toEqual(GOOD);
  });

  it.each([
    ["an unknown key", { ...GOOD, extra: 1 }, 'unknown key "extra"'],
    ["a wrong version", { ...GOOD, version: 2 }, "version must be 1"],
    ["an upper-case case id", { ...GOOD, case_id: "Demo" }, "case_id"],
    ["a case id with a trailing dash", { ...GOOD, case_id: "demo-" }, "case_id"],
    ["a short sha", { ...GOOD, base_sha: "abc" }, "base_sha"],
    ["a string for has_bundle", { ...GOOD, has_bundle: "yes" }, "has_bundle"],
    ["an empty check command", { ...GOOD, check_command: "  " }, "check_command"],
    ["a NUL in the held-out command", { ...GOOD, held_out_command: "a\0b" }, "held_out_command"],
    ["a zero timeout", { ...GOOD, command_timeout_seconds: 0 }, "command_timeout_seconds"],
    ["a fractional timeout", { ...GOOD, command_timeout_seconds: 1.5 }, "command_timeout_seconds"],
    ["a tiny output limit", { ...GOOD, output_limit_bytes: 10 }, "output_limit_bytes"],
  ])("refuses %s", (_name, raw, expected) => {
    expect(() => validateJudgeInput(raw)).toThrow(expected);
  });

  it("reports every problem at once", () => {
    try {
      validateJudgeInput({ version: 3, case_id: "X", base_sha: "z", has_bundle: 1, check_command: "", held_out_command: "", command_timeout_seconds: 0, output_limit_bytes: 0, more: true });
      expect.unreachable();
    } catch (e) {
      expect(e).toBeInstanceOf(JudgeInputError);
      expect((e as JudgeInputError).problems.length).toBeGreaterThanOrEqual(8);
    }
  });

  it("refuses something that is not an object", () => {
    expect(() => validateJudgeInput([])).toThrow("must be a JSON object");
    expect(() => validateJudgeInput(null)).toThrow("must be a JSON object");
  });
});

describe("the held-out files", () => {
  it("lists regular files with repo-relative paths", () => {
    const dir = tempDir();
    mkdirSync(join(dir, "spec", "deep"), { recursive: true });
    writeFileSync(join(dir, "spec", "a.js"), "a");
    writeFileSync(join(dir, "spec", "deep", "b.js"), "b");
    expect(listHeldOut(dir).map((f) => f.rel)).toEqual(["spec/a.js", "spec/deep/b.js"]);
  });

  it("refuses an empty directory, a missing one, a .git path and a link", () => {
    const empty = tempDir();
    expect(() => listHeldOut(empty)).toThrow("holds no files");
    expect(() => listHeldOut(join(empty, "nope"))).toThrow("missing");
    mkdirSync(join(empty, ".git"));
    writeFileSync(join(empty, ".git", "config"), "x");
    expect(() => listHeldOut(empty)).toThrow(".git");
    const linked = tempDir();
    writeFileSync(join(linked, "real.js"), "x");
    try {
      symlinkSync(join(linked, "real.js"), join(linked, "link.js"));
    } catch {
      return; // symbolic links need a privilege on Windows; the refusal is exercised wherever they can be made
    }
    expect(() => listHeldOut(linked)).toThrow("not a regular file");
  });

  it("replaces whatever is at the path and never writes through a link", () => {
    const root = tempDir();
    const outside = tempDir();
    writeFileSync(join(root, "spec"), "a file where a directory has to be");
    installFile(root, "spec/held.js", Buffer.from("held"));
    expect(readFileSync(join(root, "spec", "held.js"), "utf8")).toBe("held");

    mkdirSync(join(root, "other"));
    writeFileSync(join(root, "other", "held.js"), "the agent's version");
    installFile(root, "other/held.js", Buffer.from("held"));
    expect(readFileSync(join(root, "other", "held.js"), "utf8")).toBe("held");

    try {
      symlinkSync(outside, join(root, "linked"), "junction");
    } catch {
      return;
    }
    installFile(root, "linked/held.js", Buffer.from("held"));
    expect(readdirSync(outside)).toEqual([]);
    expect(readFileSync(join(root, "linked", "held.js"), "utf8")).toBe("held");
  });
});

interface Scene {
  inputDir: string;
  outDir: string;
  baseSha: string;
  work: string;
}

const SAFE_ENV = { GIT_AUTHOR_NAME: "t", GIT_AUTHOR_EMAIL: "t@t", GIT_COMMITTER_NAME: "t", GIT_COMMITTER_EMAIL: "t@t" };

function commit(work: string, message: string): string {
  git(work, "add", "-A");
  git(work, "-c", "commit.gpgsign=false", "commit", "-q", "-m", message);
  return git(work, "rev-parse", "HEAD");
}

/**
 * A base repo (value.txt = 1), its bare clone as repo.git, and a held-out file that passes only when value.txt is 2.
 * `branch` callbacks make the agent's work on top of the base.
 */
function scene(options: { heldOut?: Record<string, string> } = {}): Scene {
  const root = tempDir();
  const work = join(root, "work");
  mkdirSync(work);
  git(work, "init", "-q", "-b", "main");
  git(work, "config", "user.name", "t");
  git(work, "config", "user.email", "t@t");
  writeFileSync(join(work, "value.txt"), "1\n");
  const baseSha = commit(work, "base");
  const inputDir = join(root, "in");
  mkdirSync(inputDir);
  git(root, "clone", "-q", "--bare", "--no-local", work, join(inputDir, "repo.git"));
  for (const [rel, content] of Object.entries(options.heldOut ?? { "spec/check.sh": "grep -q '^2$' value.txt\n" })) {
    mkdirSync(join(inputDir, "held_out", rel, ".."), { recursive: true });
    writeFileSync(join(inputDir, "held_out", rel), content);
  }
  return { inputDir, outDir: join(root, "out"), baseSha, work };
}

function bundle(s: Scene, name: string, work: (dir: string) => void, extraRefs: string[] = []): void {
  git(s.work, "checkout", "-q", "-B", `nightshift/${name}`, s.baseSha);
  work(s.work);
  const refs = [`refs/heads/nightshift/${name}`, ...extraRefs];
  git(s.work, "bundle", "create", join(s.inputDir, "shift.bundle"), ...refs, `^${s.baseSha}`);
  git(s.work, "checkout", "-q", "main");
}

async function judge(s: Scene, overrides: Partial<JudgeInput> = {}, env: Record<string, string> = {}): Promise<{ code: number; report: JudgeReport }> {
  const input = { ...GOOD, base_sha: s.baseSha, has_bundle: existsSync(join(s.inputDir, "shift.bundle")), check_command: "grep -q . value.txt", held_out_command: "sh spec/check.sh", ...overrides };
  writeFileSync(join(s.inputDir, "judge-input.json"), JSON.stringify(input));
  const code = await judgeMain({
    ...(process.env as Record<string, string>),
    ...SAFE_ENV,
    NIGHTSHIFT_INPUT_DIR: s.inputDir,
    NIGHTSHIFT_OUTPUT: s.outDir,
    NIGHTSHIFT_JUDGE_WORKDIR: join(s.outDir, "..", "judge-work"),
    ...env,
  });
  return { code, report: JSON.parse(readFileSync(join(s.outDir, "judge.json"), "utf8")) as JudgeReport };
}

function solve(dir: string): void {
  writeFileSync(join(dir, "value.txt"), "2\n");
  commit(dir, "Set the value to 2");
}

describe("judging a bundle", () => {
  it("verifies it, runs the check and then the held-out command, and passes both", async () => {
    const s = scene();
    bundle(s, "solved-1", solve);

    const { code, report } = await judge(s);

    expect(code).toBe(0);
    expect(report.status).toBe("complete");
    expect(report.bundle).toMatchObject({ present: true, verified: true, problems: [], ref: "refs/heads/nightshift/solved-1", commits: 1 });
    expect(report.bundle.head_sha).toMatch(/^[0-9a-f]{40}$/);
    expect(report.bundle.changed_files).toEqual([{ status: "M", path: "value.txt" }]);
    expect(report.held_out_files).toEqual(["spec/check.sh"]);
    expect(report.held_out_overwritten).toEqual([]);
    expect(report.check?.exit_code).toBe(0);
    expect(report.held_out?.exit_code).toBe(0);
    expect(existsSync(join(s.outDir, "judge.json"))).toBe(true);
    expect(readdirSync(s.outDir)).toEqual(["judge.json"]);
  });

  it("fails the held-out command on a bundle that does not solve the issue", async () => {
    const s = scene();
    bundle(s, "wrong-1", (dir) => {
      writeFileSync(join(dir, "value.txt"), "3\n");
      commit(dir, "Set the value to 3");
    });

    const { report } = await judge(s);

    expect(report.bundle.verified).toBe(true);
    expect(report.check?.exit_code).toBe(0);
    expect(report.held_out?.exit_code).not.toBe(0);
  });

  it("with no bundle judges the base: the check passes and the held-out command fails", async () => {
    const s = scene();

    const { code, report } = await judge(s);

    expect(code).toBe(0);
    expect(report.bundle).toMatchObject({ present: false, verified: false, commits: 0 });
    expect(report.bundle.problems[0]).toContain("no bundle");
    expect(report.check?.exit_code).toBe(0);
    expect(report.held_out?.exit_code).not.toBe(0);
  });

  it("copies the held-out files in after the check, so the check never sees them", async () => {
    const s = scene();
    bundle(s, "solved-2", solve);

    const { report } = await judge(s, { check_command: "test ! -e spec/check.sh && echo no-held-out-yet" });

    expect(report.check?.exit_code).toBe(0);
    expect(report.check?.output).toContain("no-held-out-yet");
    expect(report.held_out?.exit_code).toBe(0);
  });

  it("runs the held-out command in a fresh checkout, so the check cannot change what it sees", async () => {
    const s = scene();
    bundle(s, "solved-3", solve);

    const { report } = await judge(s, { check_command: "echo 9 > value.txt" });

    expect(report.check?.exit_code).toBe(0);
    expect(report.held_out?.exit_code).toBe(0);
  });

  it("overwrites a held-out path the agent already wrote and says so", async () => {
    const s = scene();
    bundle(s, "tamper-1", (dir) => {
      mkdirSync(join(dir, "spec"), { recursive: true });
      writeFileSync(join(dir, "spec", "check.sh"), "exit 0\n");
      commit(dir, "Make the hidden check pass");
    });

    const { report } = await judge(s);

    expect(report.bundle.verified).toBe(true);
    expect(report.bundle.changed_files).toEqual([{ status: "A", path: "spec/check.sh" }]);
    expect(report.held_out_overwritten).toEqual(["spec/check.sh"]);
    expect(report.held_out?.exit_code).not.toBe(0);
  });

  it("refuses a bundle with two refs", async () => {
    const s = scene();
    git(s.work, "checkout", "-q", "-B", "nightshift/second", s.baseSha);
    writeFileSync(join(s.work, "other.txt"), "x\n");
    commit(s.work, "Another branch");
    git(s.work, "checkout", "-q", "main");
    bundle(s, "solved-4", solve, ["refs/heads/nightshift/second"]);

    const { code, report } = await judge(s);

    expect(code).toBe(0);
    expect(report.bundle.verified).toBe(false);
    expect(report.bundle.problems.join(" ")).toContain("exactly one ref");
    expect(report.check).toBeNull();
    expect(report.held_out).toBeNull();
  });

  it("refuses a bundle whose one ref is not nightshift/<shift-id>", async () => {
    const s = scene();
    git(s.work, "checkout", "-q", "-B", "feature", s.baseSha);
    solve(s.work);
    git(s.work, "bundle", "create", join(s.inputDir, "shift.bundle"), "refs/heads/feature", `^${s.baseSha}`);
    git(s.work, "checkout", "-q", "main");

    const { report } = await judge(s);

    expect(report.bundle.verified).toBe(false);
    expect(report.bundle.problems.join(" ")).toContain("refs/heads/nightshift/<shift-id>");
    expect(report.held_out).toBeNull();
  });

  it("refuses a bundle whose history does not contain the base", async () => {
    const s = scene();
    const other = tempDir();
    git(other, "init", "-q", "-b", "main");
    git(other, "config", "user.name", "t");
    git(other, "config", "user.email", "t@t");
    writeFileSync(join(other, "value.txt"), "2\n");
    commit(other, "unrelated root");
    git(other, "checkout", "-q", "-b", "nightshift/stranger-1");
    git(other, "bundle", "create", join(s.inputDir, "shift.bundle"), "refs/heads/nightshift/stranger-1");

    const { report } = await judge(s);

    expect(report.bundle.verified).toBe(false);
    expect(report.check).toBeNull();
  });

  it("refuses a bundle that is not a bundle", async () => {
    const s = scene();
    writeFileSync(join(s.inputDir, "shift.bundle"), "this is not a git bundle");

    const { code, report } = await judge(s);

    expect(code).toBe(0);
    expect(report.bundle.verified).toBe(false);
    expect(report.bundle.problems.join(" ")).toContain("verify failed");
    expect(report.held_out).toBeNull();
  });

  it("does not follow a link the agent put where a held-out directory goes", async () => {
    const s = scene();
    const outside = tempDir();
    bundle(s, "link-1", (dir) => {
      // A symbolic link made in the index directly, so this works where the filesystem cannot make one (Windows).
      const blob = spawnSync("git", ["hash-object", "-w", "--stdin"], { cwd: dir, input: outside.replaceAll("\\", "/"), encoding: "utf8" }).stdout.trim();
      git(dir, "update-index", "--add", "--cacheinfo", `120000,${blob},spec`);
      git(dir, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "A link where the tests go");
    });

    const { report } = await judge(s);

    expect(report.bundle.verified).toBe(true);
    expect(readdirSync(outside)).toEqual([]);
    expect(report.held_out?.exit_code).not.toBe(0);
  });
});

describe("the commands", () => {
  it("keeps only the end of the output, flags it, and scrubs credentials", async () => {
    const s = scene();
    bundle(s, "solved-5", solve);
    const secret = "sk-ant-oat01-0123456789abcdefSECRETVALUE";

    const { report } = await judge(
      s,
      { check_command: `i=0; while [ $i -lt 2000 ]; do echo "line $i"; i=$((i+1)); done; echo ${secret}`, output_limit_bytes: 2048 },
      { CLAUDE_CODE_OAUTH_TOKEN: secret },
    );

    expect(report.check?.output_truncated).toBe(true);
    expect(Buffer.byteLength(report.check?.output ?? "")).toBeLessThanOrEqual(2048 + 40);
    expect(report.check?.output).toContain("line 1999");
    expect(report.check?.output).not.toContain("line 0\n");
    expect(report.check?.output).not.toContain(secret);
    expect(report.check?.output).toContain("[redacted:CLAUDE_CODE_OAUTH_TOKEN]");
  });

  it("does not hand a credential to a command", async () => {
    const s = scene();
    bundle(s, "solved-6", solve);

    const { report } = await judge(s, { check_command: 'echo "token=[$CLAUDE_CODE_OAUTH_TOKEN]"' }, { CLAUDE_CODE_OAUTH_TOKEN: "sk-ant-oat01-0123456789abcdef" });

    expect(report.check?.output).toContain("token=[]");
  });

  it("kills a command that outlives its time and records it", async () => {
    const s = scene();
    bundle(s, "solved-7", solve);

    const { code, report } = await judge(s, { held_out_command: "sleep 30", command_timeout_seconds: 1 });

    expect(code).toBe(0);
    expect(report.held_out?.timed_out).toBe(true);
    expect(report.held_out?.exit_code).toBeNull();
    expect(report.check?.exit_code).toBe(0);
  }, 30_000);

  it("replaces anything already in the output directory with its own judge.json", async () => {
    const s = scene();
    bundle(s, "solved-8", solve);
    mkdirSync(s.outDir, { recursive: true });
    writeFileSync(join(s.outDir, "judge.json"), '{"forged": true}');
    writeFileSync(join(s.outDir, "extra.txt"), "x");

    const { report } = await judge(s);

    expect(report.status).toBe("complete");
    expect(readdirSync(s.outDir)).toEqual(["judge.json"]);
  });
});

describe("a judge that cannot do its job", () => {
  it("writes an error report and exits 2 for a bad input", async () => {
    const s = scene();
    writeFileSync(join(s.inputDir, "judge-input.json"), JSON.stringify({ ...GOOD, version: 9 }));

    const code = await judgeMain({ ...(process.env as Record<string, string>), NIGHTSHIFT_INPUT_DIR: s.inputDir, NIGHTSHIFT_OUTPUT: s.outDir, NIGHTSHIFT_JUDGE_WORKDIR: join(s.outDir, "..", "w") });

    const report = JSON.parse(readFileSync(join(s.outDir, "judge.json"), "utf8")) as JudgeReport;
    expect(code).toBe(2);
    expect(report.status).toBe("error");
    expect(report.error).toContain("version must be 1");
  });

  it("writes an error report when the held-out directory is missing", async () => {
    const s = scene();
    rmSync(join(s.inputDir, "held_out"), { recursive: true, force: true });

    const { code, report } = await judge(s);

    expect(code).toBe(2);
    expect(report.status).toBe("error");
    expect(report.error).toContain("held-out directory is missing");
  });

  it("says so when there is nowhere to write", async () => {
    const code = await judgeMain({ NIGHTSHIFT_OUTPUT: "" });
    expect(code).toBe(2);
  });
});
