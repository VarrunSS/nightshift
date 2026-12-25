#!/usr/bin/env bash
# Checks that this machine can build and test Nightshift. Prints one line per check and exits
# non-zero if a required one fails. It only checks: it never installs, starts, pulls or writes
# anything, and never prints a secret.
#
# usage: bash scripts/doctor.sh   (or `npx task doctor`)
#
# FAIL means `task build` or `task test` cannot work. WARN means something optional is missing:
# Docker (and its compose plugin) is needed only for the Docker-backed tests, the workbench and the
# stack (`task stack-up`, `task stack-check`), and gh and
# gitleaks only for opening PRs and scanning for secrets.
#
# To add a check, write a check_* function that calls ok, warn, fail or skip for each thing it
# checks, with the fix in the message, and add it to CHECKS at the bottom.
set -euo pipefail
cd "$(dirname "$0")/.."

readonly TIMEOUT="${DOCTOR_TIMEOUT:-10}"
readonly NODE_MIN=24
readonly DOTNET_MIN=10
failures=0

ok()   { printf 'OK    %s\n' "$*"; }
warn() { printf 'WARN  %s\n' "$*"; }
fail() { printf 'FAIL  %s\n' "$*"; failures=$((failures + 1)); }
skip() { printf 'SKIP  %s\n' "$*"; }
has()  { command -v "$1" >/dev/null 2>&1; }

# The leading number of a version string such as "v24.1.0" or "10.0.402".
major() { local v="${1#v}"; printf '%s' "${v%%.*}"; }

# Run a command with a time limit. Without timeout(1) (stock macOS) it runs without one.
limited() {
  if has timeout; then timeout "$TIMEOUT" "$@"; else "$@"; fi
}

check_dotnet() {
  local v
  if ! has dotnet; then
    fail "dotnet: not installed (install the .NET $DOTNET_MIN SDK: https://dot.net)"
  elif ! v="$(dotnet --version 2>/dev/null)"; then
    fail "dotnet: on PATH but does not run (reinstall the .NET $DOTNET_MIN SDK)"
  elif [ "$(major "$v")" -lt "$DOTNET_MIN" ] 2>/dev/null; then
    fail "dotnet: SDK $v, need $DOTNET_MIN or later (install the .NET $DOTNET_MIN SDK: https://dot.net)"
  else
    ok "dotnet: SDK $v"
  fi
}

check_node() {
  local v
  if ! has node; then
    fail "node: not installed (install Node $NODE_MIN or later: https://nodejs.org)"
  elif ! v="$(node --version 2>/dev/null)"; then
    fail "node: on PATH but does not run (reinstall Node $NODE_MIN or later)"
  elif [ "$(major "$v")" -lt "$NODE_MIN" ] 2>/dev/null; then
    fail "node: $v, need $NODE_MIN or later (install Node $NODE_MIN or later: https://nodejs.org)"
  else
    ok "node: $v"
  fi
}

check_npm() {
  if has npm; then ok "npm: $(npm --version 2>/dev/null || echo installed)"; else fail "npm: not installed (it comes with Node: https://nodejs.org)"; fi
}

check_git() {
  if has git; then ok "git: $(git --version | sed 's/^git version //')"; else fail "git: not installed (https://git-scm.com)"; fi
}

# The repo's tools (task, lefthook) are pinned in the root package.json and installed by npm ci.
check_root_modules() {
  if [ -d node_modules/@go-task ] && [ -d node_modules/lefthook ]; then
    ok "node_modules: repo tools installed"
  else
    fail "node_modules: repo tools missing (run: npm ci)"
  fi
}

check_docker() {
  if ! has docker; then
    warn "docker: not installed (needed only for the Docker-backed tests and the workbench; install Docker Desktop)"
  elif ! limited docker info >/dev/null 2>&1; then
    warn "docker: daemon not reachable within ${TIMEOUT}s (start Docker Desktop; \`task test-short\` does not need it)"
  else
    ok "docker: daemon reachable"
  fi
}

# The stack (deploy/compose.yaml) and its topology test need the compose plugin; the plugin does not need the daemon to be up.
check_compose() {
  local v
  if ! has docker; then
    warn "docker compose: docker is not installed (needed by \`task stack-up\` and \`task stack-check\`; install Docker Desktop)"
  elif ! v="$(limited docker compose version --short 2>/dev/null)"; then
    warn "docker compose: plugin not available (needed by \`task stack-up\` and \`task stack-check\`; update Docker Desktop or install the compose plugin)"
  else
    ok "docker compose: $v"
  fi
}

check_gh() {
  if ! has gh; then
    warn "gh: not installed (needed to work with issues and PRs: https://cli.github.com)"
  elif ! gh auth token >/dev/null 2>&1; then
    warn "gh: not signed in (run: gh auth login)"
  else
    ok "gh: installed, signed in"
  fi
}

check_gitleaks() {
  if has gitleaks; then
    ok "gitleaks: installed"
  else
    warn "gitleaks: not installed (it scans for secrets and the Gatekeeper will need it: https://github.com/gitleaks/gitleaks)"
  fi
}

CHECKS=(
  check_dotnet
  check_node
  check_npm
  check_git
  check_root_modules
  check_docker
  check_compose
  check_gh
  check_gitleaks
)

for check in "${CHECKS[@]}"; do "$check"; done

if [ "$failures" -gt 0 ]; then
  echo "doctor: $failures check(s) failed"
  exit 1
fi
echo "doctor: ready"
