# The Nightshift Dispatcher: claims shifts, clones with the GitHub read token, runs the workbench
# through the Docker API and hands the result to the Gatekeeper (ADR 0003). It needs git to clone and
# has no Docker CLI: it talks to the Docker API over HTTP, through the socket proxy (deploy/compose.yaml).
#
# Build from the repository root (the context is trimmed by images/dispatcher/Dockerfile.dockerignore):
#   docker build -f images/dispatcher/Dockerfile -t nightshift-dispatcher:local .
#
# Base images are pinned by digest (the multi-arch index digest from `docker buildx imagetools
# inspect <image>`); bump the tag and the digest together. There is no `# syntax=` line on purpose,
# because it would pull an unpinned frontend image.
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG DOTNET_SDK_DIGEST=sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/runtime:10.0
ARG DOTNET_RUNTIME_DIGEST=sha256:116e9caba2b281671b9157a5ca8d1171ec0868b5cd00272500ab13a6dc384a48

FROM ${DOTNET_SDK_IMAGE}@${DOTNET_SDK_DIGEST} AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORKDIR /repo
COPY Directory.Build.props ./
COPY src ./src
RUN dotnet publish src/Nightshift.Dispatcher/Nightshift.Dispatcher.csproj -c Release -o /out -p:UseAppHost=false

FROM ${DOTNET_RUNTIME_IMAGE}@${DOTNET_RUNTIME_DIGEST} AS final
RUN apt-get update \
 && apt-get install -y --no-install-recommends git \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir -p /data/tmp \
 && chown -R 1654:1654 /data
COPY --from=build /out /app

# Nothing here writes outside /tmp and /data, so the root filesystem can be read-only. nightshift.yml
# is mounted read-only at the path below (compose); transcripts go on the /data volume, and so do the clones (TMPDIR), because a repo can be larger than the memory-backed /tmp.
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    HOME=/tmp \
    TMPDIR=/data/tmp \
    Dispatcher__ConfigPath=/etc/nightshift/nightshift.yml \
    Dispatcher__DataDir=/data
WORKDIR /app
USER 1654:1654
ENTRYPOINT ["dotnet", "Nightshift.Dispatcher.dll"]
