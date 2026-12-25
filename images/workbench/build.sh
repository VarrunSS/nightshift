#!/usr/bin/env bash
# Builds the workbench image locally and prints the reference to put in nightshift.yml.
#
#   bash images/workbench/build.sh [tag]        (default tag: nightshift-workbench:local)
#
# It compiles the agent host (npm --prefix agent-host run build), then runs docker build from the repository root with
# images/workbench/Dockerfile. The last line of output is `nightshift-workbench@sha256:<id>`: the LOCAL image id, which
# Docker accepts as a digest reference for an image on this machine. It is not a registry digest, and nothing is pushed.
# Publishing the image to a registry and pinning its registry digest is a separate, later step.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
tag="${1:-nightshift-workbench:local}"

cd "$root"
npm --prefix agent-host run build >&2
# No provenance record: it holds the build time, so the id would change on every build, even a fully cached one, and the
# id already pinned in nightshift.yml would stop existing.
docker build --provenance=false -f images/workbench/Dockerfile -t "$tag" . >&2

id="$(docker image inspect --format '{{.Id}}' "$tag")"
case "$id" in
  sha256:*) ;;
  *) echo "unexpected image id: $id" >&2; exit 1 ;;
esac
echo "nightshift-workbench@${id}"
