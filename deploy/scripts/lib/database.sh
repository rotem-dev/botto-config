# shellcheck shell=bash
# database: roles, database, citext, passwords, login tests. Sourced by configsvc.sh.
#
# The names are fixed by the migrations and the manifests (docs/manual/deploy-kubernetes.md, section 5.2):
#   configuration_owner      schema owner; used only by the migrate Job (ConnectionStrings__Migrations)
#   configuration_api        API, registry sync (ConnectionStrings__Configuration)
#   configuration_retention  retention Job (ConnectionStrings__Retention)
# Migration 002 grants table rights only to roles that exist when it runs, so the roles are created BEFORE migrating.
# Migration 001 runs CREATE EXTENSION citext. This script creates it first, as the admin, so the owner needs no superuser right.

DB_ROLES=(configuration_owner configuration_api configuration_retention)
declare -A ROLE_EXISTS=() ROLE_HASPW=()
DB_OWNER_NOW=""

# The admin shell snippet runs INSIDE the postgres pod. If the pod has POSTGRES_PASSWORD it is used from there;
# it never leaves the pod. The admin user is passed as $1.
PG_ADMIN_SH='if [ -n "${POSTGRES_PASSWORD:-}" ]; then PGPASSWORD=$POSTGRES_PASSWORD; export PGPASSWORD; fi; u=$1; shift; exec psql -X -w -v ON_ERROR_STOP=1 -U "$u" "$@"'
# The login test runs inside the pod too. The password arrives on stdin (first line) and becomes PGPASSWORD there.
PG_LOGIN_SH='IFS= read -r PGPASSWORD; export PGPASSWORD; exec psql -X -w -h "$1" -p "$2" -U "$3" -d "$4" -tAc "SELECT current_user"'

# The SCRAM-SHA-256 verifier of a password (the format PostgreSQL stores). The password is read from stdin.
SCRAM_PY='
import sys, os, hashlib, hmac, base64
pw = sys.stdin.readline().rstrip("\n").encode()
salt = os.urandom(16)
n = 4096
sp = hashlib.pbkdf2_hmac("sha256", pw, salt, n)
ck = hmac.new(sp, b"Client Key", hashlib.sha256).digest()
sk = hmac.new(sp, b"Server Key", hashlib.sha256).digest()
b = lambda x: base64.b64encode(x).decode()
print("SCRAM-SHA-256$%d:%s$%s:%s" % (n, b(salt), b(hashlib.sha256(ck).digest()), b(sk)))
'

find_python() { local p; for p in python3 python; do command -v "$p" >/dev/null 2>&1 && { printf '%s' "$p"; return 0; }; done; return 1; }

# pg_admin [psql args]: SQL comes on stdin. Used only after discover_pg.
pg_admin() {
  kc -n "$CS_PG_NS" exec -i "$CS_PG_POD" "${PG_EXEC_EXTRA[@]+"${PG_EXEC_EXTRA[@]}"}" -- sh -c "$PG_ADMIN_SH" sh "$CS_PG_ADMIN" "$@"
}
# pg_query DATABASE "SQL": read-only, one result per line, no headers. Runs even in a dry run.
pg_query() { pg_admin -d "$1" -tA -c "$2" < /dev/null; }

# pg_apply_sql DATABASE "SQL": changes state. Dry run prints the SQL (it never holds a password).
pg_apply_sql() {
  if (( DRYRUN )); then
    say "[dry-run] psql as $CS_PG_ADMIN in pod $CS_PG_NS/$CS_PG_POD, database $1, SQL on stdin:"
    printf '%s\n' "$2" | sed 's/^/    /'
    return 0
  fi
  printf '%s\n' "$2" | pg_admin -d "$1" -q
}

# pg_login_test ROLE PASSWORD_FILE: prints the user name PostgreSQL reports, through the cluster DNS name.
pg_login_test() {
  kc -n "$CS_PG_NS" exec -i "$CS_PG_POD" "${PG_EXEC_EXTRA[@]+"${PG_EXEC_EXTRA[@]}"}" -- sh -c "$PG_LOGIN_SH" sh \
    "$CS_PG_SVC.$CS_PG_NS.svc.cluster.local" "$CS_PG_PORT" "$1" "$CS_DB_NAME" < "$2"
}

# ---- state ------------------------------------------------------------------------------------------------
pg_load_state() {
  local line r list="" owner rows
  ROLE_EXISTS=(); ROLE_HASPW=()
  for r in "${DB_ROLES[@]}"; do list+="'$r',"; done
  list=${list%,}
  rows=$(pg_query postgres "SELECT rolname || '|' || CASE WHEN rolpassword IS NULL THEN 'f' ELSE 't' END FROM pg_authid WHERE rolname IN ($list) ORDER BY 1")     || die "Could not read the roles. Is $CS_PG_ADMIN a superuser in $CS_PG_NS/$CS_PG_POD? (pg_authid needs it.)"
  while IFS='|' read -r r line; do
    r=${r%$'\r'}; line=${line%$'\r'}
    [[ -n $r ]] || continue
    ROLE_EXISTS[$r]=1; ROLE_HASPW[$r]=$line
  done <<< "$rows"
  owner=$(pg_query postgres "SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname = '$CS_DB_NAME'") || owner=""
  DB_OWNER_NOW=${owner%$'\r'}
}

print_state() {
  local r
  say "Roles (the has_password column shows only t or f, never a password):"
  for r in "${DB_ROLES[@]}"; do
    if [[ -n ${ROLE_EXISTS[$r]-} ]]; then say "  $r: exists, has_password=${ROLE_HASPW[$r]}"; else say "  $r: missing"; fi
  done
  if [[ -n $DB_OWNER_NOW ]]; then say "Database $CS_DB_NAME: exists, owner $DB_OWNER_NOW"; else say "Database $CS_DB_NAME: missing"; fi
}

# ---- passwords --------------------------------------------------------------------------------------------
# set_role_password ROLE FILE. Preferred: a SCRAM-SHA-256 hash made on this host (needs python); the server then never
# sees the clear password, so no server log can hold it. Fallback without python: the text goes over stdin as a psql
# variable (ALTER ROLE r PASSWORD :'pw'), after the session turns statement logging off. See README, "Setting passwords".
set_role_password() {
  local role=$1 file=$2 py verifier
  if (( DRYRUN )); then say "[dry-run] would set the password of role $role (SCRAM-SHA-256 hash sent on stdin; value hidden)"; return 0; fi
  if py=$(find_python); then
    verifier=$("$py" -I -c "$SCRAM_PY" < "$file") || die "Could not compute the SCRAM hash for $role."
    [[ $verifier == SCRAM-SHA-256\$* ]] || die "Unexpected hash format for $role."
    printf 'ALTER ROLE "%s" PASSWORD '"'"'%s'"'"';\n' "$role" "$verifier" | pg_admin -d postgres -q \
      || die "Setting the password of $role failed."
  else
    {
      printf '%s\n' "SET log_statement = 'none';" "SET log_min_error_statement = 'panic';" "SET log_min_duration_statement = -1;" '\set VERBOSITY terse'
      printf '\\set pw '"'"
      cat -- "$file"
      printf '%s\n' "'"
      printf 'ALTER ROLE "%s" PASSWORD :'"'pw'"';\n' "$role"
    } | pg_admin -d postgres -q || die "Setting the password of $role failed (the SET lines need a superuser admin)."
  fi
}

# Read the three connection-string passwords of the Secret configuration-db in namespace $1 (default: this one) into
# $SECDIR/pw.<role>. Only the password part is kept, so the Database= name of the other install does not matter. Nothing is printed.
# Returns 1 if not possible.
load_pws_from_secret() {
  local src=${1:-$CS_NAMESPACE} role key pw
  kc -n "$src" get secret configuration-db >/dev/null 2>&1 || return 1
  init_secdir
  for role in "${DB_ROLES[@]}"; do
    key=$(role_secret_key "$role")
    pw=$(kc -n "$src" get secret configuration-db -o "jsonpath={.data.$key}" 2>/dev/null | base64 -d 2>/dev/null \
           | sed -n 's/.*;Password=\([^;]*\).*/\1/p' | tr -d '\n') || pw=""
    [[ -n $pw ]] || return 1
    ( umask 077; printf '%s' "$pw" > "$SECDIR/pw.$role" )
    pw=""
  done
}

role_secret_key() {
  case $1 in
    configuration_owner) printf 'ConnectionStrings__Migrations' ;;
    configuration_api) printf 'ConnectionStrings__Configuration' ;;
    configuration_retention) printf 'ConnectionStrings__Retention' ;;
  esac
}

# Tries a real login for each role through the cluster DNS name. Prints ok or FAILED per role. Returns 1 if any failed.
test_logins() {
  local r out bad=0
  for r in "${DB_ROLES[@]}"; do
    out=$(pg_login_test "$r" "$SECDIR/pw.$r" 2>/dev/null) || out=""
    out=${out%$'\r'}
    if [[ $out == "$r" ]]; then say "  login ok:      $r (via $CS_PG_SVC.$CS_PG_NS.svc.cluster.local:$CS_PG_PORT)"
    else warn "login FAILED: $r (wrong password, or pg_hba.conf does not allow the pod network)"; bad=1; fi
  done
  return $bad
}

# Other databases on this server that use the shared roles (one name per line). The database of this install is left out.
other_dbs_using_roles() {
  local r list=""
  for r in "${DB_ROLES[@]}"; do list+="'$r',"; done
  list=${list%,}
  pg_query postgres "SELECT datname FROM pg_database WHERE datname <> '$CS_DB_NAME' AND datdba IN (SELECT oid FROM pg_roles WHERE rolname IN ($list)) UNION SELECT d.datname FROM pg_shdepend s JOIN pg_database d ON d.oid = s.dbid WHERE s.refclassid = 'pg_authid'::regclass AND s.refobjid IN (SELECT oid FROM pg_roles WHERE rolname IN ($list)) AND d.datname <> '$CS_DB_NAME'" | tr -d '\r'
}

valid_cmode() { [[ $1 =~ ^[ctr]$ ]]; }

# Copy the three passwords from the Secret configuration-db of another namespace (nothing is printed).
copy_pws_from_namespace() {
  local cands first src
  cands=$(kc get secret configuration-db -A --no-headers -o custom-columns='NS:.metadata.namespace' 2>/dev/null | grep -vx "$CS_NAMESPACE" || true)
  if [[ -n $cands ]]; then say "Namespaces with a configuration-db Secret:"; printf '%s\n' "$cands" | sed 's/^/  /'; else say "No other namespace has a configuration-db Secret."; fi
  first=$(printf '%s\n' "$cands" | head -n 1)
  ask CS_COPY_FROM_NS "Namespace to copy the passwords from" "$first" valid_dns1123
  src=$CS_COPY_FROM_NS
  [[ $src != "$CS_NAMESPACE" ]] || { warn "That is this namespace."; return 1; }
  load_pws_from_secret "$src" || { warn "Could not read the passwords from the Secret configuration-db in $src."; return 1; }
  say "Copied the three passwords from namespace $src (in memory only, nothing shown)."
}

# reset_confirmed DEFAULT: asks before new passwords are set on the shared roles. If other databases use them, it names
# them and needs the typed word "reset". The default is never a reset when roles already have passwords.
reset_confirmed() {
  local others
  others=$(other_dbs_using_roles 2>/dev/null) || others=""
  if [[ -n $others ]]; then
    warn "These other databases use the shared roles: $(printf '%s' "$others" | tr '\n' ' ')"
    warn "A reset gives the roles new passwords. Those installs then fail to connect until their Secrets are updated."
    confirm_name "Reset the passwords of the shared roles." "reset"
  else
    confirm "Set new passwords for all three roles now?" "$1" CS_RESET_PASSWORDS
  fi
}

# The roles have passwords, but this namespace has no working Secret. Sets RESET_PW=1 (new passwords) or HAVE_PW=1 and
# STORE_NEEDED=1 (passwords found and tested; the Secret must be written).
existing_pw_menu() {
  local m
  say "The roles already have passwords, but this namespace has no working Secret configuration-db."
  say "The roles are shared by every database on this server, so a reset would break other installs."
  say "  c) copy the passwords from another namespace's configuration-db Secret (recommended)"
  say "  t) type the existing passwords (hidden)"
  say "  r) reset them (needs a typed confirmation)"
  while :; do
    ask CS_EXISTING_PW_MODE "Choose c, t or r" "c" valid_cmode
    m=$CS_EXISTING_PW_MODE
    case $m in
      c) if copy_pws_from_namespace && test_logins; then HAVE_PW=1; STORE_NEEDED=1; return 0; fi ;;
      t) local role
         for role in "${DB_ROLES[@]}"; do read_secret_file "$SECDIR/pw.$role" "Existing password of $role"; done
         if test_logins; then HAVE_PW=1; STORE_NEEDED=1; return 0; fi ;;
      r) if reset_confirmed n; then RESET_PW=1; return 0; fi ;;
    esac
    (( ! NONINTERACTIVE )) || die "That choice did not work (see above). Nothing was reset."
    CS_EXISTING_PW_MODE=""
  done
}

# ---- the subcommand ---------------------------------------------------------------------------------------
help_database() { cat <<'EOT'
configsvc.sh database

  Prepares PostgreSQL for the service (idempotent; a second run does not fail):
    * asks for (or discovers) the PostgreSQL namespace, pod, service and admin user;
    * creates the roles configuration_owner, configuration_api, configuration_retention (LOGIN, no superuser)
      and the database (owner configuration_owner), closes it to PUBLIC, grants CONNECT, creates citext;
    * sets the passwords: (g) random, stored only in the Kubernetes Secret, or (t) typed (hidden, twice);
    * checks has_password (prints t or f only) and tests a real login for each role;
    * stores the passwords in the Secret configuration-db (connection strings).
  On a second run it tests the logins with the passwords from the Secret and offers to reset them.
  Answers: CS_DB_NAME, CS_DB_PW_MODE (g or t), CS_RESET_PASSWORDS (y or n), CS_PG_* (see README).
EOT
}

cmd_database() {
  step "Database"
  need_kubectl_cluster
  show_target
  discover_pg
  ask CS_DB_NAME "Database name" "configuration" valid_ident
  init_secdir

  local ver
  ver=$(pg_query postgres "SHOW server_version_num") || die "Cannot run psql in $CS_PG_NS/$CS_PG_POD as $CS_PG_ADMIN. Check the pod name and the admin user."
  ver=${ver%$'\r'}
  [[ $ver =~ ^[0-9]+$ ]] || die "Unexpected answer from PostgreSQL for the version."
  (( ver >= 150000 )) || die "PostgreSQL 15 or newer is needed (the schema uses NULLS NOT DISTINCT). Found server_version_num=$ver."
  say "PostgreSQL server_version_num=$ver"

  pg_load_state
  print_state
  local r
  if [[ -n $DB_OWNER_NOW && $DB_OWNER_NOW != configuration_owner ]]; then
    warn "The database $CS_DB_NAME is owned by $DB_OWNER_NOW, not configuration_owner."
    confirm "Change the owner of $CS_DB_NAME to configuration_owner?" n || die "Cancelled. Pick another database name or fix the owner by hand."
  fi

  # 1. roles, database, grants, citext (all idempotent)
  local sql="" db="\"$CS_DB_NAME\""
  for r in "${DB_ROLES[@]}"; do
    if [[ -z ${ROLE_EXISTS[$r]-} ]]; then sql+="CREATE ROLE \"$r\" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE;"$'\n'
    else sql+="ALTER ROLE \"$r\" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE;"$'\n'; fi
  done
  if [[ -z $DB_OWNER_NOW ]]; then sql+="CREATE DATABASE $db OWNER configuration_owner;"$'\n'
  elif [[ $DB_OWNER_NOW != configuration_owner ]]; then sql+="ALTER DATABASE $db OWNER TO configuration_owner;"$'\n'; fi
  sql+="REVOKE ALL ON DATABASE $db FROM PUBLIC;"$'\n'
  sql+="GRANT CONNECT ON DATABASE $db TO configuration_api, configuration_retention;"$'\n'
  sql+="\\connect $db"$'\n'
  sql+="CREATE EXTENSION IF NOT EXISTS citext;"$'\n'
  pg_apply_sql postgres "$sql"
  say "Roles, database, grants and citext are in place."

  # 2. passwords. Roles that already have passwords are shared with other installs: never reset them by default.
  (( DRYRUN )) || pg_load_state
  local nopw=0 anypw=0 reset=0
  HAVE_PW=0; STORE_NEEDED=0; RESET_PW=0
  for r in "${DB_ROLES[@]}"; do
    [[ -n ${ROLE_EXISTS[$r]-} && ${ROLE_HASPW[$r]-f} == t ]] || nopw=1
    [[ ${ROLE_HASPW[$r]-f} != t ]] || anypw=1
  done
  if (( DRYRUN )); then
    say "[dry-run] would check the passwords. If the roles have none: set them. If they have and this namespace has no Secret: copy, type or (typed confirmation) reset."
  elif (( nopw == 0 )); then
    if load_pws_from_secret && { say "Testing the logins with the passwords stored in the Secret configuration-db:"; test_logins; }; then
      HAVE_PW=1; say "All three roles can log in. Nothing to fix."
      if confirm "Reset the passwords anyway?" n CS_RESET_PASSWORDS && reset_confirmed n; then RESET_PW=1; fi
    else
      existing_pw_menu
    fi
  elif (( anypw )); then
    say "Some roles have a password and some do not."
    existing_pw_menu
  else
    say "The roles have no passwords yet."
    if reset_confirmed y; then RESET_PW=1; else die "Cancelled. The roles have no usable password until you do."; fi
  fi
  reset=$RESET_PW

  if (( reset )); then
    ask CS_DB_PW_MODE "Passwords: (g) generate random ones, kept only in the Kubernetes Secret, or (t) type your own" "g" valid_pwmode
    local pw
    for r in "${DB_ROLES[@]}"; do
      if [[ $CS_DB_PW_MODE == g ]]; then
        if (( DRYRUN )); then say "[dry-run] would generate a random password for $r"; ( umask 077; printf '***' > "$SECDIR/pw.$r" )
        else ( umask 077; gen_password > "$SECDIR/pw.$r" ); fi
      else
        read_secret_file "$SECDIR/pw.$r" "New password for $r (12+ characters; letters, digits and . _ ~ @ # % ^ * + ! : / , ? -)" twice
        if ! (( DRYRUN )); then
          pw=$(<"$SECDIR/pw.$r")
          valid_password "$pw" || { pw=""; die "That password is not allowed (12 to 128 characters; no space and none of ; = ' \" \\ )."; }
          pw=""
        fi
      fi
      set_role_password "$r" "$SECDIR/pw.$r"
    done
    HAVE_PW=1
  fi

  # 3. check and test
  if (( ! DRYRUN )); then
    pg_load_state
    for r in "${DB_ROLES[@]}"; do
      [[ ${ROLE_HASPW[$r]-f} == t ]] || die "has_password is f for $r. Run the database step again and choose to set the passwords."
    done
    say "has_password=t for all three roles."
    if (( reset )); then
      say "Testing the logins:"
      test_logins || die "A login test failed. See the messages above. Nothing was stored in the Secret."
    fi
    if (( reset || STORE_NEEDED )); then
      ensure_namespace
      store_db_secret
      offer_restart
    fi
  else
    say "[dry-run] would check has_password, test the three logins and store the Secret configuration-db."
  fi
  save_answers
  say "Database step finished."
}
