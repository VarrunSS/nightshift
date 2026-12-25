# The Nightshift Api: the webhook listener (8081) and the dashboard listener (8080), see docs/design.md.
#
# Build from the repository root (the context is trimmed by images/api/Dockerfile.dockerignore):
#   docker build -f images/api/Dockerfile -t nightshift-api:local .
#
# Base images are pinned by digest (the multi-arch index digest from `docker buildx imagetools
# inspect <image>`); bump the tag and the digest together. There is no `# syntax=` line on purpose,
# because it would pull an unpinned frontend image.
ARG NODE_IMAGE=node:24-alpine
ARG NODE_DIGEST=sha256:da569d43a16b0fb87cfd57abdbf55e8bf7175a19683ebca4328bbddb68061a4c
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG DOTNET_SDK_DIGEST=sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff
ARG ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0
ARG ASPNET_DIGEST=sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5

# The dashboard: the Angular app is built here and served by the Api from /app/dashboard (dashboard listener only).
FROM ${NODE_IMAGE}@${NODE_DIGEST} AS dashboard
WORKDIR /dashboard
COPY dashboard/package.json dashboard/package-lock.json ./
RUN npm ci --ignore-scripts --no-audit --no-fund
COPY dashboard/angular.json dashboard/tsconfig.json dashboard/tsconfig.app.json ./
COPY dashboard/public ./public
COPY dashboard/src ./src
RUN npx ng build

FROM ${DOTNET_SDK_IMAGE}@${DOTNET_SDK_DIGEST} AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORKDIR /repo
COPY Directory.Build.props ./
COPY src ./src
RUN dotnet publish src/Nightshift.Api/Nightshift.Api.csproj -c Release -o /out -p:UseAppHost=false

FROM ${ASPNET_IMAGE}@${ASPNET_DIGEST} AS final
COPY --from=build /out /app
COPY --from=dashboard /dashboard/dist/dashboard/browser /app/dashboard

# Nothing here writes outside /tmp, so the root filesystem can be read-only. The two ports come from
# Api__DashboardPort and Api__WebhookPort (8080 and 8081 by default) and Api__BindAddress; compose sets
# the bind address to 0.0.0.0 inside the container and publishes each port on the host's loopback only.
# The aspnet image's own ASPNETCORE_HTTP_PORTS is emptied so only the Api's two listeners exist.
# Without Api__DashboardDir the Api serves no pages; it must name the folder copied from the dashboard stage above.
ENV ASPNETCORE_HTTP_PORTS= \
    Api__DashboardDir=/app/dashboard \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    HOME=/tmp
WORKDIR /app
USER 1654:1654
EXPOSE 8080 8081
ENTRYPOINT ["dotnet", "Nightshift.Api.dll"]
