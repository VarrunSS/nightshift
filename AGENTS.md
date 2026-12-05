# AGENTS.md: Nightshift

## Agent skills

### Issue tracker

GitHub Issues, through the `gh` CLI. The repo is not created yet. See `docs/agents/issue-tracker.md`.

### Triage labels

Default five-role vocabulary: `needs-triage`, `needs-info`, `nightshift:ready` (the
ready-for-agent role), `ready-for-human`, `wontfix`. See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: `CONTEXT.md` at the root plus `docs/adr/`. See `docs/agents/domain.md`.

### Design roadmap

`docs/roadmap/` holds direction that is not an ADR or an issue yet. When grooming or designing,
read the relevant theme and flag any change that goes against it.

## Conventions

### Scratch directory

Use `docs/scratch/` for temporary working files, not `/tmp`. The directory is gitignored.

### Container image digests

Pin every image by digest (`name@sha256:...`), not by tag. Resolve a digest from the registry
(`docker buildx imagetools inspect <name:tag>` prints it) and put both the tag and the digest in
the config, as `nightshift.yml` does for busybox.

### Tests

Run `npx task test`: `dotnet test`, then the agent host and dashboard tests. Tests that need
Docker are tagged `[Trait("Category", "Docker")]` and skipped by `npx task test-short`, which is
what the pre-push hook and CI run. Run the Docker ones locally with Docker Desktop started.

### Research flow

When a piece of work needs research first, commit the findings to `docs/research/<topic>.md`,
capture the settled outcome as an ADR in `docs/adr/`, then close the issue. Never leave research
only in an issue body.

### Secrets

Never in git-tracked files. Config holds credential references (`env:`, `file:`,
`user-secrets:`), never values; see `nightshift.yml` and
`docs/adr/0004-pluggable-agent-adapters-and-credential-references.md`. Local values go in `.env`
or the user-secrets store, both untracked. Never print a credential in logs, errors or test
output.

### External repos

None yet. The GitHub repo for Nightshift has not been created, and Nightshift has not been
pointed at any repo.

### Slash commands

Three Claude Code commands live in `.claude/commands/`:

- `/project-tour`: a guided tour of the repo in eleven stops. Takes a stop number, or shows the menu. It
  answers from `docs/` and the root docs, and runs no command other than read-only `git show` and
  `git log`.
- `/update-docs`: reads recent commits and suggests which docs to update, using the table in
  `CONTRIBUTING.md#keeping-the-docs-true`. It edits only after you approve.
- `/check-docs-drift`: checks the docs against the code (not the deployed stack) and reports drift.

### Docs come with the change

Update the docs that `CONTRIBUTING.md#keeping-the-docs-true` names for the code area you changed, in the
same commit. A changed doc section also means checking the FAQ entries and tour stops that cite it.

### CLAUDE.md

`CLAUDE.md` contains only `@AGENTS.md`, so Claude Code reads these conventions and nobody keeps two copies.
Edit `AGENTS.md`, not `CLAUDE.md`.
