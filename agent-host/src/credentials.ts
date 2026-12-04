// The fail-closed credential check (ADR 0004). An adapter declares, per auth mode, which
// variables it needs and which must not be set, plus variables that are refused in every mode
// because they could redirect the credential or switch provider. The check reads names and
// presence only: an error message never contains a value.
import type { Env } from "./scrub.js";

export const AUTH_MODES = ["subscription", "api-key", "host-login"] as const;
export type AuthMode = (typeof AUTH_MODES)[number];

export function isAuthMode(value: unknown): value is AuthMode {
  return typeof value === "string" && (AUTH_MODES as readonly string[]).includes(value);
}

export interface ModeRule {
  /** Variables that must be set (non-empty) in this mode. */
  readonly require: readonly string[];
  /** Variables that must not be set in this mode. */
  readonly forbid: readonly string[];
}

export interface CredentialPolicy {
  /** Variables refused in every mode. */
  readonly forbiddenAlways: readonly string[];
  /** The auth modes the adapter supports, and the rule for each. */
  readonly modes: Readonly<Partial<Record<AuthMode, ModeRule>>>;
}

export class CredentialError extends Error {
  readonly problems: readonly string[];
  constructor(problems: readonly string[]) {
    super(`credential check failed: ${problems.join("; ")}`);
    this.name = "CredentialError";
    this.problems = problems;
  }
}

function isSet(env: Env, name: string): boolean {
  const upper = name.toUpperCase();
  for (const [key, value] of Object.entries(env)) {
    if (key.toUpperCase() === upper && value !== undefined && value !== "") return true;
  }
  return false;
}

/** Every problem with `env` for this adapter and mode. Empty means the check passes. */
export function credentialProblems(
  adapterName: string,
  policy: CredentialPolicy,
  mode: string,
  env: Env,
): string[] {
  const problems: string[] = [];
  for (const name of policy.forbiddenAlways) {
    if (isSet(env, name)) problems.push(`${name} is set; it is refused in every auth mode`);
  }
  const rule = isAuthMode(mode) ? policy.modes[mode] : undefined;
  if (rule === undefined) {
    problems.push(`adapter "${adapterName}" does not support auth mode "${mode}"`);
    return problems;
  }
  for (const name of rule.forbid) {
    if (isSet(env, name)) problems.push(`${name} is set, but auth mode "${mode}" must not use it`);
  }
  for (const name of rule.require) {
    if (!isSet(env, name)) problems.push(`auth mode "${mode}" requires ${name}, which is not set`);
  }
  return problems;
}

export function assertCredentials(
  adapterName: string,
  policy: CredentialPolicy,
  mode: string,
  env: Env,
): void {
  const problems = credentialProblems(adapterName, policy, mode, env);
  if (problems.length > 0) throw new CredentialError(problems);
}

/** Every variable name the policy mentions: the adapter's credential slots. */
export function policyNames(policy: CredentialPolicy): string[] {
  const names = new Set<string>(policy.forbiddenAlways);
  for (const rule of Object.values(policy.modes)) {
    for (const n of rule.require) names.add(n);
    for (const n of rule.forbid) names.add(n);
  }
  return [...names];
}
