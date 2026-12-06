# syntax=docker/dockerfile:1
# Configuration admin UI image (ADR-0005): static files on unprivileged nginx, /v1/admin/ proxied to the API, so one web address and no CORS.
# Build context: repository root (the type check reads openapi/examples):
#   docker build -f web/admin-ui/Dockerfile -t configuration-admin-ui:local .
# One image for every environment: the settings come from environment variables at start (nginx/entrypoint.sh).
# Base images are pinned to an exact version and digest. How to update them: deploy/README.md, "Base image updates".
FROM node:24.23.0-alpine3.24@sha256:da569d43a16b0fb87cfd57abdbf55e8bf7175a19683ebca4328bbddb68061a4c AS build
WORKDIR /src/web/admin-ui

# Restore first, so the layer is cached until a dependency changes.
COPY web/admin-ui/package.json web/admin-ui/package-lock.json ./
RUN npm ci --no-audit --no-fund

COPY openapi/examples/ /src/openapi/examples/
COPY web/admin-ui/ ./
# No source maps (Vite default): the browser needs none, and they are not shipped. The example config is not a runtime file.
RUN npm run build \
    && node scripts/csp-style-hashes.mjs > /src/csp-style-hashes \
    && rm dist/config.example.json \
    && test -z "$(find dist -name '*.map' -o -name 'config.json')"

FROM nginxinc/nginx-unprivileged:1.30.6-alpine3.24@sha256:f5116ed4606f3eb015dd4a8e28cb9b351476dc0ad4bc6e9f93b19cec130cdf03 AS final
# The base image's welcome and 50x pages are not part of this UI.
USER root
RUN rm -f /usr/share/nginx/html/*
COPY --from=build /src/web/admin-ui/dist/ /usr/share/nginx/html/
COPY --from=build /src/csp-style-hashes /etc/admin-ui/csp-style-hashes
COPY web/admin-ui/nginx/default.conf /etc/nginx/conf.d/default.conf
COPY web/admin-ui/nginx/server.conf.template web/admin-ui/nginx/headers.conf.template /etc/admin-ui/
COPY --chmod=0755 web/admin-ui/nginx/entrypoint.sh /usr/local/bin/admin-ui-entrypoint.sh

# Non-root: user "nginx" of the base image. Numeric USER lets Kubernetes verify runAsNonRoot.
USER 101:101
EXPOSE 8080
# Renders the settings into /tmp (the only path that must be writable; the root filesystem may be read-only), then starts nginx.
# The base image's /docker-entrypoint.sh is not used.
ENTRYPOINT ["/usr/local/bin/admin-ui-entrypoint.sh"]
CMD ["nginx", "-g", "daemon off;"]
