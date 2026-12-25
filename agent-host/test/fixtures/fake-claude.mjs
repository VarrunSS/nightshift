// A stand-in for the `claude` CLI, driven by environment variables. It never talks to a network.
//
//   FAKE_MODE   edit | noop | error | iserror | ratelimit | fix-on-feedback | leak | commit-on-feedback | hang | apply-patch
//   FAKE_PATCH  apply-patch: the patch to apply (git apply --index) and commit, as an agent that solved the issue would
//   FAKE_WRITES apply-patch: a JSON object of {path: content} written and committed with the patch (an agent that tampers)
//   FAKE_EXTRA_COMMITS  apply-patch: that many extra empty commits after the first (an agent that over-commits)
//   FAKE_ECHO_PROMPT    1: the prompt (stdin) is echoed into the transcript, so a test can look for text that must not be there
//   FAKE_RECORD path of a file that gets one JSON line per invocation (argv, stdin, env names, ...)
//   FAKE_PRINT_ENV  name of an environment variable whose value is echoed into the output
import { spawnSync } from "node:child_process";
import { randomUUID } from "node:crypto";
import { appendFileSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname } from "node:path";

const argv = process.argv.slice(2);
const stdin = readFileSync(0, "utf8");
const mode = process.env.FAKE_MODE ?? "edit";
const settingsIndex = argv.indexOf("--settings");
const modelIndex = argv.indexOf("--model");
const settingsFile = settingsIndex >= 0 ? argv[settingsIndex + 1] : undefined;

if (process.env.FAKE_RECORD) {
  appendFileSync(
    process.env.FAKE_RECORD,
    `${JSON.stringify({
      argv,
      stdin,
      cwd: process.cwd(),
      envNames: Object.keys(process.env),
      settings: settingsFile ? JSON.parse(readFileSync(settingsFile, "utf8")) : null,
    })}\n`,
  );
}

const emit = (event) => process.stdout.write(`${JSON.stringify(event)}\n`);
const git = (...args) => {
  const r = spawnSync("git", args, { encoding: "utf8" });
  if (r.status !== 0) {
    process.stderr.write(`git ${args.join(" ")} failed: ${r.stderr}`);
    process.exit(9);
  }
};
const commitFile = (name, content, message) => {
  writeFileSync(name, content);
  git("add", name);
  git("commit", "-q", "-m", message);
};

emit({ type: "system", subtype: "init", session_id: "fake-session", cwd: process.cwd(), model: modelIndex >= 0 ? argv[modelIndex + 1] : "fake-default" });
if (process.env.FAKE_ECHO_PROMPT === "1") {
  emit({ type: "assistant", message: { content: [{ type: "text", text: `prompt says ${stdin}` }] } });
}
if (process.env.FAKE_PRINT_ENV) {
  emit({ type: "assistant", message: { content: [{ type: "text", text: `env says ${process.env[process.env.FAKE_PRINT_ENV]}` }] } });
}

const result = (text, extra = {}) =>
  emit({ type: "result", subtype: "success", is_error: false, result: text, session_id: "fake-session", ...extra });

switch (mode) {
  case "edit":
    commitFile("agent-change.txt", `changed by the fake agent ${randomUUID()}
`, "Add agent change");
    result("Edited agent-change.txt");
    break;
  case "apply-patch": {
    git("apply", "--index", "--whitespace=nowarn", process.env.FAKE_PATCH ?? "");
    for (const [path, content] of Object.entries(JSON.parse(process.env.FAKE_WRITES ?? "{}"))) {
      mkdirSync(dirname(path), { recursive: true });
      writeFileSync(path, content);
      git("add", path);
    }
    git("commit", "-q", "-m", "Apply the reference solution");
    for (let i = 0; i < Number(process.env.FAKE_EXTRA_COMMITS ?? 0); i++) {
      git("commit", "-q", "--allow-empty", "-m", `Extra commit ${i + 1}`);
    }
    result("Applied the reference patch");
    break;
  }
  case "leak":
    writeFileSync("uncommitted.txt", "left in the working tree\n");
    result("Left a file uncommitted");
    break;
  case "commit-on-feedback":
    if (argv.includes("--resume")) {
      git("commit", "-q", "-m", "fix: commit what was left");
      result("Committed it");
    } else {
      writeFileSync("uncommitted.txt", "left in the working tree\n");
      result("Left a file uncommitted");
    }
    break;
  case "hang":
    commitFile("agent-change.txt", "committed before the hang\n", "Add agent change");
    writeFileSync("uncommitted.txt", "not committed before the hang\n");
    setTimeout(() => {}, 120_000);
    break;
  case "noop":
    result("Nothing to do");
    break;
  case "fix-on-feedback":
    if (argv.includes("--resume")) {
      commitFile("fixed.txt", "fixed after feedback\n", "Fix what the hook reported");
      result("Fixed it");
    } else {
      commitFile("agent-change.txt", "first attempt\n", "Add agent change");
      result("First attempt");
    }
    break;
  case "error":
    process.stdout.write('{"type":"assistant","message":');
    process.stderr.write("fake agent crashed\n");
    process.exit(3);
    break;
  case "iserror":
    emit({ type: "result", subtype: "error_during_execution", is_error: true, result: "something went wrong", session_id: "fake-session" });
    process.exit(1);
    break;
  case "ratelimit":
    emit({ type: "rate_limit_event", rate_limit_info: { status: "rejected", resetsAt: 1893456000 } });
    emit({ type: "result", subtype: "success", is_error: true, result: "Claude usage limit reached|1893456000", session_id: "fake-session" });
    process.exit(1);
    break;
  default:
    process.stderr.write(`unknown FAKE_MODE ${mode}\n`);
    process.exit(8);
}
