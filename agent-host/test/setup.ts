// Keeps the developer's machine out of the tests: git reads an empty global config and no system
// config, and no model credential or provider variable leaks in from the shell that runs vitest.
import { mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

const dir = mkdtempSync(join(tmpdir(), "nightshift-test-gitconfig-"));
const empty = join(dir, "gitconfig");
writeFileSync(empty, "");
process.env["GIT_CONFIG_GLOBAL"] = empty;
process.env["GIT_CONFIG_NOSYSTEM"] = "1";
for (const name of Object.keys(process.env)) {
  if (/^(ANTHROPIC_|CLAUDE_CODE_|NIGHTSHIFT_|GIT_AUTHOR_|GIT_COMMITTER_)/.test(name)) delete process.env[name];
}
