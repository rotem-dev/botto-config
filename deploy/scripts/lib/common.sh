# shellcheck shell=bash
# Shared helpers for configsvc.sh. Sourced, never run on its own.
#
# Rules this file keeps (the tests check them):
#   * A secret is never put on a command line, never printed and never traced (no "set -x" anywhere).
#   * A secret lives only in a variable for a moment, or in a mode-600 file inside a mode-700 directory
#     (in /dev/shm when it exists). A trap shreds and removes that directory on EXIT, INT and TERM.
#   * A command that changes state goes through "mut" / "kmut", so --dry-run can print it instead of running it.

# ---- state ------------------------------------------------------------------------------------------------
DRYRUN=0            # --dry-run: print state-changing commands, run only read-only ones
NONINTERACTIVE=0    # --yes: never ask for non-secret values; use env, the answers file or defaults
ANSWERS_FILE=""     # explicit --answers FILE
CONFIRMS=()         # --confirm NAME (repeatable): pre-typed confirmation for destructive steps
KC=()               # the kubectl command as an array (for example: sudo kubectl)
SECDIR=""           # private secret directory (created on first use)
BG_PIDS=()          # background processes (port-forward) to stop on exit

# The non-secret answers that may be saved to, and loaded from, the answers file. Environment variables win.
ANSWER_KEYS=(
  KUBECTL CS_NAMESPACE
  CS_PG_NS CS_PG_POD CS_PG_CONTAINER CS_PG_SVC CS_PG_PORT CS_PG_ADMIN CS_DB_NAME CS_DB_PW_MODE
  CS_KC_URL CS_KC_REALM CS_UI_CLIENT_ID CS_API_AUDIENCE CS_SYNC_CLIENT_ID
  CS_IMAGE_OWNER CS_IMAGE_VERSION CS_ENV_NAME CS_ENV_KIND CS_API_REPLICAS
  CS_UI_HOST CS_API_HOST CS_EXPOSE_MODE CS_INGRESS_CLASS CS_INGRESS_NS
  CS_TLS_SECRET CS_TLS_CERT CS_TLS_KEY CS_LB_IP CS_NODE_IP CS_UI_PORT CS_API_PORT
)

# ---- messages ---------------------------------------------------------------------------------------------
say()  { printf '%s\n' "$*"; }
warn() { printf 'WARNING: %s\n' "$*" >&2; }
die()  { printf 'ERROR: %s\n' "$*" >&2; exit 1; }
step() { printf '\n== %s ==\n' "$*"; }

# ---- validation (each returns 0 when the value is fine) ---------------------------------------------------
valid_dns1123() { [[ ${#1} -le 63 && $1 =~ ^[a-z0-9]([-a-z0-9]*[a-z0-9])?$ ]]; }
valid_ident()   { [[ $1 =~ ^[a-z_][a-z0-9_]{0,62}$ ]]; }
valid_hostname() { [[ ${#1} -le 253 && $1 =~ ^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*$ ]]; }
valid_ipv4() {
  local ip=$1 o
  [[ $ip =~ ^[0-9]{1,3}(\.[0-9]{1,3}){3}$ ]] || return 1
  local IFS=.
  for o in $ip; do (( 10#$o <= 255 )) || return 1; done
}
valid_port() { [[ $1 =~ ^[0-9]{1,5}$ ]] && (( 10#$1 >= 1 && 10#$1 <= 65535 )); }
valid_word()  { [[ $1 =~ ^[A-Za-z0-9._-]+$ ]]; }                       # realm, client id, version, env name
valid_owner() { [[ ${#1} -le 39 && $1 =~ ^[a-z0-9]([a-z0-9-]*[a-z0-9])?$ ]]; }
valid_url()   { [[ $1 =~ ^https?://[A-Za-z0-9]([-A-Za-z0-9.]*[A-Za-z0-9])?(:[0-9]{1,5})?(/[A-Za-z0-9._~/-]*)?$ ]]; }
valid_path()  { [[ $1 =~ ^[A-Za-z0-9._/~+@:\ -]+$ ]]; }                 # a file path (spaces allowed); never contents
valid_replicas() { [[ $1 =~ ^[0-9]+$ ]] && (( 10#$1 >= 1 && 10#$1 <= 20 )); }
valid_mode()  { [[ $1 =~ ^[abc]$ ]]; }
valid_pwmode() { [[ $1 =~ ^[gt]$ ]]; }
valid_kind()  { [[ $1 =~ ^[A-Za-z]+$ ]]; }
# A typed password: printable ASCII, 12..128 characters, and none of the characters that break a
# connection string or a SQL literal: ; = ' " \ and space.
valid_password() {
  local re='^[A-Za-z0-9._~@#%^*+!:/,?-]{12,128}$'
  [[ $1 =~ $re ]]
}

# ---- questions --------------------------------------------------------------------------------------------
# ask VAR "Question" [default] [validator]
#   The current value of VAR (environment or answers file) is the default. With --yes the default is used
#   without asking, and a missing value is an error.
ask() {
  local var=$1 q=$2 def=${3-} validator=${4-} cur ans
  cur=${!var-}
  [[ -z $cur ]] || def=$cur
  while :; do
    if (( NONINTERACTIVE )); then
      ans=$def
      [[ -n $ans ]] || die "No value for $var ($q). Set $var in the environment or in the answers file, or run without --yes."
      if [[ -n $validator ]] && ! "$validator" "$ans"; then die "The value of $var is not valid ($q)."; fi
    else
      if [[ -n $def ]]; then printf '%s [%s]: ' "$q" "$def" >&2; else printf '%s: ' "$q" >&2; fi
      IFS= read -r ans || die "No more input while asking: $q"
      ans=${ans%$'\r'}
      [[ -n $ans ]] || ans=$def
      [[ -n $ans ]] || { warn "An answer is needed."; continue; }
      if [[ -n $validator ]] && ! "$validator" "$ans"; then warn "That value is not valid. Try again."; continue; fi
    fi
    printf -v "$var" '%s' "$ans"
    return 0
  done
}

# confirm "Question" y|n [VAR]   (returns 0 for yes). A pre-set VAR (y/yes/n/no) answers without asking.
# With --yes the default answer is used. Destructive steps do not use this: they use confirm_name.
confirm() {
  local q=$1 def=$2 var=${3-} ans="" hint="y/N"
  [[ $def == y ]] && hint="Y/n"
  [[ -z $var ]] || ans=${!var-}
  if [[ -z $ans ]]; then
    if (( NONINTERACTIVE )); then ans=$def
    else
      printf '%s [%s]: ' "$q" "$hint" >&2
      IFS= read -r ans || die "No more input while asking: $q"
      ans=${ans%$'\r'}
      [[ -n $ans ]] || ans=$def
    fi
  fi
  case ${ans,,} in y|yes) return 0 ;; *) return 1 ;; esac
}

# confirm_name WHAT NAME: the owner must type NAME exactly. --confirm NAME also counts (for repeat runs).
confirm_name() {
  local what=$1 name=$2 typed c
  if (( DRYRUN )); then say "(dry run) $what Would ask you to type: $name"; return 0; fi
  for c in "${CONFIRMS[@]+"${CONFIRMS[@]}"}"; do [[ $c == "$name" ]] && return 0; done
  if (( NONINTERACTIVE )); then
    warn "$what needs a typed confirmation. Pass --confirm $name to allow it."
    return 1
  fi
  printf '%s\nType the name "%s" to confirm (anything else cancels): ' "$what" "$name" >&2
  IFS= read -r typed || return 1
  typed=${typed%$'\r'}
  [[ $typed == "$name" ]]
}

# ---- secrets ----------------------------------------------------------------------------------------------
# A private directory, in /dev/shm when it is usable (memory only). CS_TMPBASE overrides the base (used by the tests).
init_secdir() {
  [[ -z $SECDIR ]] || return 0
  local base=${CS_TMPBASE:-}
  if [[ -z $base ]]; then
    if [[ -d /dev/shm && -w /dev/shm ]]; then base=/dev/shm; else base=${TMPDIR:-/tmp}; fi
  fi
  [[ -d $base && -w $base ]] || die "The temporary folder '$base' is not writable. Set CS_TMPBASE to a private folder."
  local old; old=$(umask); umask 077
  SECDIR=$(mktemp -d "$base/configsvc.XXXXXX") || { umask "$old"; die "Cannot create a private folder in $base."; }
  umask "$old"
  chmod 700 "$SECDIR"
  [[ $base == /dev/shm ]] || warn "No /dev/shm here: secrets use $base while the script runs. The files are shredded and removed on exit."
}

cleanup() {
  local rc=$? p
  trap - EXIT INT TERM
  for p in "${BG_PIDS[@]+"${BG_PIDS[@]}"}"; do kill "$p" 2>/dev/null || true; done
  if [[ -n $SECDIR && -d $SECDIR ]]; then
    if command -v shred >/dev/null 2>&1; then
      find "$SECDIR" -type f -exec shred -u -- {} + 2>/dev/null || true
    fi
    rm -rf -- "$SECDIR"
  fi
  exit "$rc"
}
install_traps() { trap cleanup EXIT; trap 'exit 130' INT; trap 'exit 143' TERM; }

# read_secret_file DEST PROMPT [twice]: reads a hidden line and writes it to DEST (mode 600, no newline).
# With "twice" the value is asked two times and must match. Input comes from the terminal, or from stdin when
# stdin is not a terminal (that is how the tests, and "printf ... | configsvc.sh", feed it).
# Dry run: nothing is asked; the file holds ***.
read_secret_file() {
  local dest=$1 prompt=$2 twice=${3-} a b
  init_secdir
  if (( DRYRUN )); then say "(dry run) would ask, hidden: $prompt"; ( umask 077; printf '***' > "$dest" ); return 0; fi
  while :; do
    printf '%s (hidden): ' "$prompt" >&2
    IFS= read -rs a || die "No more input while asking: $prompt"
    printf '\n' >&2
    a=${a%$'\r'}
    [[ -n $a ]] || { warn "An empty value is not accepted."; continue; }
    if [[ -n $twice ]]; then
      printf 'Again, to check (hidden): ' >&2
      IFS= read -rs b || die "No more input while asking: $prompt"
      printf '\n' >&2
      b=${b%$'\r'}
      [[ $a == "$b" ]] || { warn "The two values differ. Try again."; continue; }
    fi
    break
  done
  ( umask 077; printf '%s' "$a" > "$dest" )
  unset a b
}

# gen_password: 32 random letters and digits on stdout. Never printed by callers.
gen_password() {
  local p=""
  if command -v openssl >/dev/null 2>&1; then p=$(openssl rand -base64 64 | LC_ALL=C tr -dc 'A-Za-z0-9') || p=""; fi
  if (( ${#p} < 32 )); then p=$(LC_ALL=C tr -dc 'A-Za-z0-9' < /dev/urandom | head -c 64) || true; fi
  (( ${#p} >= 32 )) || die "Could not generate a random password (needs openssl or /dev/urandom)."
  printf '%s' "${p:0:32}"
}

# ---- running commands -------------------------------------------------------------------------------------
# Print a command for the dry run. Anything that looks like a secret assignment is masked.
dry() {
  local out="[dry-run]" a
  for a in "$@"; do
    case $a in
      *PGPASSWORD=*|*client_secret=*|*password=*|*Password=*) a='***' ;;
    esac
    out+=" $(printf '%q' "$a")"
  done
  printf '%s\n' "$out"
}
mut() { if (( DRYRUN )); then dry "$@"; else "$@"; fi; }       # state-changing command
kc()  { "${KC[@]}" "$@"; }                                      # kubectl, read-only use
kmut() { mut "${KC[@]}" "$@"; }                                 # kubectl, state-changing use

# ---- answers file -----------------------------------------------------------------------------------------
answers_path() {
  if [[ -n $ANSWERS_FILE ]]; then printf '%s' "$ANSWERS_FILE"; else printf '%s/.answers.%s.env' "$CS_DIR" "${CS_NAMESPACE:-default}"; fi
}

# Load KEY=VALUE lines (no quotes, no code is run). A value already set in the environment wins.
load_answers() {
  local f line k v
  f=$(answers_path)
  [[ -f $f ]] || return 1
  while IFS= read -r line || [[ -n $line ]]; do
    line=${line%$'\r'}
    [[ $line =~ ^([A-Z][A-Z0-9_]*)=(.*)$ ]] || continue
    k=${BASH_REMATCH[1]}; v=${BASH_REMATCH[2]}
    [[ " ${ANSWER_KEYS[*]} " == *" $k "* ]] || continue
    [[ -n ${!k-} ]] || printf -v "$k" '%s' "$v"
  done < "$f"
  return 0
}

save_answers() {
  local f k tmp
  f=$(answers_path)
  if (( DRYRUN )); then say "(dry run) would save the non-secret answers to $f"; return 0; fi
  tmp="$f.tmp.$$"
  {
    printf '# Non-secret answers of configsvc.sh. No passwords, tokens or client secrets belong here.\n'
    printf '# One KEY=VALUE per line, no quotes. Environment variables with the same names win.\n'
    for k in "${ANSWER_KEYS[@]}"; do
      [[ -z ${!k-} ]] || printf '%s=%s\n' "$k" "${!k}"
    done
  } > "$tmp"
  mv -f -- "$tmp" "$f"
  say "Saved the non-secret answers to $f"
}

# ---- kubectl choice ---------------------------------------------------------------------------------------
# KUBECTL may hold more than one word (for example "sudo kubectl"). If it is not set: plain kubectl when it
# reaches the cluster, otherwise "sudo kubectl" (the k3s default) when sudo exists.
setup_kubectl() {
  local -a words
  if [[ -z ${KUBECTL:-} ]]; then
    if command -v kubectl >/dev/null 2>&1 && kubectl get --raw /version --request-timeout=5s >/dev/null 2>&1; then
      KUBECTL=kubectl
    elif command -v sudo >/dev/null 2>&1; then
      KUBECTL="sudo kubectl"
      say "Plain kubectl cannot reach a cluster here. On a k3s node the default is: $KUBECTL"
    else
      KUBECTL=kubectl
    fi
    ask KUBECTL "kubectl command to use" "$KUBECTL"
  fi
  read -r -a words <<< "$KUBECTL"
  [[ ${#words[@]} -gt 0 ]] || die "KUBECTL is empty."
  [[ $KUBECTL =~ ^[A-Za-z0-9._/\ -]+$ ]] || die "KUBECTL may only hold a command and simple words (for example: sudo kubectl)."
  KC=("${words[@]}")
  command -v "${KC[0]}" >/dev/null 2>&1 || die "'${KC[0]}' was not found. Install kubectl, or set KUBECTL (for example KUBECTL='k3s kubectl')."
}

# The namespace question and the answers file. Called by every subcommand except help.
setup_namespace() {
  ask CS_NAMESPACE "Namespace for the service" "configuration" valid_dns1123
  if load_answers; then
    say "Loaded the saved answers from $(answers_path)"
  fi
}

need_kubectl_cluster() {
  kc get --raw /version --request-timeout=10s >/dev/null 2>&1 \
    || die "kubectl cannot reach the cluster. Check KUBECTL (now: $KUBECTL). On a k3s node try KUBECTL='sudo kubectl'."
}

show_target() {
  local ctx
  ctx=$(kc config current-context 2>/dev/null || true)
  local mark=""
  (( DRYRUN )) && mark="[DRY RUN]"
  say "Cluster context: ${ctx:-(none; k3s default)}   Namespace: $CS_NAMESPACE   $mark"
}

ns_exists() { kc get namespace "$CS_NAMESPACE" >/dev/null 2>&1; }
