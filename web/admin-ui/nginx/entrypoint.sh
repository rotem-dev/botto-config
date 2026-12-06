#!/bin/sh
# Renders config.json and the nginx server from environment variables into /tmp, then runs the command (nginx).
# Nothing here is a secret. A missing or unusable value stops the container with a message.
set -eu

fail() { echo "admin-ui: $1" >&2; exit 1; }

# require NAME PATTERN: the value must be set and match the whole extended regular expression. The patterns leave out
# quotes, spaces, semicolons, braces and "$", so a value cannot change the meaning of config.json or the nginx files.
require() {
  eval "value=\${$1:-}"
  [ -n "$value" ] || fail "$1 is not set."
  [ "$(printf '%s' "$value" | wc -l)" -eq 0 ] && printf '%s' "$value" | grep -Eqx "$2" || fail "$1 has characters that are not allowed."
}

UI_API_UPSTREAM="${UI_API_UPSTREAM:-api:8080}"
if [ -z "${UI_DNS_RESOLVER:-}" ]; then
  UI_DNS_RESOLVER="$(awk '$1 == "nameserver" { print ($2 ~ /:/) ? "[" $2 "]" : $2; exit }' /etc/resolv.conf)"
fi

# Instead of the address and the realm, one issuer address (<address>/realms/<realm>) can be given: local Compose passes the
# same value to the API (Authentication__Authority), so the two cannot disagree.
if [ -n "${UI_KEYCLOAK_AUTHORITY:-}" ]; then
  [ -z "${UI_KEYCLOAK_URL:-}${UI_KEYCLOAK_REALM:-}" ] || fail "set UI_KEYCLOAK_AUTHORITY or UI_KEYCLOAK_URL with UI_KEYCLOAK_REALM, not both."
  require UI_KEYCLOAK_AUTHORITY 'https?://[A-Za-z0-9.-]+(:[0-9]+)?(/[A-Za-z0-9._~/-]*)?/realms/[A-Za-z0-9._-]+/?'
  authority="${UI_KEYCLOAK_AUTHORITY%/}"
  UI_KEYCLOAK_URL="${authority%/realms/*}"
  UI_KEYCLOAK_REALM="${authority##*/realms/}"
fi

require UI_ENVIRONMENT_NAME '[A-Za-z0-9._-]+'
require UI_ENVIRONMENT_KIND '[A-Za-z]+'
require UI_KEYCLOAK_URL 'https?://[A-Za-z0-9.-]+(:[0-9]+)?(/[A-Za-z0-9._~/-]*)?'
require UI_KEYCLOAK_REALM '[A-Za-z0-9._-]+'
require UI_KEYCLOAK_CLIENT_ID '[A-Za-z0-9._-]+'
require UI_API_UPSTREAM '[A-Za-z0-9._-]+(:[0-9]+)?'
require UI_DNS_RESOLVER '[]0-9A-Fa-f.:[]+'

# The origin (scheme, host, port) of Keycloak: the only other address the page may call or send a form to.
UI_KEYCLOAK_ORIGIN="$(printf '%s' "$UI_KEYCLOAK_URL" | sed -E 's#^(https?://[^/]+).*#\1#')"
# Hashes of the style elements the libraries add at run time, written by the image build (scripts/csp-style-hashes.mjs).
UI_CSP_STYLE_HASHES=""
for hash in $(cat /etc/admin-ui/csp-style-hashes); do UI_CSP_STYLE_HASHES="$UI_CSP_STYLE_HASHES '$hash'"; done

export UI_API_UPSTREAM UI_DNS_RESOLVER UI_KEYCLOAK_ORIGIN UI_CSP_STYLE_HASHES

out=/tmp/admin-ui
mkdir -p "$out/www"
cat > "$out/www/config.json" <<JSON
{
  "environmentName": "$UI_ENVIRONMENT_NAME",
  "environmentKind": "$UI_ENVIRONMENT_KIND",
  "keycloakUrl": "$UI_KEYCLOAK_URL",
  "realm": "$UI_KEYCLOAK_REALM",
  "clientId": "$UI_KEYCLOAK_CLIENT_ID"
}
JSON
# Only the named variables are replaced; nginx's own $variables stay.
envsubst '${UI_API_UPSTREAM} ${UI_DNS_RESOLVER}' < /etc/admin-ui/server.conf.template > "$out/server.conf"
envsubst '${UI_KEYCLOAK_ORIGIN} ${UI_CSP_STYLE_HASHES}' < /etc/admin-ui/headers.conf.template > "$out/headers.conf"

exec "$@"
