// Credential handling for output: which environment variables count as credentials, how to strip
// them from a child process's environment, and how to redact their values from text that is
// stored or sent back to the agent (transcript, rehearsal feedback, result.json).

/** Names that look like credentials, whatever the adapter declares. */
export const CREDENTIAL_PATTERN = /TOKEN|SECRET|KEY|PASSWORD/i;

/** Values shorter than this are not redacted: they would match ordinary words. */
export const MIN_SECRET_LENGTH = 8;

export type Env = Record<string, string | undefined>;

export interface Secret {
  readonly name: string;
  readonly value: string;
}

function isNamed(name: string, extraNames: readonly string[]): boolean {
  const upper = name.toUpperCase();
  return extraNames.some((n) => n.toUpperCase() === upper);
}

/** True for a name that matches the credential pattern or is one the adapter declared. */
export function isCredentialName(name: string, extraNames: readonly string[] = []): boolean {
  return CREDENTIAL_PATTERN.test(name) || isNamed(name, extraNames);
}

/** A copy of `env` without any credential variable (and without unset entries). */
export function withoutCredentials(env: Env, extraNames: readonly string[] = []): Record<string, string> {
  const out: Record<string, string> = {};
  for (const [name, value] of Object.entries(env)) {
    if (value === undefined || isCredentialName(name, extraNames)) continue;
    out[name] = value;
  }
  return out;
}

/** The credential variables present in `env` whose values are long enough to redact. */
export function collectSecrets(env: Env, extraNames: readonly string[] = []): Secret[] {
  const secrets: Secret[] = [];
  for (const [name, value] of Object.entries(env)) {
    if (value === undefined || value.length < MIN_SECRET_LENGTH) continue;
    if (isCredentialName(name, extraNames)) secrets.push({ name, value });
  }
  return secrets;
}

/**
 * Returns a function that replaces every secret value with `[redacted:<NAME>]`. It also catches
 * the JSON-escaped form of a value, because transcript lines are JSON.
 */
export function makeScrubber(secrets: readonly Secret[]): (text: string) => string {
  const forms: Array<{ needle: string; mark: string }> = [];
  for (const { name, value } of secrets) {
    const mark = `[redacted:${name}]`;
    forms.push({ needle: value, mark });
    const escaped = JSON.stringify(value).slice(1, -1);
    if (escaped !== value) forms.push({ needle: escaped, mark });
  }
  // Longest first, so a secret that contains another one is replaced whole.
  forms.sort((a, b) => b.needle.length - a.needle.length);
  return (text) => {
    let out = text;
    for (const { needle, mark } of forms) {
      if (out.includes(needle)) out = out.split(needle).join(mark);
    }
    return out;
  };
}
