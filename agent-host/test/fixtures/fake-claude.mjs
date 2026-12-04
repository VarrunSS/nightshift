// A stand-in for the `claude` CLI, driven by environment variables. It never talks to a network.
//
//   FAKE_MODE   edit | noop | error | iserror | ratelimit | fix-on-feedback | leak
//   FAKE_RECORD path of a file that gets one JSON line per invocation (argv, stdin, env names, ...)
//   FAKE_PRINT_ENV  name of an environment variable whose value is echoed into the output
import { spawnSync } from "node:child_process";
import { randomUUID } from "node:crypto";
import { appendFileSync, readFileSync, writeFileSync } from "node:fs";

const argv = process.argv.slice(2);
const stdin = readFileSync(0, "utf8");
const mode = process.env.FAKE_MODE ?? "edit";
const settingsIndex = argv.indexOf("--settings");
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

emit({ type: "system", subtype: "init", session_id: "fake-session", cwd: process.cwd() });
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
  case "leak":
    writeFileSync("uncommitted.txt", "left in the working tree\n");
    result("Left a file uncommitted");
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
