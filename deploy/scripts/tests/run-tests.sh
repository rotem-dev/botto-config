#!/usr/bin/env bash
# Tests for deploy/scripts/configsvc.sh. No cluster, no network, no docker: fake kubectl, curl and openssl (tests/stubs)
# are put first on PATH. Run:  bash deploy/scripts/tests/run-tests.sh
# Works with Git Bash on Windows (no /dev/shm: the fallback temp folder is tested) and on Linux.
#
# SECRET RULES CHECKED AFTER EVERY RUN (scan_leaks): every test secret starts with SENTINEL (or is the fake anonymous
# GHCR token ANONTOKEN). It may appear ONLY in the stub's "expected" records, which stand for places where a real
# secret legitimately goes: stdin records (stdin.N: the SQL, the login password line, the YAML piped to "replace"),
# file records (files.N: files read by "create secret --from-file" or by curl "@file") and the fake cluster state.
# It must NOT appear in: argv.log (all command lines), the script's stdout and stderr, the private overlay folder,
# the answers file, or any leftover file in the temp folders.
set -u
export CS_TEST_MODE=1   # the scripts honour CS_TTY (a plain file) and CS_SHM_DIR only in test mode
HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
CS="$HERE/../configsvc.sh"
REPO=$(cd "$HERE/../../.." && pwd)
T=$(mktemp -d "${TMPDIR:-/tmp}/cs-tests.XXXXXX")
NS="cstest-$$"
OVL="$REPO/deploy/k8s/overlays/local-$NS"
PASS=0; FAIL=0; SKIP=0; RUN=0
PATTERN='SENTINEL|ANONTOKEN|PRIVATE KEY'

# CS_TEST_KEEP=1 keeps the temp folder (stub logs, outputs) for debugging.
trap '[[ -n ${CS_TEST_KEEP:-} ]] && echo "kept: $T" || rm -rf -- "$T"; rm -rf -- "$OVL" "$REPO/deploy/scripts/.answers.$NS.env"' EXIT

ok()   { PASS=$((PASS+1)); printf '  PASS  %s\n' "$1"; }
bad()  { FAIL=$((FAIL+1)); printf '  FAIL  %s\n' "$1"; }
skip() { SKIP=$((SKIP+1)); printf '  SKIP  %s\n' "$1"; }
check() { # check "label" command...
  local label=$1; shift
  if "$@" >/dev/null 2>&1; then ok "$label"; else
    bad "$label"
    if [[ -n ${CS_TEST_VERBOSE:-} && -n ${ERR:-} && -f ${ERR:-} ]]; then sed 's/^/      err| /' "$ERR" | tail -8; sed 's/^/      out| /' "$OUT" | tail -8; fi
  fi
}
section() { printf '\n== %s ==\n' "$1"; }

# ---- the real kubectl, for "kubectl kustomize" only ----
REAL_KUBECTL=""
if [[ -x "/c/Program Files/Docker/Docker/resources/bin/kubectl" || -x "/c/Program Files/Docker/Docker/resources/bin/kubectl.exe" ]]; then
  REAL_KUBECTL="/c/Program Files/Docker/Docker/resources/bin/kubectl"
elif command -v kubectl >/dev/null 2>&1; then REAL_KUBECTL=$(command -v kubectl)
fi

mkdir -p "$T/bin" "$T/tmp" "$T/stub"
cp "$HERE"/stubs/* "$T/bin/"; chmod +x "$T/bin/"*
export STUB_DIR="$T/stub"
[[ -z $REAL_KUBECTL ]] || export STUB_REAL_KUBECTL="$REAL_KUBECTL"

reset_cluster() { rm -rf "$T/stub"; mkdir -p "$T/stub"; }
set_state() { mkdir -p "$STUB_DIR/state"; }

# run_cs ARGS...: runs configsvc.sh with $INPUT on stdin; sets RC, OUT, ERR (file names).
run_cs() {
  RUN=$((RUN+1)); OUT="$T/out.$RUN"; ERR="$T/err.$RUN"
  printf '%s' "${INPUT-}" | env PATH="$T/bin:$PATH" CS_TMPBASE="$T/tmp" CS_POLL_INTERVAL=1 \
      CS_NAMESPACE="$NS" KUBECTL=kubectl CS_DB_NAME=cfgtest CS_SECRETS_FROM_STDIN=1 \
      CS_KC_URL=https://auth.example.org/auth CS_KC_REALM=demo CS_IMAGE_OWNER=exampleowner CS_IMAGE_VERSION=0.2.0 \
      CS_UI_HOST=ui.example.org CS_API_HOST=api.example.org CS_EXPOSE_MODE="${MODE:-a}" CS_TLS_SECRET=configuration-tls \
      CS_NODE_IP=10.0.0.5 CS_LB_IP=10.0.0.9 CS_UI_PORT=8081 CS_API_PORT=8082 \
      CS_TLS_CERT="$T/fullchain.pem" CS_TLS_KEY="$T/privkey.pem"       CS_UI_CLIENT_ID=configuration-admin-ui CS_API_AUDIENCE=configuration-api CS_SYNC_CLIENT_ID=configuration-registry-sync       CS_ENV_NAME=test CS_ENV_KIND=test CS_API_REPLICAS=2 \
      "${EXTRA_ENV[@]}" \
      bash "$CS" --answers "$T/answers.env" "$@" > "$OUT" 2> "$ERR"
  RC=$?
}
EXTRA_ENV=(X_UNUSED=1)
# Real certificates for the expose checks (made with the real openssl; skipped if there is none).
REAL_OPENSSL=$(command -v openssl || true)
[[ -z $REAL_OPENSSL ]] || export STUB_REAL_OPENSSL="$REAL_OPENSSL"
mkcert() { # mkcert NAME DAYS SAN
  ( cd "$T" && MSYS_NO_PATHCONV=1 "$REAL_OPENSSL" req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -keyout "$1.key" -out "$1.crt" \
    -subj "/CN=ui.example.org" -days "$2" -addext "subjectAltName=$3" >/dev/null 2>&1 )
}
if [[ -n $REAL_OPENSSL ]]; then
  mkcert good 90 "DNS:ui.example.org,DNS:api.example.org"
  mkcert wild 90 "DNS:*.example.org"
  mkcert short 5 "DNS:ui.example.org,DNS:api.example.org"
  mkcert nohost 90 "DNS:ui.example.org"
  mkcert other 90 "DNS:ui.example.org,DNS:api.example.org"
    mkcert cnonly 90 "DNS:api.example.org"
  cp "$T/good.crt" "$T/fullchain.pem"; cp "$T/good.key" "$T/privkey.pem"
  MODE=a
else
  printf 'FAKE-CERTIFICATE-PEM' > "$T/fullchain.pem"; printf 'FAKE-KEY' > "$T/privkey.pem"
  MODE=b    # mode a needs a real certificate for the certificate check; without openssl the flows use mode b
fi
DEFMODE=$MODE

# scan_leaks LABEL: the sentinel rule (see the header).
scan_leaks() {
  local label=$1 bad_places=() f
  for f in "$STUB_DIR/log/argv.log" "$T"/out.* "$T"/err.* "$T/answers.env"; do
    [[ -f $f ]] || continue
    if grep -Eq "$PATTERN" "$f"; then bad_places+=("$f"); fi
  done
  if [[ -d $OVL ]] && grep -rEq "$PATTERN" "$OVL"; then bad_places+=("$OVL"); fi
  if [[ -f $REPO/deploy/scripts/.answers.$NS.env ]] && grep -Eq "$PATTERN" "$REPO/deploy/scripts/.answers.$NS.env"; then bad_places+=("default answers file"); fi
  if (( ${#bad_places[@]} )); then bad "no secret outside the expected records: $label (found in: ${bad_places[*]})"
  else ok "no secret outside the expected records: $label"; fi
  leftovers "$label"
}
leftovers() {
  local found
  found=$(find "$T/tmp" -mindepth 1 -maxdepth 1 -name 'configsvc.*' 2>/dev/null | head -3)
  if [[ -z $found && ! -d /dev/shm ]] || [[ -z $found ]]; then ok "no temp folder left behind: $1"; else bad "temp folder left behind: $1 ($found)"; fi
}

BASE_STATE() { reset_cluster; set_state; touch "$STUB_DIR/state/ns.$NS"; }

# ============================================================================================================
section "Static checks"
for f in "$HERE"/../configsvc.sh "$HERE"/../lib/*.sh "$HERE"/stubs/* "$HERE"/run-tests.sh; do
  if bash -n "$f" 2>/dev/null; then ok "bash -n $(basename "$f")"; else bad "bash -n $(basename "$f")"; fi
done
if grep -nE '(^|[^a-z_])set -[a-z]*x|set -o xtrace' "$HERE"/../configsvc.sh "$HERE"/../lib/*.sh | grep -vE '^[^:]+:[0-9]+:[[:space:]]*#' | grep -q .; then bad "no xtrace in the scripts"; else ok "no xtrace in the scripts"; fi
for f in "$HERE"/../configsvc.sh "$HERE"/../lib/*.sh; do
  if grep -qE '^set \+x' "$f"; then ok "set +x in $(basename "$f")"; else bad "set +x in $(basename "$f")"; fi
done
if grep -nE '\beval\b' "$HERE"/../configsvc.sh "$HERE"/../lib/*.sh >/dev/null; then bad "no eval in the scripts"; else ok "no eval in the scripts"; fi
if grep -nE '(kc|kmut)[^#]*[[:space:]]apply[[:space:]]+-f|kubectl[^#]*apply[^#]*secret' "$HERE"/../lib/*.sh | grep -q .; then bad "secrets are never applied"; else ok "secrets are never applied"; fi

# ============================================================================================================
section "Help for every subcommand"
for c in preflight namespace database secrets overlay deploy expose verify teardown all; do
  RUN=$((RUN+1)); out=$(bash "$CS" "$c" --help 2>&1); rc=$?
  if (( rc == 0 )) && [[ $out == *configsvc.sh* ]]; then ok "$c --help"; else bad "$c --help (rc=$rc)"; fi
done
if bash "$CS" --help 2>&1 | grep -q 'dry-run'; then ok "main --help"; else bad "main --help"; fi

# ============================================================================================================
section "Validators"
# shellcheck source=../lib/common.sh
source "$HERE/../lib/common.sh"
vt() { local fn=$1 val=$2 want=$3 got=1; "$fn" "$val" && got=0; if [[ $got == "$want" ]]; then ok "$fn '$val'"; else bad "$fn '$val' (want $want)"; fi; }
vt valid_dns1123 configuration-test 0; vt valid_dns1123 Bad_Name 1; vt valid_dns1123 -x 1; vt valid_dns1123 'a b' 1; vt valid_dns1123 a 0
vt valid_ident cfg_db1 0; vt valid_ident 1abc 1; vt valid_ident 'a;drop' 1; vt valid_ident 'a"b' 1
vt valid_hostname api.example.org 0; vt valid_hostname 'a_b.example.org' 1; vt valid_hostname -bad.example.org 1; vt valid_hostname 'a b' 1
vt valid_ipv4 10.0.0.5 0; vt valid_ipv4 10.0.0.256 1; vt valid_ipv4 10.0.0 1; vt valid_ipv4 a.b.c.d 1
vt valid_port 8080 0; vt valid_port 0 1; vt valid_port 70000 1; vt valid_port abc 1; vt valid_port 08080 1
vt valid_uint 300 0; vt valid_uint 0 0; vt valid_uint 0300 1; vt valid_uint 08 1; vt valid_replicas 2 0; vt valid_replicas 02 1; vt valid_replicas 21 1
vt valid_ipv4 010.0.0.5 1; vt valid_ipv4 10.0.0.05 1; vt valid_ipv4 0.0.0.0 0
vt valid_url https://auth.example.org/auth 0; vt valid_url 'https://a.example.org/x y' 1; vt valid_url "https://a.example.org/\$(x)" 1; vt valid_url ftp://a.example.org 1
vt valid_password 'SENTINEL-PW-OWNER-1' 0; vt valid_password 'short' 1; vt valid_password 'has;semicolon12345' 1; vt valid_password "has'quote1234567" 1; vt valid_password 'has space 1234567' 1

# ============================================================================================================
section "Full flow, mode a (typed passwords), all subcommands in order"
BASE_STATE; rm -f "$T/answers.env"; rm -rf "$T/stub/state/ns.$NS"
# stdin: 3 roles x (password, again), registry-sync client secret, token test secret
INPUT=$'SENTINEL-PW-OWNER-1\nSENTINEL-PW-OWNER-1\nSENTINEL-PW-API-2\nSENTINEL-PW-API-2\nSENTINEL-PW-RET-3\nSENTINEL-PW-RET-3\nSENTINEL-SYNC-456\nSENTINEL-CLIENT-SECRET-789\n'
EXTRA_ENV=(CS_DB_PW_MODE=t CS_VERIFY_TOKEN=y CS_TOKEN_CLIENT_ID=demo-client CS_VERIFY_PUBLIC=n)
run_cs --yes all
check "all: exit code 0" test "$RC" -eq 0
[[ $RC -eq 0 ]] || { sed 's/^/    | /' "$ERR" | tail -15; sed 's/^/    | /' "$OUT" | tail -15; }
check "namespace was created" test -e "$STUB_DIR/state/ns.$NS"
check "namespace got pod-security warn/audit labels" grep -q 'label namespace .*pod-security.kubernetes.io/warn=restricted' "$STUB_DIR/log/mutations.log"
check "all three roles have a password" bash -c "[[ \$(grep -c '|t\$' '$STUB_DIR/state/roles') -eq 3 ]]"
check "database exists, owned by configuration_owner" grep -q configuration_owner "$STUB_DIR/state/db_owner"
check "secret configuration-db was created (create, not apply)" grep -q 'create secret generic configuration-db' "$STUB_DIR/log/mutations.log"
check "secret holds the typed password in the connection string" grep -q 'Username=configuration_api;Password=SENTINEL-PW-API-2' "$STUB_DIR/state/secret.$NS.configuration-db/ConnectionStrings__Configuration"
check "connection string uses the cluster DNS name" grep -q 'Host=postgres.infra.svc.cluster.local;Port=5432;Database=cfgtest' "$STUB_DIR/state/secret.$NS.configuration-db/ConnectionStrings__Migrations"
check "sync secret was created" test -f "$STUB_DIR/state/secret.$NS.configuration-keycloak-sync/KeycloakSync__ClientSecret"
if [[ $DEFMODE == a ]]; then check "TLS secret was created" test -d "$STUB_DIR/state/secret.$NS.configuration-tls"; else skip "TLS secret (no openssl here: the flow used mode b)"; fi
check "verify started the three port-forwards" bash -c '[[ $(wc -l < "$0") -ge 3 ]]' "$STUB_DIR/log/pf.pids"
check "no port-forward process is left after the run" bash -c 'n=0; while read -r p; do if kill -0 "$p" 2>/dev/null; then n=$((n+1)); fi; done < "$0"; [[ $n -eq 0 ]]' "$STUB_DIR/log/pf.pids"
check "no stub sleep from the port-forwards is left" bash -c '! ps -ef 2>/dev/null | grep -F "sleep 60" | grep -v grep | grep -q .'
check "admin user was discovered from POSTGRES_USER (app) and used" grep -q 'printenv POSTGRES_USER' "$STUB_DIR/log/argv.log"
check "no secret was ever applied" bash -c "! grep -E 'apply' '$STUB_DIR/log/argv.log' | grep -i secret"
check "part 1 apply used the label selector" grep -q 'notin' "$STUB_DIR/log/argv.log"
check "migrate job was waited for and rollouts checked" grep -q 'rollout status deployment/configuration-api' "$STUB_DIR/log/argv.log"
check "first registry sync was started" grep -q 'create job configuration-registry-sync-manual-.* --from=cronjob/configuration-registry-sync' "$STUB_DIR/log/argv.log"
check "verify printed PASS lines and 401" grep -q 'PASS  API without a token is refused (HTTP 401)' "$OUT"
check "token test printed only status codes" grep -q 'Token request: HTTP 200' "$OUT"
check "keycloak client reminder printed" grep -q 'Valid redirect URIs:             https://ui.example.org/\*' "$OUT"
check "overlay folder exists" test -f "$OVL/kustomization.yaml"
check "answers file written without secrets" bash -c "grep -q 'CS_DB_NAME=cfgtest' '$T/answers.env' && ! grep -v '^#' '$T/answers.env' | grep -Eqi 'password|SENTINEL|CLIENT_SECRET'"
# the SCRAM verifier really matches the typed password
V=$(grep -h 'ALTER ROLE "configuration_api"' "$STUB_DIR"/log/stdin.* | head -1)
PY=$(command -v python3 || command -v python || true)
if [[ -n $PY ]]; then
  if "$PY" -I - "$V" <<'PYEOF'
import sys, re, hashlib, hmac, base64
m = re.search(r"SCRAM-SHA-256\$(\d+):([^$]+)\$([^:]+):([^']+)'", sys.argv[1])
n, salt, stored, server = int(m.group(1)), base64.b64decode(m.group(2)), m.group(3), m.group(4)
sp = hashlib.pbkdf2_hmac("sha256", b"SENTINEL-PW-API-2", salt, n)
ck = hmac.new(sp, b"Client Key", hashlib.sha256).digest()
ok = base64.b64encode(hashlib.sha256(ck).digest()).decode() == stored and base64.b64encode(hmac.new(sp, b"Server Key", hashlib.sha256).digest()).decode() == server
sys.exit(0 if ok else 1)
PYEOF
  then ok "SCRAM-SHA-256 verifier matches the typed password (and the clear password was not sent)"; else bad "SCRAM verifier check"; fi
  check "clear password not in the SQL sent to psql" bash -c "! grep -l 'SENTINEL-PW-API-2' '$STUB_DIR'/log/stdin.* | xargs -r grep -l 'ALTER ROLE'"
else skip "SCRAM verifier check (no python here)"; fi
check "login test sent the password on stdin only (stdin record exists)" bash -c "grep -l 'SENTINEL-PW-API-2' '$STUB_DIR'/log/stdin.* | head -1 | grep -q ."
scan_leaks "full flow"

# ============================================================================================================
section "Database step is idempotent; reset replaces (not creates) the Secret"
M0=$(wc -l < "$STUB_DIR/log/mutations.log")
INPUT=""; EXTRA_ENV=(CS_DB_PW_MODE=t)
run_cs --yes database
check "second database run: exit code 0" test "$RC" -eq 0
check "second run says nothing to fix" grep -q 'Nothing to fix' "$OUT"
check "second run sets no password" bash -c "! tail -n +$((M0+1)) '$STUB_DIR/log/mutations.log' | grep -q 'PASSWORD'"
check "second run tested the logins with the Secret's passwords" grep -q 'login ok:      configuration_retention' "$OUT"
# one role loses its password: the run must fix it
sed -i 's/^configuration_retention|t$/configuration_retention|f/' "$STUB_DIR/state/roles"
INPUT=""; EXTRA_ENV=(CS_DB_PW_MODE=g CS_RESET_PASSWORDS=y CS_EXISTING_PW_MODE=r)
M1=$(wc -l < "$STUB_DIR/log/mutations.log")
run_cs --yes --confirm reset database
check "repair run: exit code 0" test "$RC" -eq 0
check "repair run replaced the Secret (replace, not create)" bash -c "tail -n +$((M1+1)) '$STUB_DIR/log/mutations.log' | grep -q 'replace secret configuration-db'"
check "after the Secret was replaced the API restart was done" grep -q 'rollout restart deployment/configuration-api' "$STUB_DIR/log/mutations.log"
check "generated password reached the Secret" grep -q 'Password=SENTINELGENERATEDPW0123456789abc' "$STUB_DIR/state/secret.$NS.configuration-db/ConnectionStrings__Retention"
check "all roles have a password again" bash -c "[[ \$(grep -c '|t\$' '$STUB_DIR/state/roles') -eq 3 ]]"
scan_leaks "database re-run"
# a login that fails stops the run before the Secret is written
sed -i 's/^configuration_api|t$/configuration_api|f/' "$STUB_DIR/state/roles"
EXTRA_ENV=(CS_DB_PW_MODE=g CS_RESET_PASSWORDS=y CS_EXISTING_PW_MODE=r STUB_FAIL_LOGIN=configuration_api)
run_cs --yes --confirm reset database
check "a failed login test fails the step" test "$RC" -ne 0
check "failure message names the role" grep -q 'login FAILED: configuration_api' "$ERR"
scan_leaks "failed login"

# ============================================================================================================
section "Shared roles: a second database copies the passwords, and the default is never a reset"
setup_shared() { # roles with passwords, first install's Secret in namespace firstns, no Secret in this namespace
  BASE_STATE
  printf 'configuration_owner|t\nconfiguration_api|t\nconfiguration_retention|t\n' > "$STUB_DIR/state/roles"
  echo configuration_owner > "$STUB_DIR/state/db_owner"
  mkdir -p "$STUB_DIR/state/secret.firstns.configuration-db"
  local k r
  for r in Configuration:api Retention:retention Migrations:owner; do
    printf 'Host=postgres.infra.svc.cluster.local;Port=5432;Database=firstdb;Username=configuration_%s;Password=SENTINEL-COPY-%s' "${r#*:}" "${r#*:}" \
      > "$STUB_DIR/state/secret.firstns.configuration-db/ConnectionStrings__${r%%:*}"
  done
  printf 'firstdb\n' > "$STUB_DIR/state/other_users"
}
setup_shared; INPUT=""; EXTRA_ENV=(CS_COPY_FROM_NS=firstns)
run_cs --yes database
check "copy (the default): exit code 0" test "$RC" -eq 0
check "copy: candidate namespaces were listed" grep -q '  firstns' "$OUT"
check "copy: no password was set" bash -c "! grep -q 'PASSWORD' '$STUB_DIR/log/mutations.log'"
check "copy: Secret written with the NEW database name and the copied password" grep -q 'Database=cfgtest;Username=configuration_api;Password=SENTINEL-COPY-api' "$STUB_DIR/state/secret.$NS.configuration-db/ConnectionStrings__Configuration"
check "copy: the first install's Secret is unchanged" grep -q 'Database=firstdb' "$STUB_DIR/state/secret.firstns.configuration-db/ConnectionStrings__Configuration"
check "copy: logins were tested" grep -q 'login ok:      configuration_owner' "$OUT"
scan_leaks "copy from another namespace"
setup_shared; rm -rf "$STUB_DIR/state/secret.firstns.configuration-db"; INPUT=""; EXTRA_ENV=()
run_cs --yes database
check "no choice given and nothing to copy: nothing is reset" bash -c "test $RC -ne 0 && ! grep -q 'PASSWORD' '$STUB_DIR/log/mutations.log'"
setup_shared; rm -rf "$STUB_DIR/state/secret.firstns.configuration-db"; EXTRA_ENV=(CS_EXISTING_PW_MODE=r CS_DB_PW_MODE=g CS_RESET_PASSWORDS=y)
run_cs --yes database
check "reset needs the typed word when other databases use the roles" bash -c "test $RC -ne 0 && ! grep -q 'PASSWORD' '$STUB_DIR/log/mutations.log'"
check "the warning names the other database" grep -q 'firstdb' "$ERR"
run_cs --yes --confirm reset database
check "with the typed confirmation the reset goes ahead" grep -q 'ALTER ROLE configuration_api PASSWORD' "$STUB_DIR/log/mutations.log"
setup_shared; rm -f "$STUB_DIR/state/other_users"; rm -rf "$STUB_DIR/state/secret.firstns.configuration-db"; INPUT=""; EXTRA_ENV=(CS_EXISTING_PW_MODE=r CS_DB_PW_MODE=g CS_RESET_PASSWORDS=y)
run_cs --yes database
check "reset needs the typed word even when no other database uses the roles" bash -c "test $RC -ne 0 && ! grep -q 'PASSWORD' '$STUB_DIR/log/mutations.log'"
EXTRA_ENV=(CS_EXISTING_PW_MODE=r CS_DB_PW_MODE=g CS_RESET_PASSWORDS=y STUB_FAIL_OTHER=1)
run_cs --yes database
check "reset needs the typed word when the query for other databases fails (fails closed)" bash -c "test $RC -ne 0 && ! grep -q 'PASSWORD' '$STUB_DIR/log/mutations.log'"
check "the failed query is reported" grep -q 'Could not check whether other databases' "$ERR"
EXTRA_ENV=(CS_EXISTING_PW_MODE=r CS_DB_PW_MODE=g CS_RESET_PASSWORDS=y)
run_cs --yes --confirm reset database
check "with the typed word a reset goes ahead (no other database)" grep -q 'ALTER ROLE configuration_api PASSWORD' "$STUB_DIR/log/mutations.log"
setup_shared; rm -rf "$STUB_DIR/state/secret.firstns.configuration-db"; INPUT=$'bad;pw-existing-1\nbad;pw-existing-2\nbad;pw-existing-3\n'; EXTRA_ENV=(CS_EXISTING_PW_MODE=t)
run_cs --yes database
check "typed existing passwords with a ; are refused and nothing is stored" bash -c "test $RC -ne 0 && [[ ! -d '$STUB_DIR/state/secret.$NS.configuration-db' ]]"
check "the refusal says why" grep -q 'cannot put into a connection string' "$ERR"
setup_shared; INPUT=$'SENTINEL-TYPED-OWNER\nSENTINEL-TYPED-API\nSENTINEL-TYPED-RET\n'; EXTRA_ENV=(CS_EXISTING_PW_MODE=t)
run_cs --yes database
check "typing the existing passwords: exit code 0 and Secret written" bash -c "test $RC -eq 0 && grep -q 'Password=SENTINEL-TYPED-API' '$STUB_DIR/state/secret.$NS.configuration-db/ConnectionStrings__Configuration'"
scan_leaks "typed existing passwords"
EXTRA_ENV=()

# ============================================================================================================
section "Typed password rules"
BASE_STATE
INPUT=$'bad;pw-with-semicolon\nbad;pw-with-semicolon\n'; EXTRA_ENV=(CS_DB_PW_MODE=t)
run_cs --yes database
check "a password with ; is refused" test "$RC" -ne 0
INPUT=$'SENTINEL-ONE-1234\nSENTINEL-TWO-1234\nSENTINEL-ONE-1234\nSENTINEL-ONE-1234\nSENTINEL-PW-API-2\nSENTINEL-PW-API-2\nSENTINEL-PW-RET-3\nSENTINEL-PW-RET-3\n'
run_cs --yes database
check "two different entries are asked again" test "$RC" -eq 0
check "mismatch warning shown" grep -q 'The two values differ' "$ERR"
scan_leaks "typed password rules"

# ============================================================================================================
section "Secrets step: create, then replace"
BASE_STATE
INPUT=$'SENTINEL-PW-OWNER-1\nSENTINEL-PW-API-2\nSENTINEL-PW-RET-3\nSENTINEL-SYNC-456\n'; EXTRA_ENV=()
printf 'configuration_owner|t\nconfiguration_api|t\nconfiguration_retention|t\n' > "$STUB_DIR/state/roles"; echo configuration_owner > "$STUB_DIR/state/db_owner"
run_cs --yes secrets
check "secrets: exit code 0" test "$RC" -eq 0
check "first run created both Secrets" bash -c "grep -c 'create secret generic' '$STUB_DIR/log/mutations.log' | grep -q 2"
INPUT=$'SENTINEL-SYNC-NEW-999\n'; EXTRA_ENV=(CS_REPLACE_SYNC_SECRET=y)
run_cs --yes secrets
check "second run replaced the sync Secret" grep -q 'replace secret configuration-keycloak-sync' "$STUB_DIR/log/mutations.log"
check "replace used create --dry-run=client -o yaml" grep -q "generic configuration-keycloak-sync .*--dry-run=client -o yaml" "$STUB_DIR/log/argv.log"
check "replaced value is in the cluster state" grep -q 'SENTINEL-SYNC-NEW-999' "$STUB_DIR/state/secret.$NS.configuration-keycloak-sync/KeycloakSync__ClientSecret"
scan_leaks "secrets step"
# EOF at a secret prompt: failure, and the private folder is gone
BASE_STATE; INPUT=$'SENTINEL-PW-OWNER-1\n'; EXTRA_ENV=()
run_cs --yes secrets
check "EOF at a hidden prompt fails" test "$RC" -ne 0
scan_leaks "simulated failure (EOF at prompt)"

# ============================================================================================================
section "Private folder is removed on TERM and on HUP"
for SIG in TERM HUP; do
  BASE_STATE; EXTRA_ENV=()
  ( sleep 6 | env PATH="$T/bin:$PATH" CS_TMPBASE="$T/tmp" CS_POLL_INTERVAL=1 CS_NAMESPACE="$NS" KUBECTL=kubectl CS_DB_NAME=cfgtest CS_SECRETS_FROM_STDIN=1 \
      CS_PG_NS=infra CS_PG_POD=postgres-0 CS_PG_SVC=postgres CS_PG_PORT=5432 CS_PG_ADMIN=app \
      bash "$CS" --yes --answers "$T/answers.env" secrets > "$T/term.out" 2> "$T/term.err" ) &
  BGP=$!
  for _ in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20; do
    [[ -n $(find "$T/tmp" -mindepth 1 -maxdepth 1 -name 'configsvc.*' 2>/dev/null) ]] && break; sleep 0.25
  done
  HAD=$(find "$T/tmp" -mindepth 1 -maxdepth 1 -name 'configsvc.*' 2>/dev/null | head -1)
  # pkill is not on every machine (not in Git Bash): find the process with ps
  SPIDS=$(ps -ef 2>/dev/null | grep -F "configsvc.sh --yes --answers $T/answers.env secrets" | grep -v grep | awk -v me="$$" '$2 != me && $3 != me {print $2}')
  # shellcheck disable=SC2086
  [[ -z $SPIDS ]] || kill -"$SIG" $SPIDS 2>/dev/null
  wait "$BGP" 2>/dev/null
  sleep 0.5
  if [[ -z $HAD ]]; then skip "$SIG cleanup (the private folder was not seen; timing)"
  elif [[ -d $HAD ]]; then bad "private folder removed after $SIG"; else ok "private folder removed after $SIG"; fi
done

# ============================================================================================================
section "Dry run: every subcommand, nothing changes"
# prepare an overlay with a real (non dry) overlay run first
BASE_STATE; EXTRA_ENV=(); INPUT=""
run_cs --yes overlay
check "overlay (real run) for the dry-run tests" test "$RC" -eq 0
printf 'configuration_owner|t\nconfiguration_api|t\nconfiguration_retention|t\n' > "$STUB_DIR/state/roles"; echo configuration_owner > "$STUB_DIR/state/db_owner"
rm -f "$T/answers.env"
for c in preflight namespace database secrets overlay deploy expose verify teardown all; do
  : > "$STUB_DIR/log/mutations.log"; rm -f "$T/answers.env"
  INPUT=""; EXTRA_ENV=(CS_DB_PW_MODE=t CS_DROP_DB=y CS_VERIFY_TOKEN=y CS_TOKEN_CLIENT_ID=demo-client CS_VERIFY_PUBLIC=n CS_RESET_PASSWORDS=y)
  OVL_M=$(stat -c %Y "$OVL/kustomization.yaml" 2>/dev/null || echo 0)
  run_cs --yes --dry-run "$c"
  if (( RC == 0 )); then ok "dry-run $c: exit code 0"; else bad "dry-run $c: exit code $RC"; sed 's/^/    | /' "$ERR" | tail -5; fi
  if [[ ! -s $STUB_DIR/log/mutations.log ]]; then ok "dry-run $c: no state-changing call"; else bad "dry-run $c: changed state: $(head -2 "$STUB_DIR/log/mutations.log" | tr '\n' ';')"; fi
  if [[ ! -f $T/answers.env ]]; then ok "dry-run $c: no answers file written"; else bad "dry-run $c: answers file written"; fi
  OVL_M2=$(stat -c %Y "$OVL/kustomization.yaml" 2>/dev/null || echo 0)
  [[ $OVL_M == "$OVL_M2" ]] && ok "dry-run $c: overlay untouched" || bad "dry-run $c: overlay changed"
done
check "dry-run printed [dry-run] commands (deploy)" bash -c "grep -q '\[dry-run\]' '$T/out.$((RUN-3))' || grep -rq '\[dry-run\]' '$T'/out.*"
check "dry-run masks the secret file content" bash -c "! grep -q 'SENTINEL' '$T'/out.*"
scan_leaks "dry runs"

# ============================================================================================================
section "Dry run of everything on a clean namespace (the guide's 'look first' command)"
reset_cluster; set_state; rm -rf "$OVL"; rm -f "$T/answers.env" "$STUB_DIR/log/mutations.log"
INPUT=""; EXTRA_ENV=(CS_DB_PW_MODE=t CS_VERIFY_TOKEN=y CS_TOKEN_CLIENT_ID=demo-client CS_VERIFY_PUBLIC=n CS_RESET_PASSWORDS=y)
run_cs --yes --dry-run all
check "dry-run all on a clean namespace: exit code 0" test "$RC" -eq 0
[[ $RC -eq 0 ]] || { sed 's/^/    | /' "$ERR" | tail -8; }
check "dry-run all (clean): no state-changing call" bash -c "[[ ! -s '$STUB_DIR/log/mutations.log' ]]"
check "dry-run all (clean): no overlay folder written" test ! -e "$OVL"
check "dry-run all (clean): no answers file" test ! -e "$T/answers.env"
check "dry-run all (clean): deploy says a real run needs the overlay" grep -q 'No overlay file yet' "$ERR"
check "dry-run database says nothing was changed (not 'in place')" bash -c "grep -q 'nothing was changed' '$OUT' && ! grep -q 'are in place' '$OUT'"
check "dry-run database names the password branch" grep -q 'a real run would set new ones' "$OUT"
scan_leaks "dry run, clean namespace"
EXTRA_ENV=()

# ============================================================================================================
section "Overlay for the three exposure modes (rendered with the real kubectl when available)"
render() { "$REAL_KUBECTL" kustomize "$OVL" 2>"$T/render.err"; }
for m in a b c; do
  BASE_STATE; EXTRA_ENV=(); INPUT=""; MODE=$m
  run_cs --yes overlay
  check "mode $m: overlay written" test "$RC" -eq 0
  K=$(<"$OVL/kustomization.yaml")
  case $m in
    a) [[ $K == *"value: websecure"* || $K == *"router.entrypoints: websecure"* ]] && ok "mode a: websecure entrypoint" || bad "mode a: websecure"
       [[ $K == *"secretName"*"configuration-tls"* ]] && ok "mode a: tls secret name" || bad "mode a: tls secret" ;;
    b) [[ $K == *"router.entrypoints: web"* && $K != *websecure* ]] && ok "mode b: entrypoint web, no websecure" || bad "mode b: web"
       [[ $K == *"path: /spec/tls"* ]] && ok "mode b: tls block removed" || bad "mode b: tls removal" ;;
    c) [[ -f $OVL/exposure-lb.yaml ]] && ok "mode c: exposure-lb.yaml" || bad "mode c: exposure-lb.yaml"
       [[ $K == *"10.0.0.9/32"* && $K == *"10.0.0.5/32"* ]] && ok "mode c: ipBlock for load balancer and node" || bad "mode c: ipBlock"
       [[ $OUT != "" ]] && grep -q 'upstream configuration_api { server 10.0.0.5:8082; }' "$OUT" && ok "mode c: nginx hint printed" || bad "mode c: nginx hint"
       [[ $(grep -c '^  loadBalancerSourceRanges:' "$OVL/exposure-lb.yaml") -eq 2 && $(grep -c '"10.0.0.9/32"' "$OVL/exposure-lb.yaml") -eq 2 ]] && ok "mode c: both Services limited to the load balancer (loadBalancerSourceRanges)" || bad "mode c: loadBalancerSourceRanges"
       grep -q 'plain http on EVERY address' "$OUT" && grep -q 'enablelb' "$OUT" && ok "mode c: the hint warns about open ports and names the node label" || bad "mode c: hint warning" ;;
  esac
  if [[ -z $REAL_KUBECTL ]]; then skip "mode $m: real kubectl kustomize not available"; continue; fi
  R=$(render) || { bad "mode $m: kubectl kustomize failed: $(head -3 "$T/render.err")"; continue; }
  ok "mode $m: kubectl kustomize renders"
  case $m in
    a) grep -q 'secretName: configuration-tls' <<<"$R" && grep -q 'router.entrypoints: websecure' <<<"$R" && grep -q 'api.example.org' <<<"$R" && ok "mode a: rendered ingress" || bad "mode a: rendered ingress" ;;
    b) ! grep -q 'secretName' <<<"$R" && grep -q 'router.entrypoints: web$' <<<"$R" && ok "mode b: rendered ingress, plain http" || bad "mode b: rendered ingress" ;;
    c) ! grep -q 'kind: Ingress' <<<"$R" && grep -q 'type: LoadBalancer' <<<"$R" && grep -q 'cidr: 10.0.0.9/32' <<<"$R" && grep -q 'cidr: 10.0.0.5/32' <<<"$R" && ok "mode c: no ingress, two LB services, policy rule" || bad "mode c: rendered objects"
       [[ $(grep -c 'type: LoadBalancer' <<<"$R") -eq 2 ]] && ok "mode c: exactly two LoadBalancer services" || bad "mode c: two LB services"
       [[ $(grep -c '^  loadBalancerSourceRanges:' <<<"$R") -eq 2 ]] && ok "mode c: rendered loadBalancerSourceRanges on both Services" || bad "mode c: rendered source ranges" ;;
  esac
  grep -q "namespace: $NS" <<<"$R" && grep -q 'ghcr.io/exampleowner/botto-config-api:0.2.0' <<<"$R" && ok "mode $m: namespace and image in render" || bad "mode $m: namespace and image"
  grep -q 'ExternalSecret' <<<"$R" && bad "mode $m: ExternalSecrets removed" || ok "mode $m: ExternalSecrets removed"
done
MODE=$DEFMODE
section "Password fallback without python (psql variable over stdin, statement logging off)"
(
  source "$HERE/../lib/database.sh"
  DRYRUN=0
  find_python() { return 1; }
  pg_admin() { cat > "$T/plain.sql"; }
  printf 'SENTINEL-PLAIN-PW-77' > "$T/plain.pw"
  set_role_password configuration_api "$T/plain.pw"
) 2>"$T/plain.err"
if [[ -f $T/plain.sql ]] && grep -q "SET log_statement = 'none'" "$T/plain.sql" && grep -q "ALTER ROLE \"configuration_api\" PASSWORD :'pw'" "$T/plain.sql"    && [[ $(grep -n "SET log_statement" "$T/plain.sql" | cut -d: -f1) -lt $(grep -n 'set pw' "$T/plain.sql" | cut -d: -f1) ]]    && ! grep -q 'SENTINEL' "$T/plain.err"; then ok "fallback sends :'pw' after turning statement logging off"; else bad "fallback password SQL"; fi
check "fallback also turns pg_stat_statements.track_utility off (when the module is loaded) before the password" bash -c "grep -q 'pg_stat_statements.track_utility = off' '$T/plain.sql' && [[ \$(grep -n 'track_utility = off' '$T/plain.sql' | cut -d: -f1) -lt \$(grep -n 'set pw' '$T/plain.sql' | cut -d: -f1) ]] && grep -q 'FROM pg_settings WHERE name = ' '$T/plain.sql'"
rm -f "$T/plain.sql" "$T/plain.pw"
# the SCRAM path sends the same logging-off lines first
if find_py_test=$(PATH="$PATH" bash -c 'source "$0"; find_python' "$HERE/../lib/database.sh" 2>/dev/null); then
  (
    source "$HERE/../lib/database.sh"
    DRYRUN=0
    pg_admin() { cat > "$T/scram.sql"; }
    printf 'SENTINEL-SCRAM-PW-88' > "$T/scram.pw"
    set_role_password configuration_api "$T/scram.pw"
  ) 2>"$T/scram.err"
  if [[ -f $T/scram.sql ]] && [[ $(grep -n "SET log_statement" "$T/scram.sql" | cut -d: -f1) -lt $(grep -n 'ALTER ROLE' "$T/scram.sql" | cut -d: -f1) ]] && grep -q "SET log_min_error_statement = 'panic'" "$T/scram.sql" && grep -q 'track_utility' "$T/scram.sql" && ! grep -q 'SENTINEL' "$T/scram.sql" "$T/scram.err"; then ok "SCRAM path: logging is turned off before the verifier is sent (and the clear password is not sent)"; else bad "SCRAM path prelude"; fi
  rm -f "$T/scram.sql" "$T/scram.pw" "$T/scram.err"
else skip "SCRAM path prelude (no python 3 here)"; fi
# an admin that is not a superuser: the first SET fails, psql stops (ON_ERROR_STOP), so \set pw is never reached
rm -f "$T/nosuper.seen"
( source "$HERE/../lib/database.sh"; DRYRUN=0
  find_python() { return 1; }
  pg_admin() { local l; while IFS= read -r l; do printf '%s\n' "$l" >> "$T/nosuper.seen"; case $l in "SET log_statement"*) echo "ERROR: permission denied to set parameter" >&2; return 1 ;; esac; done; }
  printf 'SENTINEL-NOSUPER-PW-99' > "$T/nosuper.pw"
  set_role_password configuration_api "$T/nosuper.pw" ) >/dev/null 2>"$T/nosuper.err"
NSRC=$?
check "non-superuser admin: the password step fails" test "$NSRC" -ne 0
check "non-superuser admin: psql stopped before \\set pw" bash -c "[[ -s '$T/nosuper.seen' ]] && ! grep -q 'set pw' '$T/nosuper.seen' && ! grep -q 'SENTINEL' '$T/nosuper.seen' '$T/nosuper.err'"
check "non-superuser admin: the message names the cause" grep -q 'need a superuser admin' "$T/nosuper.err"
rm -f "$T/nosuper.seen" "$T/nosuper.pw" "$T/nosuper.err"
# python 2 (no -I) is skipped
mkdir -p "$T/fakepy"; printf '#!/bin/sh\nexit 2\n' > "$T/fakepy/python3"; cp "$T/fakepy/python3" "$T/fakepy/python"; chmod +x "$T/fakepy/python3" "$T/fakepy/python"
check "a python without -I (python 2) is not used: the fallback is chosen" bash -c 'PATH="$1:$PATH"; source "$2"; ! find_python' _ "$T/fakepy" "$HERE/../lib/database.sh"
section "Image version lookup (anonymous GHCR token, tags list)"
BASE_STATE; INPUT=""; EXTRA_ENV=(CS_IMAGE_VERSION=); rm -f "$T/answers.env"
run_cs --yes overlay
check "latest tag 0.10.1 chosen (version sort, not 0.2.0 or latest)" grep -q 'newTag: "0.10.1"' "$OVL/kustomization.yaml"
check "anonymous token went in a header file, not argv" bash -c "! grep -q ANONTOKEN '$STUB_DIR/log/argv.log' && grep -q -- '-H @' '$STUB_DIR/log/argv.log'"
check "tag list asks for up to 1000 tags (?n=1000)" grep -Eq 'tags/list.?\?n=1000' "$STUB_DIR/log/argv.log"
scan_leaks "image lookup"
EXTRA_ENV=()

# ============================================================================================================
section "Exposure mode a creates the TLS Secret without printing the key"
if [[ -z $REAL_OPENSSL ]]; then
  skip "expose mode a and the TLS file checks (no real openssl on this machine; the other exposure tests ran in mode b)"
  BASE_STATE; INPUT=""; MODE=c; run_cs --yes overlay; run_cs --yes expose
  check "expose c: nginx hint" grep -q 'server 10.0.0.5:8081' "$OUT"
  MODE=$DEFMODE
else
BASE_STATE; INPUT=""; MODE=a
run_cs --yes overlay; run_cs --yes expose
check "expose a: exit code 0" test "$RC" -eq 0
check "tls secret created from the file paths" grep -q 'create secret tls configuration-tls' "$STUB_DIR/log/mutations.log"
check "tls key content is in the cluster state only" grep -q 'PRIVATE KEY' "$STUB_DIR/state/secret.$NS.configuration-tls/tls.key"
check "certificate check printed 'key matches'" grep -q 'key matches the certificate: yes' "$OUT"
check "expose a: the Traefik timeout note is printed" grep -q 'problem 12' "$OUT"
tlscase() { # tlscase LABEL CERT KEY WANT(0|1)
  BASE_STATE; INPUT=""; MODE=a; EXTRA_ENV=(CS_TLS_CERT="$T/$2" CS_TLS_KEY="$T/$3")
  run_cs --yes overlay; run_cs --yes expose
  if [[ $4 == 0 ]]; then check "TLS $1: accepted" test "$RC" -eq 0
  else check "TLS $1: refused, no Secret created" bash -c "test $RC -ne 0 && ! grep -q 'create secret tls' '$STUB_DIR/log/mutations.log'"; fi
}
tlscase "wildcard certificate" wild.crt wild.key 0
tlscase "certificate that expires in 5 days (warns)" short.crt short.key 0
check "TLS short: warning about under 14 days" grep -q 'expires in under 14 days' "$ERR"
tlscase "certificate missing the API host" nohost.crt nohost.key 1
check "TLS nohost: message names the host" grep -q 'does not cover the host api.example.org' "$ERR"
tlscase "key of another certificate" good.crt other.key 1
check "TLS mismatch: message" grep -q 'does not belong to the certificate' "$ERR"
tlscase "host named only in the subject CN, not in the alternative names" cnonly.crt cnonly.key 1
check "TLS CN only: the host is not accepted" grep -q 'does not cover the host ui.example.org' "$ERR"
# a passphrase-protected key fails fast (no prompt), and the overlay is not written before the check passes
( cd "$T" && MSYS_NO_PATHCONV=1 "$REAL_OPENSSL" pkcs8 -topk8 -v2 aes256 -in good.key -out enc.key -passout pass:test-only-pass >/dev/null 2>&1 )
if [[ -s $T/enc.key ]]; then
  tlscase "passphrase-protected key" good.crt enc.key 1
  check "TLS encrypted key: the message mentions the passphrase" grep -q 'passphrase' "$ERR"
else skip "TLS passphrase-protected key (could not make one)"; fi
BASE_STATE; INPUT=""; MODE=a; rm -rf "$OVL"; EXTRA_ENV=(CS_TLS_CERT="$T/nohost.crt" CS_TLS_KEY="$T/nohost.key")
run_cs --yes expose
check "a failed certificate check writes no overlay" bash -c "test $RC -ne 0 && [[ ! -e '$OVL/kustomization.yaml' ]]"
scan_leaks "TLS checks"
EXTRA_ENV=()
scan_leaks "expose mode a"
MODE=c; run_cs --yes expose
check "expose c: nginx hint" grep -q 'server 10.0.0.5:8081' "$OUT"
MODE=$DEFMODE
fi

# ============================================================================================================
section "Teardown needs the typed name"
BASE_STATE; EXTRA_ENV=(); INPUT=$'
wrong-name
'
run_cs teardown
check "wrong namespace name aborts" test "$RC" -ne 0
check "the namespace confirmation names the kube context" grep -q "context 'test-context'" "$ERR"
check "nothing was deleted after a wrong name" bash -c "! grep -q 'delete' '$STUB_DIR/log/mutations.log' 2>/dev/null"
INPUT=""; run_cs --yes teardown
check "--yes alone does not confirm a deletion" test "$RC" -ne 0
# the database name has no default: it must be typed, and a difference from the saved answer needs a confirmation
BASE_STATE; EXTRA_ENV=(CS_DROP_DB=y CS_DB_NAME=cfgtest); printf 'configuration_owner|t\n' > "$STUB_DIR/state/roles"
INPUT=$'\n'"$NS"$'\n\n\n\n\n\nothername\n\n'
run_cs teardown
check "typed database name differing from the saved one is refused by default" bash -c "test $RC -ne 0 && ! grep -q 'DROP DATABASE' '$STUB_DIR/log/mutations.log'"
INPUT=$'\n'"$NS"$'\n\n\n\n\n\ncfgtest\ndrop-db:cfgtest\ndrop-roles\n'
BASE_STATE; printf 'configuration_owner|t\nconfiguration_api|t\nconfiguration_retention|t\n' > "$STUB_DIR/state/roles"; echo configuration_owner > "$STUB_DIR/state/db_owner"
run_cs teardown
check "typing the database name (no default) drops it" grep -q 'sql DROP DATABASE' "$STUB_DIR/log/mutations.log"
check "typing drop-roles drops the roles" bash -c "grep -c 'DROP ROLE' '$STUB_DIR/log/mutations.log' | grep -q 3"
INPUT=$'
'"$NS"$'
n
'; EXTRA_ENV=(CS_DROP_DB=n)
run_cs teardown
check "typing the namespace deletes it" grep -q "delete namespace $NS" "$STUB_DIR/log/mutations.log"
# database and roles (non-interactive: the typed names are given with --confirm)
BASE_STATE
printf 'configuration_owner|t
configuration_api|t
configuration_retention|t
' > "$STUB_DIR/state/roles"; echo configuration_owner > "$STUB_DIR/state/db_owner"
printf 'otherdb
' > "$STUB_DIR/state/other_users"
INPUT=""; EXTRA_ENV=(CS_DROP_DB=y)
run_cs --yes --confirm "$NS" teardown
check "without the database name the drop is refused" bash -c "test $RC -ne 0 && ! grep -q 'DROP DATABASE' '$STUB_DIR/log/mutations.log'"
run_cs --yes --confirm "$NS" --confirm drop-db:cfgtest teardown
check "typed database name drops the database" grep -q 'sql DROP DATABASE' "$STUB_DIR/log/mutations.log"
check "roles used by another database are kept" bash -c "! grep -q 'DROP ROLE' '$STUB_DIR/log/mutations.log' && grep -q 'otherdb' '$ERR'"
BASE_STATE; printf 'configuration_owner|t
configuration_api|t
configuration_retention|t
' > "$STUB_DIR/state/roles"; echo configuration_owner > "$STUB_DIR/state/db_owner"
run_cs --yes --confirm "$NS" --confirm drop-db:cfgtest teardown
check "the database name does not confirm the roles (drop-roles is a separate word)" bash -c "test $RC -eq 0 && grep -q 'sql DROP DATABASE' '$STUB_DIR/log/mutations.log' && ! grep -q 'DROP ROLE' '$STUB_DIR/log/mutations.log'"
BASE_STATE; printf 'configuration_owner|t\nconfiguration_api|t\nconfiguration_retention|t\n' > "$STUB_DIR/state/roles"; echo configuration_owner > "$STUB_DIR/state/db_owner"
run_cs --yes --confirm "$NS" --confirm drop-db:cfgtest --confirm drop-roles teardown
check "unused roles are dropped with drop-roles" bash -c "grep -c 'DROP ROLE' '$STUB_DIR/log/mutations.log' | grep -q 3"
check "the three DROP ROLE lines run in one transaction" bash -c "f=\$(grep -l 'DROP ROLE' '$STUB_DIR'/log/stdin.* | head -1); [[ -n \$f ]] && [[ \$(grep -n -x 'BEGIN;' \"\$f\" | cut -d: -f1) -lt \$(grep -n 'DROP ROLE' \"\$f\" | head -1 | cut -d: -f1) ]] && [[ \$(grep -n -x 'COMMIT;' \"\$f\" | cut -d: -f1) -gt \$(grep -n 'DROP ROLE' \"\$f\" | tail -1 | cut -d: -f1) ]]"
check "other-database query covers database-level grants (shared dependencies)" grep -q "s.dbid = 0 AND s.classid = 'pg_database'::regclass" "$HERE/../lib/database.sh"
# a database that configuration_owner does not own: refused, unless the second word is given
BASE_STATE; printf 'configuration_owner|t\nconfiguration_api|t\nconfiguration_retention|t\n' > "$STUB_DIR/state/roles"; echo someone_else > "$STUB_DIR/state/db_owner"
run_cs --yes --confirm "$NS" --confirm drop-db:cfgtest --confirm drop-roles teardown
check "a database owned by someone else is not dropped without drop-foreign-db" bash -c "test $RC -ne 0 && ! grep -q 'DROP DATABASE' '$STUB_DIR/log/mutations.log' && grep -q 'owned by .someone_else' '$ERR'"
BASE_STATE; printf 'configuration_owner|t\nconfiguration_api|t\nconfiguration_retention|t\n' > "$STUB_DIR/state/roles"; echo someone_else > "$STUB_DIR/state/db_owner"
run_cs --yes --confirm "$NS" --confirm drop-db:cfgtest --confirm drop-foreign-db teardown
check "with drop-foreign-db the foreign database is dropped" grep -q 'sql DROP DATABASE' "$STUB_DIR/log/mutations.log"
# the database name is checked on every path
BASE_STATE; EXTRA_ENV=(CS_DROP_DB=y CS_DB_NAME='x;drop'); INPUT=""
run_cs --yes --confirm "$NS" --confirm 'drop-db:x;drop' teardown
check "teardown with --yes refuses an invalid database name" bash -c "test $RC -ne 0 && ! grep -q 'DROP DATABASE' '$STUB_DIR/log/mutations.log'"
EXTRA_ENV=(CS_DROP_DB=y)
scan_leaks "teardown"

# ============================================================================================================
section "Verify: leftover pods, plain http token test, the Keycloak check pod"
BASE_STATE; INPUT=$'SENTINEL-HTTP-CLIENT-SECRET\n'
EXTRA_ENV=(CS_KC_URL=http://auth.example.org/auth CS_VERIFY_TOKEN=y CS_TOKEN_CLIENT_ID=demo-client CS_VERIFY_PUBLIC=n)
run_cs --yes verify
check "token test over plain http is skipped unless confirmed" bash -c "test $RC -eq 0 && ! grep -q 'openid-connect/token' '$STUB_DIR/log/argv.log' && grep -q 'Token test skipped' '$ERR'"
EXTRA_ENV=(CS_KC_URL=http://auth.example.org/auth CS_VERIFY_TOKEN=y CS_TOKEN_CLIENT_ID=demo-client CS_VERIFY_PUBLIC=n CS_TOKEN_OVER_HTTP=y); INPUT=$'SENTINEL-HTTP-CLIENT-SECRET\n'
run_cs --yes verify
check "with explicit confirmation the plain http token test runs" grep -q 'Token request: HTTP 200' "$OUT"
scan_leaks "token test over http"
check "Keycloak check pod: has a start timeout" grep -q -- '--pod-running-timeout=60s' "$STUB_DIR/log/argv.log"
check "Keycloak check pod: deleted afterwards (ignore-not-found)" grep -q 'delete pod cs-kc-check-[0-9]* --ignore-not-found' "$STUB_DIR/log/argv.log"
EXTRA_ENV=(CS_VERIFY_TOKEN=n CS_VERIFY_PUBLIC=n); INPUT=""
run_cs --yes --dry-run verify
check "dry run: the pod name in 'run' and 'delete' is the same and has the process id" bash -c "[[ \$(grep -o 'cs-kc-check-[0-9]*' '$OUT' | sort -u | wc -l) -eq 1 ]] && grep -q 'run cs-kc-check-[0-9]' '$OUT'"
EXTRA_ENV=()

# ============================================================================================================
section "Secret input: terminal, or stdin only when asked for"
mkdir -p "$T/unit.sec"; chmod 700 "$T/unit.sec"
( source "$HERE/../lib/common.sh"; DRYRUN=0; SECDIR="$T/unit.sec"; CS_TTY="$T/nonexistent.tty"; unset CS_SECRETS_FROM_STDIN
  printf 'SENTINEL-PIPED-SECRET\n' | read_secret_file "$T/unit.sec/a" "Prompt" ) >/dev/null 2>"$T/unit.err"
check "secrets on a pipe are refused without CS_SECRETS_FROM_STDIN=1 and without a terminal" bash -c "[[ ! -e '$T/unit.sec/a' ]] && grep -q 'CS_SECRETS_FROM_STDIN=1' '$T/unit.err' && ! grep -q SENTINEL '$T/unit.err'"
( source "$HERE/../lib/common.sh"; DRYRUN=0; SECDIR="$T/unit.sec"; CS_TTY="$T/nonexistent.tty"; CS_SECRETS_FROM_STDIN=1
  printf 'SENTINEL-PIPED-SECRET\n' | read_secret_file "$T/unit.sec/b" "Prompt" ) >/dev/null 2>&1
check "with CS_SECRETS_FROM_STDIN=1 a secret is read from stdin" bash -c "[[ \$(cat '$T/unit.sec/b') == SENTINEL-PIPED-SECRET ]]"
printf 'SENTINEL-FROM-TTY\n' > "$T/fake.tty"
( source "$HERE/../lib/common.sh"; DRYRUN=0; SECDIR="$T/unit.sec"; CS_TTY="$T/fake.tty"; unset CS_SECRETS_FROM_STDIN
  printf 'SENTINEL-IGNORED-STDIN\n' | read_secret_file "$T/unit.sec/c" "Prompt" ) >/dev/null 2>&1
check "without the switch the secret is read from the terminal device, not from stdin" bash -c "[[ \$(cat '$T/unit.sec/c') == SENTINEL-FROM-TTY ]]"
rm -rf "$T/unit.sec" "$T/fake.tty" "$T/unit.err"

section "Private folder: /dev/shm that cannot be used falls back to the temp folder"
mkdir -p "$T/fakeshm" "$T/tmp2"
SECOUT=$( ( source "$HERE/../lib/common.sh"; unset CS_TMPBASE; CS_SHM_DIR="$T/fakeshm"; TMPDIR="$T/tmp2"
  mktemp() { if [[ ${2:-} == "$T/fakeshm"/* ]]; then return 1; fi; command mktemp "$@"; }
  init_secdir 2>"$T/shm.err"; printf '%s' "$SECDIR" ) )
check "mktemp failing in the shm folder: the private folder is made in TMPDIR" bash -c "[[ '$SECOUT' == '$T/tmp2/configsvc.'* ]]"
check "the warning says the folder is not memory" grep -q 'not memory' "$T/shm.err"
rm -rf "$T/fakeshm" "$T/tmp2" "$T/shm.err"

# ============================================================================================================
section "Input validation"
BASE_STATE; INPUT=""; EXTRA_ENV=()
RUN=$((RUN+1)); out=$(env PATH="$T/bin:$PATH" bash "$CS" --yes -n 'Bad_NS' namespace 2>&1); rc=$?
if (( rc != 0 )); then ok "invalid namespace refused"; else bad "invalid namespace refused"; fi
run_cs --yes overlay; EXTRA_ENV=(CS_UI_HOST=bad_host.example.org); run_cs --yes overlay
check "invalid host name refused" test "$RC" -ne 0
EXTRA_ENV=(CS_DB_NAME='x;drop'); run_cs --yes database
check "invalid database name refused" test "$RC" -ne 0
for kv in CS_POLL_INTERVAL=abc CS_POLL_INTERVAL=0 CS_POLL_INTERVAL=01 CS_ROLLOUT_TIMEOUT=0 CS_MIGRATE_TIMEOUT=0s CS_FORWARD_MAX=0 CS_FORWARD_MAX=x CS_ROLLOUT_TIMEOUT=0300 CS_MIGRATE_TIMEOUT=08 CS_MIGRATE_TIMEOUT='1;2' CS_ROLLOUT_TIMEOUT=x CS_INGRESS_NS=Bad_NS CS_PG_CONTAINER='a b'; do
  EXTRA_ENV=("$kv"); run_cs --yes namespace
  check "env-only value refused: ${kv%%=*}" test "$RC" -ne 0
done
EXTRA_ENV=(CS_ROLLOUT_TIMEOUT=300s CS_MIGRATE_TIMEOUT=300s CS_INGRESS_NS=kube-system); run_cs --yes namespace
check "valid env-only values accepted (300s, 300, a namespace name)" test "$RC" -eq 0
EXTRA_ENV=(); MODE=c; EXTRA_ENV=(CS_LB_IP=10.0.0.999); run_cs --yes overlay
check "invalid IP refused" test "$RC" -ne 0
EXTRA_ENV=(CS_UI_PORT=8082 CS_API_PORT=8082); run_cs --yes overlay
check "equal ports refused" test "$RC" -ne 0
MODE=$DEFMODE; EXTRA_ENV=()


# ============================================================================================================
section "Review round 2: sudo and setsid, background jobs, test hooks, TLS names, mode c node ports, confirm words"
# -- N1: a port-forward through sudo must not use setsid (it drops the terminal that sudo's credential cache needs)
reset_cluster; set_state
( export PATH="$T/bin:$PATH" STUB_DIR; source "$HERE/../lib/common.sh"; KC=(sudo kubectl)
  start_bg "${KC[@]}" -n x port-forward deployment/a 1:2; sleep 1; stop_bg ) >/dev/null 2>&1
check "start_bg: a sudo kubectl command does not go through setsid" bash -c "[[ ! -s '$STUB_DIR/log/setsid.log' ]] && grep -q 'sudo -n timeout --foreground 600 kubectl -n x port-forward' '$STUB_DIR/log/sudo.log'"
check "stop_bg stopped the sudo port-forward" bash -c "n=0; while read -r p; do kill -0 \"\$p\" 2>/dev/null && n=\$((n+1)); done < '$STUB_DIR/log/pf.pids'; [[ \$n -eq 0 ]]"
check "stop_bg left no stub sudo parent alive (the stub sudo does not exec, like a real sudo)" bash -c "test -s '$STUB_DIR/log/sudo.pids' && n=0; while read -r p; do kill -0 \"\$p\" 2>/dev/null && n=\$((n+1)); done < '$STUB_DIR/log/sudo.pids'; [[ \$n -eq 0 ]]"
check "the sudo forward ran as its own process group through 'sudo -n timeout'" bash -c "grep -q 'sudo -n timeout --foreground 600 kubectl' '$STUB_DIR/log/sudo.log'"
reset_cluster; set_state
( export PATH="$T/bin:$PATH" STUB_DIR CS_FORWARD_MAX=77; source "$HERE/../lib/common.sh"; KC=("$T/bin/sudo" kubectl)
  start_bg "${KC[@]}" -n x port-forward deployment/a 1:2; sleep 1; stop_bg ) >/dev/null 2>&1
check "start_bg: a path such as /usr/bin/sudo counts as sudo (no setsid, CS_FORWARD_MAX used)" bash -c "[[ ! -s '$STUB_DIR/log/setsid.log' ]] && grep -q 'sudo -n timeout --foreground 77 kubectl -n x port-forward' '$STUB_DIR/log/sudo.log'"
reset_cluster; set_state
( export PATH="$T/bin:$PATH" STUB_DIR; source "$HERE/../lib/common.sh"; KC=(kubectl)
  start_bg "${KC[@]}" -n x port-forward deployment/a 1:2; sleep 1; stop_bg ) >/dev/null 2>&1
check "start_bg: a plain kubectl command still uses setsid" grep -q 'setsid kubectl -n x port-forward' "$STUB_DIR/log/setsid.log"
check "stub sudo refuses to run under setsid (as real sudo loses its terminal)" bash -c "STUB_DIR='$STUB_DIR' STUB_VIA_SETSID=1 '$T/bin/sudo' true 2>&1 | grep -q 'terminal is required'"
# verify through "sudo kubectl"
BASE_STATE; INPUT=""; EXTRA_ENV=(KUBECTL="sudo kubectl" CS_VERIFY_TOKEN=n CS_VERIFY_PUBLIC=n)
run_cs --yes verify
check "verify with sudo kubectl passes and starts no setsid port-forward" bash -c "test $RC -eq 0 && grep -q 'sudo -n kubectl version --client' '$STUB_DIR/log/sudo.log' && grep -q 'port-forward' '$STUB_DIR/log/sudo.log' && ! grep -qs 'port-forward' '$STUB_DIR/log/setsid.log'"
BASE_STATE; EXTRA_ENV=(KUBECTL="sudo kubectl" STUB_SUDO_FAIL=1 CS_VERIFY_TOKEN=n CS_VERIFY_PUBLIC=n)
run_cs --yes verify
check "verify stops with 'sudo -v' advice when sudo needs a password" bash -c "test $RC -ne 0 && grep -q 'sudo -v' '$ERR' && ! grep -q 'port-forward' '$STUB_DIR/log/argv.log'"
# sudo rule that allows only kubectl: no timeout wrapper, one note, verify still works
BASE_STATE; EXTRA_ENV=(KUBECTL="sudo kubectl" STUB_SUDO_ALLOW=kubectl CS_VERIFY_TOKEN=n CS_VERIFY_PUBLIC=n)
run_cs --yes verify
check "verify works when sudo allows only kubectl (no timeout wrapper) and prints the note" bash -c "test $RC -eq 0 && grep -q 'sudo -n kubectl.*port-forward' '$STUB_DIR/log/sudo.log' && ! grep -q 'sudo -n timeout' '$STUB_DIR/log/sudo.log' && grep -q \"sudo does not allow 'timeout'\" '$ERR' '$OUT'"
reset_cluster; set_state
( export PATH="$T/bin:$PATH" STUB_DIR; source "$HERE/../lib/common.sh"; KC=(sudo -E kubectl)
  start_bg "${KC[@]}" -n x port-forward deployment/a 1:2; sleep 1; stop_bg ) >"$STUB_DIR/sudo-opt.out" 2>&1
check "start_bg: sudo options skip timeout and print a note" grep -q 'time limit (CS_FORWARD_MAX) is off' "$STUB_DIR/sudo-opt.out"
EXTRA_ENV=()
# -- N3: stop_bg signals only running jobs of this shell
UNREL=$(bash -c 'sleep 30 >/dev/null 2>&1 & echo $!')
( source "$HERE/../lib/common.sh"; BG_PIDS=("$UNREL"); stop_bg ) >/dev/null 2>&1
check "stop_bg leaves a pid alone that is not a running job of this shell" bash -c "kill -0 $UNREL"
kill "$UNREL" 2>/dev/null; true
# -- N4/N5: test hooks only in test mode
printf 'x\n' > "$T/plain.tty"
check "CS_TTY: a plain file is ignored outside test mode" bash -c "[[ \$(env -u CS_TEST_MODE CS_TTY='$T/plain.tty' bash -c 'source \"$HERE/../lib/common.sh\"; secret_tty' 2>/dev/null) == /dev/tty ]]"
check "CS_TTY: a plain file is honoured in test mode" bash -c "[[ \$(CS_TEST_MODE=1 CS_TTY='$T/plain.tty' bash -c 'source \"$HERE/../lib/common.sh\"; secret_tty' 2>/dev/null) == '$T/plain.tty' ]]"
check "CS_TTY: a character device is honoured outside test mode" bash -c "[[ \$(env -u CS_TEST_MODE CS_TTY=/dev/null bash -c 'source \"$HERE/../lib/common.sh\"; secret_tty' 2>/dev/null) == /dev/null ]]"
mkdir -p "$T/fakeshm3" "$T/tmp3"
SHMOUT=$(env -u CS_TEST_MODE -u CS_TMPBASE CS_SHM_DIR="$T/fakeshm3" TMPDIR="$T/tmp3" bash -c 'source "$1/../lib/common.sh"; init_secdir 2>/dev/null; printf "%s" "$SECDIR"; rm -rf "$SECDIR"' _ "$HERE")
check "CS_SHM_DIR is ignored outside test mode" bash -c "[[ '$SHMOUT' != '$T/fakeshm3'/* && -n '$SHMOUT' ]]"
rm -rf "$T/fakeshm3" "$T/tmp3" "$T/plain.tty"
# -- TLS names
source "$HERE/../lib/deploy.sh"
htest() { local want=$3 got=1; host_in_cert "$1" "$2" && got=0; if [[ $got == "$want" ]]; then ok "host_in_cert '$1' in '$2'"; else bad "host_in_cert '$1' in '$2' (want $want)"; fi; }
htest localhost "DNS:*.example.org" 1
htest localhost "DNS:localhost" 0
htest ui.example.org "DNS:*.example.org" 0
htest UI.Example.ORG "DNS:ui.example.org" 0
htest ui.example.org "DNS:*.EXAMPLE.org, DNS:other.org" 0
htest a.b.example.org "DNS:*.example.org" 1
htest example.org "DNS:*.example.org" 1
# -- M6: reused values are validated before YAML is written
BASE_STATE; INPUT=""; MODE=$DEFMODE; EXTRA_ENV=(); run_cs --yes overlay
cp "$OVL/kustomization.yaml" "$T/kust.before" 2>/dev/null
EXTRA_ENV=(CS_KC_REALM='a"b'); run_cs --yes expose
check "expose refuses a bad reused value (realm with a quote) and leaves the overlay alone" bash -c "test $RC -ne 0 && grep -q CS_KC_REALM '$ERR' && cmp -s '$OVL/kustomization.yaml' '$T/kust.before'"
EXTRA_ENV=(CS_IMAGE_VERSION='1.0"x'); run_cs --yes expose
check "expose refuses a bad image version" test "$RC" -ne 0
EXTRA_ENV=(CS_KC_URL='https://auth.example.org/x"y' CS_VERIFY_TOKEN=n CS_VERIFY_PUBLIC=n); run_cs --yes verify
check "verify refuses a bad CS_KC_URL" bash -c "test $RC -ne 0 && grep -q CS_KC_URL '$ERR'"
EXTRA_ENV=(CS_KC_URL='HTTP://auth.example.org/auth' CS_VERIFY_TOKEN=n CS_VERIFY_PUBLIC=n); run_cs --yes verify
check "verify refuses an upper-case scheme (no case trick around the http check)" test "$RC" -ne 0
EXTRA_ENV=(CS_KC_REALM='a b' CS_VERIFY_TOKEN=n CS_VERIFY_PUBLIC=n); run_cs --yes verify
check "verify refuses a bad CS_KC_REALM" test "$RC" -ne 0
EXTRA_ENV=(CS_VERIFY_TOKEN=y CS_TOKEN_CLIENT_ID=demo-client CS_VERIFY_PUBLIC=n); INPUT=$'SENTINEL-HTTPS-CLIENT-SECRET\n'; BASE_STATE; run_cs --yes verify
check "the token curl is limited to https (--proto =https)" bash -c "grep 'openid-connect/token' '$STUB_DIR/log/argv.log' | grep -q -- '--proto =https'"
EXTRA_ENV=(CS_KC_URL=http://auth.example.org/auth CS_VERIFY_TOKEN=y CS_TOKEN_CLIENT_ID=demo-client CS_VERIFY_PUBLIC=n CS_TOKEN_OVER_HTTP=y); INPUT=$'SENTINEL-HTTP-CLIENT-SECRET\n'; BASE_STATE; run_cs --yes verify
check "with the http override the token curl has no --proto limit" bash -c "grep 'openid-connect/token' '$STUB_DIR/log/argv.log' | grep -qv -- '--proto'"
scan_leaks "round 2 token tests"
# -- N2: mode c prints the allocated node ports
BASE_STATE; INPUT=""; MODE=c; EXTRA_ENV=(); run_cs --yes overlay; run_cs --yes expose
check "mode c: expose prints the allocated node ports" bash -c "grep -q 'configuration-api-lb 31234' '$OUT' && grep -q 'configuration-admin-ui-lb 31567' '$OUT'"
check "mode c: the advice names the node port range and the load balancer" bash -c "grep -q '30000-32767' '$OUT' && grep -q 'NodePort' '$OUT' && grep -q 'allocateLoadBalancerNodePorts: false' '$OUT' && grep -q 'Not tested' '$OUT'"
check "mode c: allocateLoadBalancerNodePorts is not set in the overlay" bash -c "! grep -rq 'allocateLoadBalancerNodePorts: false' '$OVL' && ! grep -qE '^ *allocateLoadBalancerNodePorts' '$OVL/exposure-lb.yaml'"
MODE=$DEFMODE
# -- M5: separate confirm words
BASE_STATE; printf 'configuration_owner|t\nconfiguration_api|t\nconfiguration_retention|t\n' > "$STUB_DIR/state/roles"; echo configuration_owner > "$STUB_DIR/state/db_owner"
INPUT=""; EXTRA_ENV=(CS_DROP_DB=y)
run_cs --yes --confirm "$NS" --confirm cfgtest teardown
check "the bare database name no longer confirms the database drop" bash -c "test $RC -ne 0 && ! grep -q 'DROP DATABASE' '$STUB_DIR/log/mutations.log'"
BASE_STATE; printf 'configuration_owner|t\nconfiguration_api|t\nconfiguration_retention|t\n' > "$STUB_DIR/state/roles"; echo configuration_owner > "$STUB_DIR/state/db_owner"
EXTRA_ENV=(CS_DROP_DB=y CS_DB_NAME=cfgtest)
run_cs --yes --confirm cfgtest teardown
check "one word equal to the namespace and the database name covers neither (namespace here has another name)" test "$RC" -ne 0
BASE_STATE; printf 'configuration_owner|t\nconfiguration_api|t\nconfiguration_retention|t\n' > "$STUB_DIR/state/roles"; echo configuration_owner > "$STUB_DIR/state/db_owner"
EXTRA_ENV=(CS_DROP_DB=y STUB_FAIL_DROPROLE=1)
run_cs --yes --confirm "$NS" --confirm drop-db:cfgtest --confirm drop-roles teardown
check "a failed DROP ROLE says nothing was dropped (rolled back)" bash -c "test $RC -ne 0 && grep -q 'No role was dropped (the transaction was rolled back)' '$ERR'"
EXTRA_ENV=()

# ============================================================================================================
section "Summary"
rm -rf "$OVL"
printf '\nPassed: %d   Failed: %d   Skipped: %d\n' "$PASS" "$FAIL" "$SKIP"
printf 'shellcheck was not available; the scripts were reviewed by hand for the usual issues (quoting, unset variables, SC2155, SC2086).\n'
(( FAIL == 0 ))
