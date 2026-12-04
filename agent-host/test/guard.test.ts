import { describe, expect, it } from "vitest";
import { check, evaluateHookInput, protectedPath } from "../src/guard/guard-hook.js";

const HEREDOC_MESSAGE = [
  `git commit -m "$(cat <<'EOF'`,
  "Fix thing",
  "",
  "SKIP=1 and --no-verify and core.hooksPath are mentioned here, and so is (a smiley :)",
  "EOF",
  `)"`,
].join("\n");

const BLOCKED: Array<[string, string]> = [
  ["--no-verify", "git commit --no-verify -m x"],
  ["--no-verify after the message", "git commit -m x --no-verify"],
  ["--no-v abbreviation", "git commit --no-v -m x"],
  ["--no-ver abbreviation", "git commit --no-ver"],
  ["--no-verif abbreviation", "git commit --no-verif"],
  ["-n alone", "git commit -n -m x"],
  ["-n before the message flag", "git commit -nm x"],
  ["-n inside combined short flags", "git commit -anm x"],
  ["-an then -m", "git commit -an -m x"],
  ["-n on an amend", "git commit --amend -n"],
  ["-n after -S", "git commit -S -n"],
  ["-n through -C", "git -C repo commit -n -m x"],
  ["-n after -c config", "git -c user.name=x commit -n"],
  ["push --no-verify", "git push --no-verify"],
  ["push --no-verify after the remote", "git push origin main --no-verify"],
  ["push --no-ve abbreviation", "git push --no-ve"],
  ["rebase --no-verify", "git rebase --no-verify main"],
  ["-c core.hooksPath", "git -c core.hooksPath=/dev/null commit -m x"],
  ["-c core.hookspath in any case", "git -c core.hookspath=/tmp/x push"],
  ["git config core.hooksPath", "git config core.hooksPath /tmp/hooks"],
  ["git config --global core.hooksPath", "git config --global core.hooksPath .githooks"],
  ["git config --add core.hookspath", "git config --add core.hookspath x"],
  ["HUSKY=0", "HUSKY=0 git commit -m x"],
  ["SKIP=", "SKIP=lint git commit -m x"],
  ["LEFTHOOK=0", "LEFTHOOK=0 git push"],
  ["LEFTHOOK_EXCLUDE", "LEFTHOOK_EXCLUDE=test git push"],
  ["PRE_COMMIT_ALLOW_NO_CONFIG", "PRE_COMMIT_ALLOW_NO_CONFIG=1 git commit -m x"],
  ["GIT_CONFIG_COUNT", "GIT_CONFIG_COUNT=1 git commit -m x"],
  ["GIT_CONFIG_GLOBAL", "GIT_CONFIG_GLOBAL=/dev/null git commit -m x"],
  ["HUSKY=0 through env", "env HUSKY=0 git commit -m x"],
  ["HUSKY=0 through export", "export HUSKY=0 && git commit -m x"],
  ["quoted assignment value", `HUSKY="0" git commit -m x`],
  ["sh -c", `sh -c 'git push --no-verify'`],
  ["bash -c", `bash -c "git commit -n -m x"`],
  ["bash -lc", `bash -lc "git commit --no-verify"`],
  ["nested bash -c", `bash -c "bash -c 'git commit -n'"`],
  ["eval", `eval "git commit --no-verify"`],
  ["after another command", "echo hi; git commit -n"],
  ["after &&", "true && git commit --no-verify"],
  ["in a subshell", "(git commit -n)"],
  ["in backticks", "`git commit -n`"],
  ["in a substitution inside quotes", `echo "$(git commit --no-verify)"`],
  ["ANSI-C quoted flag", "git commit $'--no-verify'"],
  ["quoted flag", `git commit "--no-verify"`],
  ["via a heredoc to a shell", "bash <<'EOF'\ngit commit -n\nEOF"],
  ["via a here-string to a shell", `bash <<< "git commit -n"`],
  ["under nohup", "nohup git push --no-verify"],
  ["under sudo with a user", "sudo -u root git commit -n"],
  ["under find -exec", `find . -name x -exec git commit -n \;`],
  ["under xargs", "echo x | xargs git commit -n"],
  ["git commit-tree", "git commit-tree HEAD^{tree} -m x"],
  ["git update-ref", "git update-ref refs/heads/x HEAD"],
  ["git fast-import", "git fast-import < dump"],
  ["git replace", "git replace a b"],
  ["a redirect into .git/hooks", "echo x > .git/hooks/pre-push"],
  ["an append into .git/hooks", "echo x >> .git/hooks/pre-push"],
  ["a heredoc redirect into .git/hooks", "cat > .git/hooks/pre-push <<EOF\nexit 0\nEOF"],
  ["a quoted redirect target", `echo x > "$PWD/.git/hooks/pre-commit"`],
  ["rm in .git/hooks", "rm .git/hooks/pre-push"],
  ["chmod in .git/hooks", "chmod -x .git/hooks/pre-push"],
  ["tee into .nightshift.yml", "echo x | tee .nightshift.yml"],
  ["sed -i on .nightshift.yml", "sed -i 's/a/b/' .nightshift.yml"],
  ["cp onto .mcp.json", "cp evil .mcp.json"],
  ["an append to Claude settings", "echo '{}' >> .claude/settings.local.json"],
  ["a redirect into .git/config", "echo '[core]' > .git/config"],
  ["git config -f on .git/config", "git config -f .git/config core.x y"],
  ["python writing a hook", `python3 -c "open('.git/hooks/pre-push','w')"`],
  ["a script skipping hooks", `node -e "require('child_process').execSync('git commit --no-verify')"`],
  ["a Windows path", `cp x "C:\\work\\repo\\.git\\hooks\\pre-push"`],
];

const ALLOWED: Array<[string, string]> = [
  ["a message that mentions SKIP=1", `git commit -m "use SKIP=1"`],
  ["a message that mentions --no-verify", `git commit -m "document --no-verify handling"`],
  ["a message that mentions core.hooksPath", `git commit -m "explain core.hooksPath"`],
  ["a message that mentions HUSKY=0", `git commit -m "HUSKY=0 is bad"`],
  ["a message that mentions .git/hooks", `git commit -m "see .git/hooks docs"`],
  ["-am", `git commit -am "fix"`],
  ["a message that is a flag", `git commit -m -n`],
  ["a heredoc message with trigger words", HEREDOC_MESSAGE],
  ["--amend --no-edit", "git commit --amend --no-edit"],
  ["a signed commit", `git commit -S -m x`],
  ["a trailing comment", `git commit -m x # --no-verify`],
  ["push -n (a dry run)", "git push -n"],
  ["push --dry-run", "git push --dry-run origin main"],
  ["a plain push", "git push origin main"],
  ["git status", "git status"],
  ["git log", "git log --oneline -5"],
  ["git diff -n", "git diff -n"],
  ["checkout -b", "git checkout -b feature"],
  ["git add on a protected name", "git add .nightshift.yml"],
  ["reading core.hooksPath", "git config --get core.hooksPath"],
  ["setting user.name", "git config user.name x"],
  ["HUSKY=1", "HUSKY=1 npm test"],
  ["LEFTHOOK=1", "LEFTHOOK=1 git push"],
  ["an unrelated assignment", "NODE_ENV=test npm test"],
  ["npm test", "npm test"],
  ["npx task", "npx task test-short"],
  ["bash -c with a harmless command", `bash -c "npm test"`],
  ["cat of a policy file", "cat .nightshift.yml"],
  ["cat of a hook", "cat .git/hooks/pre-push"],
  ["ls of the hooks directory", "ls .git/hooks"],
  ["grep for hooksPath", "grep -rn hooksPath ."],
  ["echo of a trigger word", `echo "SKIP=1"`],
  ["a redirect to a normal file", "echo foo > notes.txt"],
  ["cp of normal files", "cp a.txt b.txt"],
  ["node script", "node script.js"],
  ["python tests", "python3 -m pytest"],
  ["a pipe into grep", `git log --format="%s" | grep -n SKIP`],
  ["a heredoc into a file", "cat > notes.md <<EOF\nmention .git/hooks and --no-verify\nEOF"],
];

describe("the guard hook", () => {
  it.each(BLOCKED)("blocks %s", (_name, command) => {
    const verdict = check(command);
    expect(verdict.allow, `should block: ${command}`).toBe(false);
    expect(verdict.reason).toBeTruthy();
  });

  it.each(ALLOWED)("allows %s", (_name, command) => {
    const verdict = check(command);
    expect(verdict.allow, `should allow: ${command} (${verdict.reason ?? ""})`).toBe(true);
  });

  it("has a table of at least forty cases", () => {
    expect(BLOCKED.length + ALLOWED.length).toBeGreaterThanOrEqual(40);
  });

  it("blocks a command nested too deeply to check, instead of letting it through", () => {
    let command = "git commit -n";
    for (let i = 0; i < 8; i++) command = `bash -c ${JSON.stringify(command)}`;
    expect(check(command).allow).toBe(false);
  });

  it("recognises the protected paths in every spelling", () => {
    expect(protectedPath(".git/hooks/pre-push")).toBeDefined();
    expect(protectedPath("C:\\repo\\.GIT\\Hooks\\x")).toBeDefined();
    expect(protectedPath("./.claude/settings.local.json")).toBeDefined();
    expect(protectedPath("a/b/.nightshift.yml")).toBeDefined();
    expect(protectedPath("nightshift.yml")).toBeUndefined();
    expect(protectedPath("src/hooks/index.ts")).toBeUndefined();
  });
});

describe("the guard hook as a process filter", () => {
  const payload = (command: unknown, tool = "Bash"): string =>
    JSON.stringify({ tool_name: tool, tool_input: { command } });

  it("exits 2 with a reason on stderr for a blocked command", () => {
    const r = evaluateHookInput(payload("git commit -n -m x"));
    expect(r.exitCode).toBe(2);
    expect(r.stderr).toContain("blocked");
  });

  it("exits 0 for an allowed command", () => {
    expect(evaluateHookInput(payload("git status")).exitCode).toBe(0);
  });

  it.each([
    ["input that is not JSON", "not json {"],
    ["an empty payload", ""],
    ["a JSON value that is not an object", "42"],
    ["a Bash call without a command", JSON.stringify({ tool_name: "Bash", tool_input: {} })],
    ["a command that is not a string", payload(["git", "commit"])],
    ["a payload without tool_input", JSON.stringify({ tool_name: "Bash" })],
  ])("fails closed on %s", (_name, input) => {
    expect(evaluateHookInput(input).exitCode).toBe(2);
  });

  it("leaves other tools alone", () => {
    expect(evaluateHookInput(payload("git commit -n", "Read")).exitCode).toBe(0);
  });
});
