// Running a repo-supplied command line (`commands.setup`). The command is a string meant for a
// shell, so it runs under `bash -c`; on Windows that is Git for Windows' bash (found next to git),
// not the WSL launcher in System32, and `cmd /c` is the last resort.
import { existsSync } from "node:fs";
import { dirname, join } from "node:path";
import { runProcess, type ProcessResult } from "./git.js";
import { resolveExecutable } from "./resolve.js";
import type { Env } from "./scrub.js";

interface ShellLauncher {
  command: string;
  args: (line: string) => string[];
  verbatim: boolean;
}

export function findShell(env: Env, platform: NodeJS.Platform = process.platform): ShellLauncher {
  const bashArgs = (line: string): string[] => ["-c", line];
  if (platform !== "win32") {
    const bash = resolveExecutable("bash", env, platform);
    return bash !== undefined
      ? { command: bash, args: bashArgs, verbatim: false }
      : { command: "/bin/sh", args: bashArgs, verbatim: false };
  }
  const git = resolveExecutable("git", env, platform);
  if (git !== undefined) {
    const root = dirname(dirname(git)); // ...\Git\cmd\git.exe -> ...\Git
    for (const rel of [["bin", "bash.exe"], ["usr", "bin", "bash.exe"]]) {
      const candidate = join(root, ...rel);
      if (existsSync(candidate)) return { command: candidate, args: bashArgs, verbatim: false };
    }
  }
  const bash = resolveExecutable("bash", env, platform);
  if (bash !== undefined && !/[\/]windows[\/]system32[\/]/i.test(bash)) {
    return { command: bash, args: bashArgs, verbatim: false };
  }
  return {
    command: env["ComSpec"] ?? "cmd.exe",
    args: (line) => ["/d", "/s", "/c", `"${line}"`],
    verbatim: true,
  };
}

export function runShellCommand(
  line: string,
  options: { cwd: string; env: Env; timeoutMs: number },
): Promise<ProcessResult> {
  const shell = findShell(options.env);
  return runProcess(shell.command, shell.args(line), {
    cwd: options.cwd,
    env: options.env,
    timeoutMs: options.timeoutMs,
    captureLimit: 64 * 1024,
    verbatimArgs: shell.verbatim,
  });
}
