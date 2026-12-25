# FAQ: canonical answers

These answers are word-for-word identical every time they are given. When a question matches an entry,
the tour quotes the text between that entry's answer markers, then gives the entry's id and this file's
short commit SHA. Questions that match no entry get an answer built from the docs, labelled "not
canonical" (see [the same-answer promise](README.md#the-same-answer-promise)).

## Rules

- Each entry has the fixed shape shown below. An entry's id is `Q-<AREA>-<NNN>`, and **an id is never
  reused**. An entry that no longer applies stays in the file with a `**Retired:**` line giving the reason.
- Every live entry has at least one source, a `path#anchor` that names a section of a doc in `docs/` or a
  root doc (`README.md`, `CONTRIBUTING.md`, `AGENTS.md`, `CONTEXT.md`). Never `docs/scratch/`, and
  `docs/superpowers/plans/` is history.
- When a cited section changes, check the entries that cite it. `/check-docs-drift` flags an entry whose
  source file changed after this file did.
- Areas: START, DOCS, TRUST, INTAKE, QUEUE, SANDBOX, AGENT, GATE, DASH, EVAL, WORK.

```
## Q-AREA-NNN: <question>
**Also asked as:**
- <phrasing>
**Answer:**
<!-- answer -->
<text>
<!-- /answer -->
**Sources:**
- docs/design.md#<anchor>
```

## Q-START-001: What is Nightshift?
**Also asked as:**
- What does Nightshift do?
- Give me the one-paragraph version.
**Answer:**
<!-- answer -->
Nightshift is a self-hosted harness that takes a GitHub issue a human has labelled `nightshift:ready`, has a coding agent work on it in an isolated container, and opens a **draft** pull request for a human to review. It never merges and never force-pushes, and it treats the issue's text as untrusted. The agent is an off-the-shelf CLI, Claude Code first, behind a pluggable agent adapter.
<!-- /answer -->
**Sources:**
- docs/design.md#what-nightshift-is
- README.md#nightshift

## Q-START-002: What runs today, and what is not built?
**Also asked as:**
- What is built and what is still a plan?
- Has it run against real GitHub?
- Is Nightshift finished?
**Answer:**
<!-- answer -->
Slices 0 to 7 of v0 are built, which completes v0: every piece from issue to draft PR, including intake, the dashboard and evals, is built and tested locally with fakes. Nothing has run against real GitHub, and the real `claude` has not been run through an eval. Host mode (`npx task run-local`) is the first thing that does real work, and its real-CLI check is still the owner's to run. What is still a plan is the "What is not built" table in `docs/design.md`, for example pushing and pinning the workbench image, the first real GitHub run, and limiting the Gatekeeper's egress.
<!-- /answer -->
**Sources:**
- docs/design.md#what-is-not-built
- docs/design.md#not-verified
- CONTEXT.md#versions

## Q-START-003: How do I set up my machine?
**Also asked as:**
- How do I get started?
- What do I install first?
**Answer:**
<!-- answer -->
Install the .NET 10 SDK, Node 24 or later and git, then run `npm ci` and `npx task setup`. `setup` installs every dependency and the git hooks, then runs `npx task doctor`, which checks the machine and names what is missing. Git Bash is enough on Windows.
<!-- /answer -->
**Sources:**
- README.md#requirements
- README.md#getting-started
- CONTRIBUTING.md#setup

## Q-START-004: Do I need Docker?
**Also asked as:**
- Can I work without Docker Desktop?
- Which tests need Docker?
**Answer:**
<!-- answer -->
Not to start. Docker Desktop is optional: it is needed for the Docker-backed tests, the stack and the workbench. Tests that need Docker are tagged `[Trait("Category", "Docker")]`. `npx task test-short` skips them and is what the pre-push hook and CI run; `npx task test` runs everything.
<!-- /answer -->
**Sources:**
- README.md#requirements
- README.md#tasks
- AGENTS.md#tests

## Q-DOCS-001: Which doc do I read for a topic?
**Also asked as:**
- Where do I look something up?
- Where is X documented?
**Answer:**
<!-- answer -->
Start with `CONTEXT.md` for the terms and `docs/design.md` for how the pieces fit and which are built. Read the ADRs that touch the area you are about to change; ADR 0003, the trust model, applies to almost everything. The tour's `docs/project-tour/index.md` maps topics to doc sections.
<!-- /answer -->
**Sources:**
- docs/agents/domain.md#before-exploring-read-these
- docs/project-tour/index.md#i-want-to

## Q-DOCS-002: Where do a term, a decision, a finding and an idea go?
**Also asked as:**
- What is the difference between an ADR, a research note and a roadmap theme?
- Where do I write down research?
**Answer:**
<!-- answer -->
A domain term goes in `CONTEXT.md`, in the same change that needs it. A decision becomes an ADR in `docs/adr/`. Findings are committed to `docs/research/<topic>.md` and the settled outcome becomes an ADR; findings are never left only in an issue body. An idea that is not settled enough for an ADR and is not cut into issues yet goes in `docs/roadmap/`, with a status of Idea, Shaping, Backlog or Decided.
<!-- /answer -->
**Sources:**
- AGENTS.md#research-flow
- docs/research/README.md#flow
- docs/roadmap/README.md#design-roadmap
- docs/agents/domain.md#use-the-glossarys-vocabulary

## Q-DOCS-003: Which docs do I update when I change code?
**Also asked as:**
- Do I have to update docs in my PR?
- What is the docs definition of done?
**Answer:**
<!-- answer -->
Update the docs in the same PR as the change; they are not a separate task. The "Keeping the docs true" table in `CONTRIBUTING.md` maps each code area to the docs it must update, and a changed doc section also means checking the FAQ entries and tour stops that cite it. `/update-docs` suggests which docs a recent change should update, and `/check-docs-drift` checks the docs against the code.
<!-- /answer -->
**Sources:**
- CONTRIBUTING.md#a-good-pr
- CONTRIBUTING.md#keeping-the-docs-true

## Q-DOCS-004: What does "not canonical" mean in a tour answer?
**Also asked as:**
- Why did the tour word that differently?
- Are tour answers always identical?
**Answer:**
<!-- answer -->
FAQ answers are word-for-word identical. Other answers come from the same docs but may be worded differently, so the tour labels them "not canonical" and offers a ready-to-paste FAQ entry; ask for an FAQ entry to make one canonical.
<!-- /answer -->
**Sources:**
- docs/project-tour/README.md#the-same-answer-promise

## Q-TRUST-001: Why is the Gatekeeper a separate service?
**Also asked as:**
- Why can't the Dispatcher open the PR itself?
- Why not one service that does everything?
- Why is there a second service holding the write token?
**Answer:**
<!-- answer -->
Nightshift keeps three parties, each holding one credential for its own use and with no route to the others': the Dispatcher (GitHub read token), the workbench (model credential) and the Gatekeeper (GitHub write token). The Gatekeeper is a separate service and the only holder of the write token. It verifies the bundle itself and opens a draft PR. As a result a compromised Dispatcher cannot push, and a compromised workbench cannot reach either. The cost is a second service, a `gate` network and a key to keep; in return, a compromise of the Gatekeeper cannot reach a model credential or run agent code.
<!-- /answer -->
**Sources:**
- docs/design.md#trust-boundaries
- docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#decision
- docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#consequences

## Q-TRUST-002: Who holds which credential?
**Also asked as:**
- Which service has the GitHub write token?
- Where does the model credential live?
- Three parties, three credentials: what are they?
**Answer:**
<!-- answer -->
Three parties, three credentials. The Dispatcher holds the GitHub read token, the workbench holds the model credential, and the Gatekeeper holds the GitHub write token. No party holds two for its own use: the Dispatcher carries the model credential only to hand it to a workbench by name, and a workbench never gets a GitHub credential. The Dispatcher and the Gatekeeper share the gate key. Only the Docker socket proxy holds the Docker socket. The Api holds the webhook secret, the dashboard token and a database connection, and no GitHub token.
<!-- /answer -->
**Sources:**
- docs/design.md#who-holds-what
- docs/design.md#trust-boundaries
- docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#decision

## Q-TRUST-003: What counts as untrusted?
**Also asked as:**
- What does Nightshift not trust?
- Which inputs are hostile?
**Answer:**
<!-- answer -->
The issue text, the target repo's contents and the agent's output are all untrusted. Each is checked by something that does not depend on it.
<!-- /answer -->
**Sources:**
- docs/design.md#trust-boundaries
- docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#threat-table

## Q-TRUST-004: Which security gap is accepted, and what lessens it?
**Also asked as:**
- Can a compromised agent leak the model token?
- What is the egress gap?
**Answer:**
<!-- answer -->
The workbench has open egress and holds the model token, so a compromised agent can leak it. The agent needs the model API and package registries, so the `claude` workbench keeps a route out. The mitigations are to trust only owner-approved issues, rotate the token, scrub transcripts, and add an egress proxy later; egress control is a roadmap idea and is not built.
<!-- /answer -->
**Sources:**
- docs/design.md#trust-boundaries
- docs/design.md#exposure-results
- docs/roadmap/egress-control.md#egress-control
- docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#threat-table

## Q-TRUST-005: Why draft PRs only, and never merge or force-push?
**Also asked as:**
- Why doesn't Nightshift merge its own PRs?
- Can Nightshift force-push?
**Answer:**
<!-- answer -->
Nightshift opens a draft pull request for a human to review. Its PRs always stay drafts and need a human's approval before they merge; it does not merge anything itself. The Gatekeeper pushes a new `nightshift/<shift-id>` branch with no force, asks GitHub for a draft PR, and has no merge, close, force or branch-delete code: a test scans the source for those words.
<!-- /answer -->
**Sources:**
- CONTRIBUTING.md#merging
- docs/design.md#the-gatekeepers-checks
- docs/design.md#what-nightshift-is

## Q-TRUST-006: Why does the workbench have no route to the Gatekeeper?
**Also asked as:**
- Why pull the bundle instead of pushing it?
- How does the output get from the workbench to the Gatekeeper?
**Answer:**
<!-- answer -->
An HTTP push from the workbench would give untrusted code a route to the token holder, and a shared volume would make the Gatekeeper parse an attacker-controlled filesystem. So the Dispatcher pulls instead: after the container has stopped it reads the output as a stream (regular files only, named paths only, size caps) and sends it to the Gatekeeper over a key-authenticated `gate` network, with metadata from its own database.
<!-- /answer -->
**Sources:**
- docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#amendments-from-the-review
- docs/design.md#the-flow-end-to-end

## Q-INTAKE-001: Why does the webhook verify the signature before parsing the body?
**Also asked as:**
- Why check the HMAC first?
- What happens to a forged webhook?
**Answer:**
<!-- answer -->
The webhook listener may be tunnelled to the internet, so any body that reaches it is from an outsider until its signature says otherwise. Checks run cheapest first and nothing is parsed before the signature is verified: `X-Hub-Signature-256` must equal the HMAC-SHA256 of the raw body bytes with the webhook secret, compared with `CryptographicOperations.FixedTimeEquals`. A missing, malformed or wrong signature is a 401, and so is a body whose JSON was re-serialised after signing. Only then are the delivery id and event checked and the JSON parsed.
<!-- /answer -->
**Sources:**
- docs/design.md#the-webhook-listener
- docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#amendments-from-the-review

## Q-INTAKE-002: Why does the Dispatcher re-read the issue instead of using the event's text?
**Also asked as:**
- Why not build the prompt from the webhook payload?
- What if the issue is edited after it is labelled?
**Answer:**
<!-- answer -->
At claim time the Dispatcher reads the issue fresh with the read token and checks that it is open, not a pull request, still labelled, on the allow-list, and not edited after the label event. The prompt is built from that fresh read, never from the event's text. An issue edited after the label event is skipped, because a maintainer approved the text they saw, not the text now. The webhook itself takes only the repo, the issue number and whether it is a pull request.
<!-- /answer -->
**Sources:**
- docs/design.md#walk-through-it
- docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#amendments-from-the-review
- docs/design.md#the-webhook-listener

## Q-INTAKE-003: What is the allow-list, and who checks it?
**Also asked as:**
- How do I make Nightshift accept a repo?
- What is `poller.repos`?
**Answer:**
<!-- answer -->
`poller.repos` in `nightshift.yml` is the list of repos Nightshift accepts work for. The webhook, the poller and `nightshift enqueue` all check it before queueing, through one intake service, and the Dispatcher checks it again at claim time. It is empty by default, so nothing is accepted until you add a repo with its `base`, `workbench` and `trust`. The key keeps the poller's name for historical reasons.
<!-- /answer -->
**Sources:**
- docs/design.md#the-allow-list-and-the-intake-service
- CONTEXT.md#language
- README.md#run-the-stack

## Q-QUEUE-001: Why an advisory lock as well as SKIP LOCKED?
**Also asked as:**
- Isn't FOR UPDATE SKIP LOCKED enough?
- How are the concurrency caps kept exact?
**Answer:**
<!-- answer -->
`SELECT ... FOR UPDATE SKIP LOCKED` stops two Dispatchers taking the same row, but it does not stop them overshooting a cap: under READ COMMITTED each can see N-1 running and each claim one more. A claim therefore runs in a short transaction that first takes `pg_advisory_xact_lock`, then claims one row per statement, checking the global, per-repo and per-account caps and the account pause in that statement. The caps are exact, at the cost of one lock held for a claim's few milliseconds.
<!-- /answer -->
**Sources:**
- docs/adr/0002-postgres-queue-with-skip-locked.md#decision
- docs/adr/0002-postgres-queue-with-skip-locked.md#consequences
- docs/design.md#the-queue-and-the-dispatcher-slice-3

## Q-QUEUE-002: What happens if a Dispatcher dies in the middle of a shift?
**Also asked as:**
- What is the lease for?
- How are stuck shifts recovered?
**Answer:**
<!-- answer -->
A shift is never held in a transaction. A claim sets a 90 second lease, the Dispatcher renews it every 20 seconds, and the `attempt` value fences a stale worker so it cannot overwrite the new owner. A reaper requeues an expired shift with backoff (30 seconds doubling to 15 minutes), up to 3 attempts. A shift whose lease expires while it is being gated is not rerun: the reaper asks the Gatekeeper for the stored verdict and settles the shift from it.
<!-- /answer -->
**Sources:**
- docs/adr/0002-postgres-queue-with-skip-locked.md#decision
- docs/design.md#the-queue-and-the-dispatcher-slice-3

## Q-SANDBOX-001: Why is `/workspace` mounted `exec`?
**Also asked as:**
- Why isn't the workspace noexec?
- Can an agent run a program it wrote?
**Answer:**
<!-- answer -->
git runs a repo's hooks from the checkout, and the rehearsal's pre-push hook is how the platform runs the repo's own checks. On a `noexec` workspace git silently skips the hook (the rehearsal fails closed on that), and the repo's setup command and test runners could not run either. The cost is that an agent can write a program into `/workspace` and run it, as the same uid, with no capabilities and the same limits. That is a real weakening, kept on purpose and listed as a known gap. `/tmp` stays `noexec`.
<!-- /answer -->
**Sources:**
- docs/design.md#the-docker-sandbox-slice-4
- docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#amended-2026-12-04-slice-4a-the-docker-backend
- docs/design.md#exposure-results

## Q-SANDBOX-002: What does the hardening floor require of a workbench?
**Also asked as:**
- What is `HardeningPolicy`?
- How locked down is a workbench?
**Answer:**
<!-- answer -->
Among other things: an image pinned by digest; a numeric non-root uid and gid; all capabilities dropped and `no-new-privileges`; a read-only root with tmpfs at `/tmp` (`noexec`) and `/workspace` (`exec`); named `nightshift-` volumes only, with no binds; no devices, published ports or host namespaces; memory, swap, CPU and pids limits; exactly one network; and no environment value that mentions `docker.sock` or `DOCKER_HOST`. `HardeningPolicy` judges the final create request, returns every violation and not just the first, and runs again for each workbench at start.
<!-- /answer -->
**Sources:**
- docs/design.md#the-docker-sandbox-slice-4
- docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#decision

## Q-SANDBOX-003: Why a proxy in front of the Docker socket?
**Also asked as:**
- Does the Dispatcher have the Docker socket?
- What can the Docker proxy do?
**Answer:**
<!-- answer -->
The Dispatcher never gets the raw socket. A filtering proxy is the only service that mounts it, and it allows only the calls the backend needs (container, volume, network and archive calls and image inspect), refusing exec, attach, build, image pull and bind mounts. It does not read the body of a container create, apart from bind mounts, so a `Privileged: true` or `CapAdd` request passes the proxy; `HardeningPolicy` is what stops it, so both are needed.
<!-- /answer -->
**Sources:**
- docs/design.md#the-docker-proxy-policy

## Q-AGENT-001: What happens when a hook is not executable?
**Also asked as:**
- What if the pre-push hook has no exec bit?
- Does the rehearsal pass when git skips a hook?
- What is advice.ignoredHook for?
**Answer:**
<!-- answer -->
Git skips a `pre-push` hook that is not executable (no exec bit, or a `noexec` mount) and still exits 0, so a push could pass while no check ever looked at the work. The rehearsal therefore pushes with `-c advice.ignoredHook=true`, which makes git print that the hook was ignored, and looks for that text in the output. If it is there the attempt fails closed: it is a failed rehearsal like any other, goes back to the agent as feedback and counts towards the three. The agent cannot turn the hint off, because the flag is on the command line.
<!-- /answer -->
**Sources:**
- docs/design.md#the-rehearsal

## Q-AGENT-002: What is the rehearsal?
**Also asked as:**
- Why does the agent push to a local repo?
- Which hooks does Nightshift run?
**Answer:**
<!-- answer -->
The agent never pushes. When it finishes, the agent host pushes to a throwaway local bare repo inside the workbench, so the target repo's own `pre-push` hook (lint, tests) runs exactly as it would for a person. In a repo with no `pre-push` hook, the contract's `check` command runs instead. A failure is fed back to the agent as text, up to three times; a hook or check that still fails ends the shift as `failed`. Nothing leaves the workbench. The rehearsal runs the repo's hooks or its `check`, not its CI, and it is not the final check: the Gatekeeper does not run the repo's hooks at all.
<!-- /answer -->
**Sources:**
- docs/design.md#the-rehearsal
- CONTEXT.md#language
- docs/design.md#what-runs-today-host-mode-slice-1

## Q-AGENT-003: How does host mode differ from sandbox mode?
**Also asked as:**
- What is host mode?
- When is host mode allowed?
- Is `run-local` a sandbox?
**Answer:**
<!-- answer -->
Host mode runs the agent as you, on your own `claude` login, with no sandbox. It is only for `nightshift run-local` on an issue file you wrote, and the queue refuses it unless a repo is marked owner-trusted. Sandbox mode runs the agent in a workbench with the hardening floor, using `CLAUDE_CODE_OAUTH_TOKEN` from `claude setup-token` or an API key, and is the only mode the queue uses by default. The agent host is the same in both; in sandbox mode it refuses `host-login`. Both are built, and the first real GitHub run is still ahead.
<!-- /answer -->
**Sources:**
- docs/design.md#host-mode-and-sandbox-mode
- docs/adr/0005-host-mode-and-sandbox-mode.md#decision
- CONTEXT.md#language

## Q-AGENT-004: Is the guard hook a security boundary?
**Also asked as:**
- What does the guard hook block?
- Can the agent get around the guard?
**Answer:**
<!-- answer -->
No. The guard is a `PreToolUse` hook for Claude's `Bash` tool, plus permission deny rules, that blocks habits such as `--no-verify`, `core.hooksPath` and `HUSKY=0`, and edits to the files that police the agent. It reads command text, so a script file or an obfuscated variable gets past it, and it does not see other tools. The checks that do not depend on what the agent typed are the rehearsal's own hooks and, later, the Gatekeeper.
<!-- /answer -->
**Sources:**
- docs/design.md#the-guard-hook
- CONTEXT.md#language

## Q-GATE-001: What does the Gatekeeper check?
**Also asked as:**
- What makes the Gatekeeper refuse a bundle?
- Which paths can an agent not change?
**Answer:**
<!-- answer -->
It trusts nothing the workbench said, collects every reason it finds, and refuses unless all of these hold: the ids are well formed; the repo is on the Gatekeeper's own allow-list; the base is real; the bundle holds exactly one ref, `refs/heads/nightshift/<shift-id>`, and passes `git bundle verify` and `fsck`; the head descends from the base with between 1 and `max_commits` commits; `result.json` parses and agrees with the Dispatcher on the base SHA; the contract is read from the base SHA; no protected path is touched, in the net diff or in any commit; and `gitleaks` finds no secrets. If gitleaks cannot run, the answer is a refusal.
<!-- /answer -->
**Sources:**
- docs/design.md#the-gatekeepers-checks

## Q-GATE-002: What does the draft PR contain?
**Also asked as:**
- How is a Nightshift PR opened?
- Is `MaintainerCanModify` set?
**Answer:**
<!-- answer -->
The PR is requested through Octokit with `Draft = true` and `MaintainerCanModify = false`. The title is `Nightshift: resolve #<n>` and never contains agent text. The body has `Resolves #<n>`, the agent summary in a labelled fence (sanitised: invisible characters removed, `@mentions` broken, closing keywords for other issues removed, code fences defused, capped at 4000 characters), the commit list with sanitised subjects, and a final `Nightshift-Shift: <id>` line.
<!-- /answer -->
**Sources:**
- docs/design.md#the-gatekeepers-checks

## Q-GATE-003: Why do the id patterns end in `\z`?
**Also asked as:**
- Why not `$` in the regexes?
- What is the trailing newline bug?
**Answer:**
<!-- answer -->
In .NET `$` also matches before a trailing newline, so a pattern ending in `$` accepts an id such as `abc` followed by a line feed. The Gatekeeper matches the repo, shift id, base SHA and branch name with `\z`-anchored patterns, and file names for verdicts are built only from a shift id that matches `^[a-z0-9-]{1,64}\z`.
<!-- /answer -->
**Sources:**
- docs/design.md#the-gatekeepers-checks
- docs/design.md#the-verdict-store

## Q-DASH-001: Why does the dashboard use `fetch` and not `EventSource`?
**Also asked as:**
- Why not EventSource for the live updates?
- How does the dashboard stream authenticate?
**Answer:**
<!-- answer -->
The dashboard token is bearer only: it goes in `Authorization: Bearer`, a token in a query string is ignored (401), and there is no cookie. A browser's `EventSource` cannot set headers, so the Angular client uses `fetch` and reads the response as a stream, with `SseParser` handling chunk boundaries, comments and multi-line data. The source rules in `npm run lint` fail on `EventSource` in app code.
<!-- /answer -->
**Sources:**
- docs/design.md#sse-get-apiv1stream
- docs/design.md#the-source-rules
- docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#amended-2026-12-04-slice-6-the-dashboard

## Q-DASH-002: Where does the dashboard keep its token, and what is the trade-off?
**Also asked as:**
- Why sessionStorage?
- Is the dashboard token safe in the browser?
**Answer:**
<!-- answer -->
In `sessionStorage`, not `localStorage` (it would outlive the tab) and not a cookie (the browser would send it to any request to the origin). The trade-off is that `sessionStorage` is readable by any script that runs in the page, so an XSS bug would leak the token. It is the weakest part of the design, accepted because the page has no way to run attacker text as markup (text-only rendering, enforced by lint), the CSP forbids inline script and every origin but its own, and the token is one shared secret on a loopback-only listener. It dies with the tab.
<!-- /answer -->
**Sources:**
- docs/design.md#token-handling-and-its-trade-off
- README.md#open-the-dashboard

## Q-EVAL-001: Why do the held-out tests arrive after the agent finishes?
**Also asked as:**
- Why can't the agent see the hidden tests?
- When are held-out tests copied in?
**Answer:**
<!-- answer -->
So the agent cannot fit or change them. The agent's workbench, prompt, environment, repo and input volume never hold a held-out byte: the runner passes them to the judge's request and to no other, and the judge copies them into a fresh checkout after the agent phase has ended. Giving the tests to the agent, even unlabelled, would let it fit the tests, and copying them into the checkout the check ran on would let a test file change what the check does. A test plants a sentinel string in a held-out file and checks every place the agent could see.
<!-- /answer -->
**Sources:**
- docs/design.md#evals-slice-7
- docs/adr/0006-evals-held-out-after-the-agent-and-a-networkless-judge.md#decision
- CONTEXT.md#language

## Q-EVAL-002: Why does the eval judge have no network?
**Also asked as:**
- What is `network: none`?
- Why isn't `internal: true` enough for the judge?
**Answer:**
<!-- answer -->
The code under test is the agent's, and the tests it runs can do anything, so the judge must not be able to send anything anywhere. `internal: true` is not enough: the container would still reach other containers on its network. The `eval` workbench uses `network: none`, Docker's `none` mode: a loopback interface and nothing else, no network object and no DNS. No agent runs there, so no credential is passed. The cost is that a case cannot need a package install.
<!-- /answer -->
**Sources:**
- docs/design.md#evals-slice-7
- docs/adr/0006-evals-held-out-after-the-agent-and-a-networkless-judge.md#decision
- docs/adr/0006-evals-held-out-after-the-agent-and-a-networkless-judge.md#consequences

## Q-EVAL-003: How do I run an eval with no model and no credit?
**Also asked as:**
- How do I try the eval harness?
- What does `--agent fake` do?
**Answer:**
<!-- answer -->
Run `npx task eval-run -- slugify-edges --agent fake`. The fake agent applies the case's `reference.patch`, so it spends no credit and proves the whole path. It needs Docker running, because the judge always runs in Docker with no network, and the first run builds the workbench image. `npx task eval-check` proves every case is sound with no agent. The report lands in `evals/results/<case>/<time>/`.
<!-- /answer -->
**Sources:**
- README.md#run-an-eval
- evals/README.md#run-one
- docs/design.md#evals-slice-7

## Q-WORK-001: What does a commit message need?
**Also asked as:**
- How do I write a commit message?
- What verb does a subject start with?
**Answer:**
<!-- answer -->
A subject in the imperative mood that starts with the verb for the kind of change (`Add`, `Fix`, `Update`, `Remove`, `Refactor`, `Rename`, `Move`, `Docs`, `Test` or `Config`), capitalised, with no full stop, aiming at 50 characters and 72 at most, and ending with the issue number when there is one. Then a blank line and a body that explains what changed and why, since the diff already shows how. One logical change per commit. The commit-msg hook runs `scripts/check-commit-msg.sh` for the mechanical rules.
<!-- /answer -->
**Sources:**
- CONTRIBUTING.md#commit-messages

## Q-WORK-002: Why is the history linear?
**Also asked as:**
- Can I squash my PR?
- Why no merge commits?
**Answer:**
<!-- answer -->
There are no merge commits and no squashing. PRs are rebase-merged, so every commit in a PR lands on `main`, in order. Each commit therefore has to build and pass the checks on its own, each message is written for `main`, and "Fix review comments" and "WIP" commits are folded into the commits they fix before merging.
<!-- /answer -->
**Sources:**
- CONTRIBUTING.md#linear-history

## Q-WORK-003: What runs before I push?
**Also asked as:**
- Which checks does the pre-push hook run?
- What does CI run?
**Answer:**
<!-- answer -->
The pre-push git hook runs `npx task test-short`: the tests that do not need Docker, the same ones CI runs. `npx task setup` installs the git hooks, including the commit message check.
<!-- /answer -->
**Sources:**
- README.md#tasks
- CONTRIBUTING.md#setup
- AGENTS.md#tests
