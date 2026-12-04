// The rehearsal: push the agent's commits to a throwaway bare repository so the target repo's own
// pre-push hook runs exactly as it would for a person. The sink is outside the checkout, needs no
// network and no credentials, and is removed afterwards. The push runs with every credential
// variable stripped, git limited to local transports and credential helpers switched off, so a
// hook cannot reach a remote through git either. A failing hook is a result, not an error.
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { git, runProcess } from "./git.js";
import { withoutCredentials, type Env } from "./scrub.js";

/** Only the tail of the output is used, so only the tail is kept. */
export const REHEARSAL_CAPTURE_BYTES = 64 * 1024;
export const REHEARSAL_TIMEOUT_MS = 10 * 60 * 1000;

export interface RehearsalOutcome {
  ok: boolean;
  /** The tail of the push output. Raw: scrub it before it leaves the host. */
  output: string;
  timedOut: boolean;
}

/** The environment the hooks run in: the agent's, minus every credential, with git kept local. */
export function rehearsalEnv(env: Env, credentialNames: readonly string[]): Record<string, string> {
  return {
    ...withoutCredentials(env, credentialNames),
    GIT_TERMINAL_PROMPT: "0",
    GIT_ALLOW_PROTOCOL: "file",
  };
}

export async function rehearsePush(options: {
  workdir: string;
  env: Env;
  credentialNames: readonly string[];
  timeoutMs?: number;
}): Promise<RehearsalOutcome> {
  const env = rehearsalEnv(options.env, options.credentialNames);
  const sink = mkdtempSync(join(tmpdir(), "nightshift-rehearsal-"));
  try {
    const init = await git(sink, ["init", "--quiet", "--bare", sink], env);
    if (init.exitCode !== 0) throw new Error(`could not create the rehearsal repository: ${init.stderr.trim()}`);
    // The Dispatcher's clone is shallow (--depth 50), and git refuses a push from a shallow repository into a
    // full one unless the receiving side opts in. The sink is throwaway, so it does.
    const shallow = await git(sink, ["config", "receive.shallowUpdate", "true"], env);
    if (shallow.exitCode !== 0) throw new Error(`could not configure the rehearsal repository: ${shallow.stderr.trim()}`);
    const timeoutMs = options.timeoutMs ?? REHEARSAL_TIMEOUT_MS;
    const push = await runProcess(
      "git",
      // advice.ignoredHook is forced on so a hook git skips (no exec bit, or a noexec mount) is
      // reported in the output instead of passing silently; the agent cannot turn the hint off.
      ["-c", "credential.helper=", "-c", "advice.ignoredHook=true", "push", "--quiet", "--", sink, "HEAD:refs/heads/rehearsal"],
      { cwd: options.workdir, env, timeoutMs, captureLimit: REHEARSAL_CAPTURE_BYTES },
    );
    const output = `${push.stdout}${push.stderr}`;
    if (push.timedOut) {
      return {
        ok: false,
        timedOut: true,
        output: `${output}\n[the pre-push hook did not finish within ${Math.round(timeoutMs / 1000)} seconds and was killed]`,
      };
    }
    if (hookWasIgnored(output)) {
      // Fail closed: git skips a hook it cannot execute and still exits 0, which would pass work
      // that no check ever looked at (found on a noexec tmpfs, docs/research/workbench-spike.md).
      return {
        ok: false,
        timedOut: false,
        output: `${output}
[a git hook was ignored because it is not executable; the rehearsal fails closed]`,
      };
    }
    return { ok: push.exitCode === 0, output, timedOut: false };
  } finally {
    rmSync(sink, { recursive: true, force: true, maxRetries: 3, retryDelay: 100 });
  }
}

/** True when git reports that it skipped a hook it could not execute. */
export function hookWasIgnored(output: string): boolean {
  return /hook was ignored because it's not set as executable/i.test(output);
}
