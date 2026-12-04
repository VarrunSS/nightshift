# The Nightshift Gatekeeper: the only holder of the GitHub write token (ADR 0003). It needs git, to
# clone and push, and gitleaks, to scan, so it is the one image here that carries both.
#
# Build from the repository root (the context is trimmed by images/gatekeeper/Dockerfile.dockerignore):
#   docker build -f images/gatekeeper/Dockerfile -t nightshift-gatekeeper:local .
# `npx task stack-build` builds it with the other two.
#
# Every base image is pinned by digest, the multi-arch index digest from `docker buildx imagetools
# inspect <image>`. Bump the tag and the digest together. There is no `# syntax=` line on purpose: it
# would pull an unpinned frontend image, and the Dockerfile builder bundled with Docker supports what
# is used here (ADD --checksum).
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG DOTNET_SDK_DIGEST=sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff
ARG ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0
ARG ASPNET_DIGEST=sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5

# gitleaks, pinned by version and by the SHA256 of the release archive. The checksums come from the
# release's own gitleaks_<version>_checksums.txt, https://github.com/gitleaks/gitleaks/releases/tag/v8.30.1,
# and were checked against archives downloaded separately. When you bump the version, bump
# Gatekeeper:MinGitleaksVersion (src/Nightshift.Gatekeeper/GatekeeperOptions.cs) with it.
ARG TARGETARCH
ARG GITLEAKS_VERSION=8.30.1
ARG GITLEAKS_SHA256_X64=551f6fc83ea457d62a0d98237cbad105af8d557003051f41f3e7ca7b3f2470eb
ARG GITLEAKS_SHA256_ARM64=e4a487ee7ccd7d3a7f7ec08657610aa3606637dab924210b3aee62570fb4b080

# ---------------------------------------------------------------------------------------------
# Stage 1: download and verify gitleaks. ADD --checksum makes the build fail if the archive's
# SHA256 is not the pinned one, so a swapped release asset never reaches the image.
FROM ${DOTNET_SDK_IMAGE}@${DOTNET_SDK_DIGEST} AS gitleaks-amd64
ARG GITLEAKS_VERSION
ARG GITLEAKS_SHA256_X64
ADD --checksum=sha256:${GITLEAKS_SHA256_X64} \
    https://github.com/gitleaks/gitleaks/releases/download/v${GITLEAKS_VERSION}/gitleaks_${GITLEAKS_VERSION}_linux_x64.tar.gz \
    /tmp/gitleaks.tar.gz

FROM ${DOTNET_SDK_IMAGE}@${DOTNET_SDK_DIGEST} AS gitleaks-arm64
ARG GITLEAKS_VERSION
ARG GITLEAKS_SHA256_ARM64
ADD --checksum=sha256:${GITLEAKS_SHA256_ARM64} \
    https://github.com/gitleaks/gitleaks/releases/download/v${GITLEAKS_VERSION}/gitleaks_${GITLEAKS_VERSION}_linux_arm64.tar.gz \
    /tmp/gitleaks.tar.gz

FROM gitleaks-${TARGETARCH} AS gitleaks
RUN mkdir /out \
 && tar -xzf /tmp/gitleaks.tar.gz -C /out gitleaks \
 && chmod 0755 /out/gitleaks

# ---------------------------------------------------------------------------------------------
# Stage 2: publish. The SDK stays here; the runtime image gets only the published output.
FROM ${DOTNET_SDK_IMAGE}@${DOTNET_SDK_DIGEST} AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORKDIR /repo
COPY Directory.Build.props ./
COPY src ./src
RUN dotnet publish src/Nightshift.Gatekeeper/Nightshift.Gatekeeper.csproj -c Release -o /out -p:UseAppHost=false

# ---------------------------------------------------------------------------------------------
# Stage 3: the runtime image. git for the clone and push, gitleaks for the scan, the app, nothing else.
FROM ${ASPNET_IMAGE}@${ASPNET_DIGEST} AS final
RUN apt-get update \
 && apt-get install -y --no-install-recommends git \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir -p /data \
 && chown 1654:1654 /data
COPY --from=gitleaks /out/gitleaks /usr/local/bin/gitleaks
COPY --from=build /out /app

# Nothing here writes outside /tmp and /data, so the root filesystem can be read-only. The service
# listens on all interfaces of its container; compose publishes no port, and only the `gate`
# network reaches it. Scratch clones go on the /data volume (a clone can be large; /tmp is memory).
ENV ASPNETCORE_URLS=http://0.0.0.0:7171 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    HOME=/tmp \
    Gatekeeper__DataDir=/data \
    Gatekeeper__WorkRoot=/data/work
WORKDIR /app
USER 1654:1654
EXPOSE 7171
ENTRYPOINT ["dotnet", "Nightshift.Gatekeeper.dll"]
