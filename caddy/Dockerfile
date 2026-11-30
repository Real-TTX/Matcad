# syntax=docker/dockerfile:1

# Build a custom Caddy with DNS provider modules. The module list is a single
# source of truth in .env (CADDY_DNS_MODULES); add providers there and rebuild.
# Always compiled in, whatever the DNS list (CADDY_FIXED_MODULES), pinned because
# Matcad writes their JSON: caddy-l4, the layer4 listener wrapper of the TLS
# passthrough routes (a TLS connection handed on raw by its server name, without
# terminating it), and caddy-maxmind-geolocation, the matcher of the region block
# of the routes (v1.0.2 is a broken tag: never use it).
# The Caddy version is pinned by the images (xcaddy builds the builder's version);
# update both tags together.
#
# The builder runs on the native BUILD platform and cross-compiles for the target
# architecture (Go cross-compiles via GOOS/GOARCH), so multi-arch builds
# (linux/amd64 + linux/arm64) stay fast with no QEMU emulation.
FROM --platform=$BUILDPLATFORM caddy:2.11.9-builder AS builder
ARG CADDY_DNS_MODULES="github.com/caddy-dns/netcup"
ARG CADDY_FIXED_MODULES="github.com/mholt/caddy-l4@v0.1.3 github.com/porech/caddy-maxmind-geolocation@v1.0.3"
ARG TARGETOS
ARG TARGETARCH
RUN set -eu; export GOOS="${TARGETOS:-linux}" GOARCH="${TARGETARCH:-amd64}"; \
    args=""; for m in $CADDY_FIXED_MODULES $CADDY_DNS_MODULES; do args="$args --with $m"; done; \
    eval "xcaddy build $args"

FROM caddy:2.11.9
COPY --from=builder /usr/bin/caddy /usr/bin/caddy
# Bootstrap config: enable the admin API so Matcad can push config at runtime.
COPY Caddyfile /etc/caddy/Caddyfile
