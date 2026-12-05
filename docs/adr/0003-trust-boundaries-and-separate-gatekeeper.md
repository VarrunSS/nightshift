# ADR 0003: Treat issues, repos and agent output as untrusted, and open PRs only through a separate Gatekeeper

## Status

Accepted (2026-12-04), with ten amendments from the
[trust boundaries review](../research/trust-boundaries-review.md) folded in below. The queue
amendment (10) is detailed in [ADR 0002](0002-postgres-queue-with-skip-locked.md). Host mode is
decided in [ADR 0005](0005-host-mode-and-sandbox-mode.md) and credentials in
[ADR 0004](0004-pluggable-agent-adapters-and-credential-references.md).

## Context

Nightshift runs a program that reads text an outsider may have written (an issue), edits code an
outsider may have written (the target repo) and holds a model credential, on a machine that can
reach Docker and GitHub. A label from a human is the only gate on the work starting. If any one
part is fooled, the damage should stop there.

The assets are the GitHub write and read tokens, the model credential (a long-lived `setup-token`
token is high value), the target repos and their CI secrets, the host (the Docker API is
root-equivalent, and on Docker Desktop for Windows it reaches shared drives), and the queue and
transcripts (which can contain secrets).

## Decision

Three parties, each holding one credential for its own use and with no route to the others': the
**Dispatcher** (GitHub read token), the **workbench** (model credential) and the **Gatekeeper**
(GitHub write token). Nothing any of them is sent is trusted without a check made by someone
else. The Dispatcher also carries the model credential, only to hand it to a workbench by name; it
never uses it ([design](../design.md#trust-boundaries)).

- **A separate Gatekeeper service** is the only holder of the write token. It verifies the
  bundle itself and opens a draft PR. It never merges and never force-pushes.
- **Fresh read, not the event.** The Dispatcher re-reads the issue at claim time and builds the
  prompt from that read, never from the webhook's text.
- **A hardening floor on every workbench:** image pinned by digest, non-root uid, all
  capabilities dropped, `no-new-privileges`, read-only root with tmpfs workspaces, memory, CPU,
  pids and time limits, no Docker socket, no binds, no published ports. A `HardeningPolicy`
  checks the final create request and reports every violation.
- **The Gatekeeper's checks** (one branch; descends from the Dispatcher's base SHA; commit count
  in range; no protected path touched; gitleaks clean) run on a clone it makes itself.
- **Draft PRs only,** and the agent's text reaches GitHub only sanitised.

### Amendments from the review

1. **Pull, don't push, the bundle.** The workbench has no route to the Gatekeeper. The Dispatcher
   extracts the output from the stopped container (regular files, size caps) and sends it to the
   Gatekeeper over a key-authenticated `gate` network with metadata from the database. An HTTP
   push would give untrusted code a route to the token holder, and a shared volume would make the
   Gatekeeper parse an attacker-controlled filesystem (symlinks, FIFOs, huge files, races).
2. **CI secrets.** `nightshift/*` branches live in the base repo, not a fork, so `pull_request`
   CI runs agent-written code with the repo's secrets and a writable `GITHUB_TOKEN`. Onboarding
   and `nightshift doctor` require read-only default workflow permissions and secret-bearing
   `pull_request` jobs gated on `draft == false`.
3. **Repo-level agent config is ignored.** A target repo's `.claude/settings.json` or `.mcp.json`
   can add hooks, MCP servers or `env` such as `ANTHROPIC_BASE_URL`. Project settings and MCP
   config are excluded, and the fail-closed credential check also refuses base-URL and
   alternate-provider variables.
4. **Edit after label skips the shift.** If the issue was edited after the label event, the
   shift is skipped, because a maintainer approved the text they saw, not the text now. Enqueues
   dedupe on the label event.
5. **Host mode is `run-local` only** unless a repo is marked owner-trusted.
6. **The Dispatcher clones without a checkout** and only parses `.nightshift.yml`. Checking out an
   untrusted tree has a history of clone-time code execution, especially on case-insensitive
   filesystems.
7. **Two Api listeners.** The webhook listener may be tunnelled to the internet. The dashboard
   listener binds to loopback, checks the `Host` header and requires a per-install token, with no
   CORS, JSON-only POSTs and no trusted-HTML rendering of transcripts.
8. **Write token:** fine-grained, limited to the allow-listed repos, with contents and pull
   requests access only.
9. **Hostile output handling:** `fsck` the bundle, scrub transcripts of secret-looking strings,
   and sanitise PR text (strip `@mentions` and closing keywords, cap lengths).
10. **Queue:** claims serialised by an advisory lock, a lease plus heartbeat, `gating` in the
    one-active index, bounded account pauses ([ADR 0002](0002-postgres-queue-with-skip-locked.md)).

### Threat table

| Attacker | Controls | Gaps found, and the fix |
|---|---|---|
| Issue author, prompt injection | Allow-list, label gate, fresh read, fenced prompt, Gatekeeper content checks | Edit after label: skip the shift (4). Untrusted text reaching GitHub: sanitise (9) |
| Malicious repo content (hooks, settings, CI) | Rehearsal only in the workbench; Gatekeeper runs git with hooks off | No checkout in the Dispatcher (6); agent ignores project settings and MCP config (3); CI-secret exposure handled by onboarding rules (2) |
| Compromised agent in the workbench | Hardening floor, no GitHub credential, guard hook | Holds the model token with open egress: **accepted and documented**. Hooks run as the same uid and can read the agent host's environment. Rotate the token, trust only owner-approved issues, add an egress proxy later, scrub transcripts (9) |
| Forged webhook | HMAC over the raw body, delivery-id dedupe, size limit | Low impact, because readiness still applies. Own listener (7) |
| Dashboard visitor (another site in the browser) | Loopback bind | CSRF and DNS rebinding: Host allow-list, per-install token, no CORS, JSON-only POSTs (7) |
| Host mode | None: the agent runs as the user | `run-local` only (5) |

## Amended (2026-12-04, slice 2)

Building the Gatekeeper changed these details. The decision and the threat table stand.

- **Idempotent retries.** "Pushes only if the branch is new" became: if `nightshift/<shift-id>`
  already exists on the remote at the verified head it is reused (a retry after a failed PR call),
  and at any other commit the request is refused. The push never forces either way. Outcomes are
  stored per `(shift, attempt)`.
- **Contract required.** A base commit with no `.nightshift.yml`, or an invalid one, refuses every
  push, because the protected list and the commit limit cannot be known.
- **`result.json` is stricter than "for display only".** It must parse and state the same
  `base_sha` as the Dispatcher's record, or the request is refused. Its summary is the only field
  used, and it is sanitised.
- **Root commits and gitlinks.** A commit with no parent inside the range, and any submodule
  (gitlink) change anywhere, are refused.
- **Default protected list.** `.claude`, `.husky`, `.githooks` and the lint, format and CI files
  match at any depth, not only at the repo root, which is wider than the CONTRIBUTING text implies.
- **Scan scope.** gitleaks runs over both the patches and the commit messages, with the
  Gatekeeper's pinned config only.

## Amended (2026-12-04, slice 4A: the Docker backend)

The backend is built (see [design.md](../design.md#the-docker-sandbox-slice-4)). The floor and the
threat table stand. These details differ from what was written above:

- **`/workspace` is `exec`.** The floor said "tmpfs workspaces". `/tmp` is `noexec`, but
  `/workspace` has to run programs: git skips a repo's hooks on a `noexec` mount, and the repo's setup
  command and the rehearsal's pre-push hook need to run there. An agent can therefore run a program
  it wrote, as the same unprivileged uid, with no capabilities and the same limits. Accepted and
  listed in the exposure test's known gaps.
- **Input is uploaded, never bind-mounted.** The input and the bare clone go into a labelled volume
  through Docker's archive API, then are mounted read-only. Docker refuses an upload into a read-only
  mount, so a never-started loader container with both volumes writable receives the upload and is
  removed first. The clone's top-level `hooks/` is not uploaded and the agent host clones with an
  empty template, so no hook from outside runs in the workbench.
- **`/out` is `exec`.** A named volume cannot take `noexec`. It holds only result files.
- **The `HardeningPolicy` check runs on the final create request**, on every create, and once per
  workbench at start. It reports all violations at once.
- **Cleanup by label.** A reaper removes `nightshift.managed=true` objects older than twice the longest
  workbench timeout plus an hour, every 5 minutes. A cancelled or crashed shift cannot leave a
  container or volume behind for longer than that.
- **The Docker socket stays behind a proxy** that allows only the calls the backend makes (listed in
  design.md); the backend never pulls an image and never uses exec or attach.
- **Exposure is measured, not assumed.** The exposure test found no Dispatcher secret, no Docker
  socket, no extra mount and no route to a decoy on another network from either workbench. It found
  the gaps this ADR already accepted (model credential in the environment; open egress when
  `internal: false`) plus the two above. [Research note](../research/exposure.md).

## Consequences

- More moving parts than one worker: a second service, a `gate` network and a key to keep. In
  return a compromise of the Dispatcher or the workbench cannot push, and a compromise of the
  Gatekeeper cannot reach a model credential or run agent code.
- The Dispatcher must parse a Docker archive stream safely. That parser is security-critical and
  gets its own tests with hostile archives.
- The Gatekeeper cannot take anything from the workbench's `result.json` on trust, so that file
  is for display only.
- The guard hook and the rehearsal are a convenience that keeps the agent from skipping hooks.
  They are not a boundary, and the Gatekeeper does not rely on them.
- The open-egress gap stays until the egress proxy exists. See the
  [roadmap](../roadmap/egress-control.md).

## Not verified

Slice 2 built the Gatekeeper's part and tested it against local bare repos (see the amendment
above and [design.md](../design.md#not-verified)). The rest is not built, so none of it has been
tested.

- The exact Claude Code flag and setting names (`--setting-sources`, `--strict-mcp-config`,
  `allowManagedHooksOnly`) for the pinned CLI version.
- Whether `claude setup-token` tokens can be scoped or revoked per device.
- Whether a GitHub App, a machine user or an owner PAT is the right write identity. An owner PAT
  makes the owner the author of every PR, and the owner can bypass rulesets.
- That the Gatekeeper's `https` push, Octokit draft PR and real gitleaks flags work (slice 2 used
  local `file://` remotes, a fake scanner and a fake GitHub).
- That the hardening floor holds on Docker Desktop for Windows: slice 4A ran it there (conformance
  suite, exposure test, end-to-end with a fake agent). Not run: Linux hosts, rootful Docker Engine,
  the gVisor runtime, the socket proxy, or the real `claude` CLI inside the image.

## Amended (2026-12-04, slice 5: intake)

Amendment 7 is built, with these differences from how it was first written:

- The two listeners are two Kestrel endpoints of one Api process, told apart by local port
  (webhook 8081, dashboard 8080, both on loopback by default). The webhook route does not exist on
  the dashboard port, and the dashboard port answers nothing on the webhook port.
- The dashboard guard checks the `Host` header (421), a bearer token (401, constant-time compare),
  and that state-changing requests are JSON (415). There are no cookies and no CORS. `/livez` is the
  one unauthenticated path, on the dashboard port only.
- The `queue` network is now `internal: true`; the Api is also on an `edge` network that carries its
  two published loopback ports. The Api holds no GitHub token, gate key or Docker access.
- The webhook enqueues only the repo, the issue number and the delivery id. `poller.repos` is the single
  allow-list for the webhook, the poller and the CLI; a repo not on it is refused and logged.

## Amended (2026-12-04, slice 6: the dashboard)

- The dashboard's pages are served by the Api on the dashboard listener only, from a directory it is given.
  Static files and the SPA fallback skip the bearer token but keep the `Host` check; every `/api/` route keeps
  the token. This differs from slice 5's rule that every request to that port needs the token: a page has to
  load before it can ask for one, and the files hold no data.
- The Api still reads only Postgres. The Dispatcher writes the dashboard's data (scrubbed, capped shift
  artifacts) after a shift; the Api holds no GitHub token, gate key or Docker access, as before.
- The stream is fed by `LISTEN/NOTIFY` carrying only a shift id and kind, never text. The token is bearer-only
  there too (no query string, no cookie), so the browser client uses `fetch`, not `EventSource`.
- Pages get a CSP that allows only the dashboard's own scripts, styles, images, fonts and connections; API
  responses keep `default-src 'none'`. Agent text is rendered as text, never markup.
