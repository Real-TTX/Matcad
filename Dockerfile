# syntax=docker/dockerfile:1

# Multi-arch note: the .NET build stage runs on the native BUILD platform
# ($BUILDPLATFORM) and cross-compiles for the target architecture ($TARGETARCH).
# So building linux/amd64 + linux/arm64 needs no QEMU emulation and stays fast.
# Only COPY/ENV run in the target-arch runtime stage.
# The Caddyfile import asks the running Caddy to adapt (its admin API's /adapt),
# so this image carries no Caddy binary.

# ---- Build stage (cross-publishes for $TARGETARCH) ----
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG VERSION=0.0.0-local
ARG TARGETARCH
WORKDIR /src
COPY src/Matcad/Matcad.csproj src/Matcad/
# Map Docker's TARGETARCH (amd64/arm64) to the .NET arch id (x64/arm64).
RUN a=x64; [ "$TARGETARCH" = "arm64" ] && a=arm64; \
    dotnet restore src/Matcad/Matcad.csproj -a $a
COPY src/ src/
RUN a=x64; [ "$TARGETARCH" = "arm64" ] && a=arm64; \
    dotnet publish src/Matcad/Matcad.csproj -c Release -o /app -a $a \
      --no-restore -p:InformationalVersion=${VERSION}

# ---- Runtime stage (target architecture) ----
# Chiseled: only the .NET runtime and what it needs (no shell, no package manager; Matcad runs with InvariantGlobalization).
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS runtime
WORKDIR /app
COPY --from=build /app ./
# The chiseled image runs as "app" (UID 1654) by default; Matcad stays root as before: the existing volumes (/data) and the
# Docker socket of the discovery are owned by root.
USER 0
# Data volume holds the SQLite database + JSON configs.
VOLUME ["/data"]
EXPOSE 4433
ENV ASPNETCORE_ENVIRONMENT=Production
# The app listens on 4433 itself (Matcad__Port); the base image's 8080 would only log an "overriding address" warning.
ENV ASPNETCORE_HTTP_PORTS=
# No inotify: on a host with many containers its limit (128 instances per user) made pages answer 500, and the files of an image never change.
ENV DOTNET_USE_POLLING_FILE_WATCHER=1
ENV DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=false
# The image has no curl: the app asks its own /api/health (200 for ok and degraded, 503 for down; an unreachable Caddy
# is degraded, so Matcad is not restarted for it). /healthz stays the plain reachability probe (browser banner, offline page).
HEALTHCHECK --interval=30s --timeout=8s --start-period=30s --retries=3 CMD ["dotnet", "Matcad.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "Matcad.dll"]
