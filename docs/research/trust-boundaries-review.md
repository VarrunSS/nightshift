# Trust boundaries review (pre-slice-0)

An architecture review of the first Nightshift design, done before any code. Its settled outcomes
are recorded in [ADR 0003](../adr/0003-trust-boundaries-and-separate-gatekeeper.md) and
[ADR 0002](../adr/0002-postgres-queue-with-skip-locked.md). This file keeps the reasoning.

## Verdict

The outline holds: a separate Gatekeeper, the base SHA taken from the Dispatcher, a fresh issue
read at claim time and a hardening floor on the workbench. Four gaps would have undermined it:

1. **The workbench could reach the Gatekeeper.** The first sketch had the workbench send its
   bundle over an internal network to the only holder of the write token.
2. **CI secrets on the draft PR.** `nightshift/*` branches live in the base repo, not a fork, so
   `pull_request` CI runs agent-written code with repo secrets and a writable `GITHUB_TOKEN`.
3. **Repo-controlled agent config.** A target repo's `.claude/settings.json` or `.mcp.json` can
   add hooks, MCP servers or `env` such as `ANTHROPIC_BASE_URL`, sending the model token to an
   attacker. Checking only the process environment misses this.
4. **Edit after label.** The fresh read at claim time returns the body as edited after a
   maintainer labelled it, so text nobody approved can reach the agent.

## Assets

- GitHub write token (Gatekeeper only) and read token (Dispatcher only).
- The model credential (a Claude `setup-token` token is long-lived: high value).
- Target repos and their CI secrets.
- The host, through the Docker API (root-equivalent; on Docker Desktop for Windows that includes
  shared drives).
- The queue and the transcripts (which can contain secrets).

## Attackers, controls and gaps

| Attacker | Controls in the design | Gaps found, and the fix |
|---|---|---|
| Issue author / prompt injection | Allow-list, label gate, fresh read, fenced prompt, Gatekeeper content checks | Edit after label: skip the shift if the issue was edited after the label event. Untrusted text reaching GitHub: sanitise `@mentions` and closing keywords in commit messages and the summary, cap their length |
| Malicious repo content (hooks, settings, CI) | Rehearsal runs only in the workbench; Gatekeeper runs git with hooks off | Dispatcher clones without a checkout (checkout of untrusted trees on a case-insensitive filesystem has a history of clone RCEs) and only parses `.nightshift.yml`. Agent runs with project-level settings and MCP config ignored. CI-secret exposure handled by onboarding rules |
| Compromised agent in the workbench | Hardening floor, no GitHub credential, guard hook | The agent holds the model token and egress is open: an accepted, documented gap (hooks run as the same uid and can read the agent host's environment). Rotate the token; trust only owner-approved issues; egress proxy later. Scrub transcripts |
| Forged webhook | HMAC over the raw body, delivery-id dedupe, size limit | Low impact by design (readiness still applies). Serve the webhook on its own listener so a tunnel does not expose the dashboard |
| Dashboard visitor (another site in the browser) | Loopback bind | CSRF and DNS rebinding: Host allow-list, per-install token, no CORS, JSON-only POSTs, no trusted-HTML rendering of transcripts |
| Host mode | None: the agent runs as the user | Limit host mode to `run-local` with an owner-written issue file; the queue refuses host mode unless a repo is marked owner-trusted |

## How the bundle reaches the Gatekeeper

Neither HTTP from the workbench nor a shared volume:

- HTTP from the workbench gives untrusted code a route to the token holder.
- A shared volume makes the Gatekeeper parse an attacker-controlled filesystem (symlinks, FIFOs,
  huge files, check-then-use races).

Instead the Dispatcher pulls the output from the stopped container through the Docker archive
API, reads the tar as a stream (regular files only, named paths only, size caps), and sends the
bytes to the Gatekeeper with metadata from the database. The Gatekeeper trusts nothing the
workbench says about repo, base, head, refs, commit count, status, summary, or the contract and
gitleaks config at head. It clones the base itself, fetches the bundle with object checks on,
reads the contract at the base SHA and runs gitleaks with its own pinned config.

## Queue concurrency

`SKIP LOCKED` stops two dispatchers claiming one row but not overshooting a cap: under READ
COMMITTED two claims can each see N-1 running. Serialise claims with a transaction-level advisory
lock and claim one row per statement. Never hold a transaction for a shift's length: use a lease
(90 s) renewed by a heartbeat (20 s), with `attempt` as a fencing token. The one-active-shift index
must include the gating state.

## Slice order changes

- Queue and Dispatcher first with a fake sandbox and the Gatekeeper pushing to local bare repos;
  the first real GitHub run happens only in sandbox mode, at the end of the Docker slice.
- A workbench spike right after the agent host: does the Claude CLI run with a read-only root,
  tmpfs `HOME`, a non-root uid and managed settings on Docker Desktop for Windows?
- Dashboard minimal auth and the listener split land with intake, not "later".

## Not verified

- The exact Claude Code flag and setting names (`--setting-sources`, `--strict-mcp-config`,
  `allowManagedHooksOnly`) for the pinned CLI version.
- Whether `claude setup-token` tokens can be scoped or revoked per device.
- GitHub App vs machine user vs owner PAT for the write token (an owner PAT means PRs are authored
  by the owner, who can bypass rulesets).
