# syntax=docker/dockerfile:1
#
# The Nightshift workbench: the container the agent host and the Claude Code CLI run in.
#
# Build from the repository root with images/workbench/build.sh (it compiles the agent host first, builds this
# file and prints the local image id as nightshift-workbench@sha256:<id>), or by hand:
#   npm --prefix agent-host run build
#   docker build -f images/workbench/Dockerfile -t nightshift-workbench:local .
# The build context is the repository root, trimmed by images/workbench/Dockerfile.dockerignore so
# only agent-host/dist and this directory are sent.
#
# The hardening floor (read-only root, dropped capabilities, tmpfs writable areas, limits) is applied
# at `docker run` / create time by the Dispatcher's HardeningPolicy, not here. This image is built so
# that it works under that floor: nothing in it needs to write outside /tmp and /workspace.

# Pinned by digest so a moved tag cannot change what runs. Bump the tag and the digest together; the
# digest is the multi-arch index digest from `docker buildx imagetools inspect node:24-bookworm-slim`.
ARG NODE_IMAGE=node:24-bookworm-slim
ARG NODE_DIGEST=sha256:f3690d9da7fcdea20facb2f14f08cbd0f6e442164d8b4bae44f11e850597b48f
ARG CLAUDE_CODE_VERSION=2.1.333

# ---------------------------------------------------------------------------------------------
# Stage 1: install the Claude Code CLI. npm and its cache stay in this stage; only the installed
# package is copied forward.
FROM ${NODE_IMAGE}@${NODE_DIGEST} AS claude
ARG CLAUDE_CODE_VERSION
ENV NPM_CONFIG_UPDATE_NOTIFIER=false NPM_CONFIG_FUND=false NPM_CONFIG_AUDIT=false
RUN npm install -g "@anthropic-ai/claude-code@${CLAUDE_CODE_VERSION}" \
 && claude --version

# ---------------------------------------------------------------------------------------------
# Stage 2: render the managed settings from the agent host's own code, so the policy in the image
# cannot drift from agent-host/src/guard/settings.ts. The committed images/workbench/managed-settings.json
# must equal the rendering; the build fails if it does not (regenerate it with the command below).
FROM ${NODE_IMAGE}@${NODE_DIGEST} AS policy
COPY agent-host/dist /opt/nightshift/agent-host/dist
COPY agent-host/package.json /opt/nightshift/agent-host/package.json
COPY images/workbench/managed-settings.json /tmp/committed.json
RUN node --input-type=module -e '\
import { renderSessionSettingsJson } from "/opt/nightshift/agent-host/dist/guard/settings.js"; \
import { readFileSync } from "node:fs"; \
const rendered = JSON.parse(renderSessionSettingsJson("/opt/nightshift/agent-host/dist/guard/guard-hook.js")); \
const committed = JSON.parse(readFileSync("/tmp/committed.json", "utf8")); \
delete committed.allowManagedHooksOnly; \
if (JSON.stringify(rendered) !== JSON.stringify(committed)) { console.error("managed-settings.json is out of date with guard/settings.ts"); process.exit(1); }'

# ---------------------------------------------------------------------------------------------
# Stage 3: the runtime image.
FROM ${NODE_IMAGE}@${NODE_DIGEST}

# git runs the repository's hooks and builds the bundle; bash runs those hooks; ca-certificates lets
# the CLI verify TLS to the model API. --no-install-recommends keeps out ssh, perl extras and the like.
RUN apt-get update \
 && apt-get install -y --no-install-recommends git bash ca-certificates \
 && rm -rf /var/lib/apt/lists/*

# Claude Code, copied from stage 1 (package files only, no npm cache).
COPY --from=claude /usr/local/lib/node_modules/@anthropic-ai /usr/local/lib/node_modules/@anthropic-ai
RUN ln -s /usr/local/lib/node_modules/@anthropic-ai/claude-code/bin/claude.exe /usr/local/bin/claude \
 || ln -s /usr/local/lib/node_modules/@anthropic-ai/claude-code/cli.js /usr/local/bin/claude

# Non-root with a numeric uid/gid that matches no host user and is not 0 or the stock `node` 1000. The
# shell is nologin and there is no home directory in the image: HOME is a tmpfs under /workspace that
# the Dispatcher mounts per shift, because the root filesystem is read-only.
RUN groupadd --gid 20001 workbench \
 && useradd --uid 20001 --gid 20001 --no-create-home --home-dir /workspace/home --shell /usr/sbin/nologin workbench

# The agent host and the guard hook. Root-owned, read-only to uid 20001 (and the whole root
# filesystem is mounted read-only at run time).
COPY --chown=root:root agent-host/dist /opt/nightshift/agent-host/dist
COPY --chown=root:root agent-host/package.json /opt/nightshift/agent-host/package.json

# Managed settings: the policy the agent cannot override. Claude Code reads this fixed path as the
# highest-precedence settings source, above user, project and local settings and above --settings.
# Root-owned and 0644 so uid 20001 can read it but not change it.
#
# The directory is created first because --chmod on COPY also applies to the directories COPY creates:
# a first attempt left /etc/claude-code at 0644 (no execute bit), unreadable even for the file inside.
RUN mkdir -p /etc/claude-code && chmod 0755 /etc/claude-code
COPY --from=policy --chown=root:root --chmod=0644 /tmp/committed.json /etc/claude-code/managed-settings.json

# The two mount points the Docker sandbox uses (src/Nightshift.Sandbox/Docker). /etc/nightshift is the input volume:
# root-owned and mounted read-only, with input.json and the bare clone uploaded into it before the container starts.
# /out is the output volume: owned by the workbench user so the agent host can write its result there. Docker copies this
# ownership into a new empty volume on first mount, and the sandbox also uploads an owned root entry, so an image that
# forgets this directory still works. Both are volumes, not tmpfs: /out has to survive the container stopping.
RUN mkdir -p /etc/nightshift /out  && chmod 0755 /etc/nightshift  && chown 20001:20001 /out  && chmod 0755 /out

# No state is baked in under /workspace or /tmp: both are tmpfs mounts at run time and start empty.
WORKDIR /workspace
USER 20001:20001
ENV HOME=/workspace/home \
    NODE_ENV=production \
    DISABLE_AUTOUPDATER=1 \
    DISABLE_TELEMETRY=1

# The entrypoint is the agent host. The sandbox sets NIGHTSHIFT_MODE=sandbox, so it clones /etc/nightshift/repo.git into
# /workspace/repo, runs the shift and writes result.json, shift.bundle and the transcript to /out.
ENTRYPOINT ["node", "/opt/nightshift/agent-host/dist/main.js"]
