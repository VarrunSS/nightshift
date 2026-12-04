# The Nightshift Api. A placeholder until its slice lands: it answers /livez and nothing else.
#
# Build from the repository root (the context is trimmed by images/api/Dockerfile.dockerignore):
#   docker build -f images/api/Dockerfile -t nightshift-api:local .
#
# Base images are pinned by digest (the multi-arch index digest from `docker buildx imagetools
# inspect <image>`); bump the tag and the digest together. There is no `# syntax=` line on purpose,
# because it would pull an unpinned frontend image.
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG DOTNET_SDK_DIGEST=sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff
ARG ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0
ARG ASPNET_DIGEST=sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5

FROM ${DOTNET_SDK_IMAGE}@${DOTNET_SDK_DIGEST} AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORKDIR /repo
COPY Directory.Build.props ./
COPY src ./src
RUN dotnet publish src/Nightshift.Api/Nightshift.Api.csproj -c Release -o /out -p:UseAppHost=false

FROM ${ASPNET_IMAGE}@${ASPNET_DIGEST} AS final
COPY --from=build /out /app

# Nothing here writes outside /tmp, so the root filesystem can be read-only. It listens on all
# interfaces of its container; compose publishes it on the host's loopback only.
ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    HOME=/tmp
WORKDIR /app
USER 1654:1654
EXPOSE 8080
ENTRYPOINT ["dotnet", "Nightshift.Api.dll"]
