# shellcheck shell=bash
# Shared helpers for configsvc.sh. Sourced, never run on its own.
#
# Rules this file keeps (the tests check them):
#   * A secret is never put on a command line, never printed and never traced (no "set -x" anywhere).
#   * A secret lives only in a variable for a moment, or in a mode-600 file inside a mode-700 directory
#     (in /dev/shm when it exists). A trap shreds and removes that directory on EXIT, INT, TERM and HUP.
#     "kill -9" cannot be trapped: after it, the folder (mode 700) stays and must be removed by hand, and a
#     port-forward from "verify" may be left running (find it with: pgrep -af 'port-forward').
#   * A command that changes state goes through "mut" / "kmut", so --dry-run can print it instead of running it.
set +x    # also when this file is sourced alone: never trace

# ---- state ------------------------------------------------------------------------------------------------
DRYRUN=0            # --dry-run: print state-changing commands, run only read-only ones
NONINTERACTIVE=0    # --yes: never ask for non-secret values; use env, the answers file or defaults
ANSWERS_FILE=""     # explicit --answers FILE
CONFIRMS=()         # --confirm NAME (repeatable): pre-typed confirmation for destructive steps
KC=()               # the kubectl command as an array (for example: sudo kubectl)
SECDIR=""           # private secret directory (created on first use)
BG_PIDS=()          # background processes (port-forward) to stop on exit (a plain kubectl leads its own process group when setsid exists)
BG_SUDO_PORTS=()      # local ports of forwards started through sudo (checked at the end of stop_bg)
CLEAN_POD=""        # "namespace/name" of a short-lived pod that cleanup deletes if it is still there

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
  [[ $ip =~ ^(0|[1-9][0-9]{0,2})(\.(0|[1-9][0-9]{0,2})){3}$ ]] || return 1    # no leading zeros (08 would be octal to some tools)
  local IFS=.
  for o in $ip; do (( 10#$o <= 255 )) || return 1; done
}
valid_port() { [[ $1 =~ ^[1-9][0-9]{0,4}$ ]] && (( 10#$1 <= 65535 )); }
valid_word()  { [[ $1 =~ ^[A-Za-z0-9._-]+$ ]]; }                       # realm, client id, version, env name
valid_owner() { [[ ${#1} -le 39 && $1 =~ ^[a-z0-9]([a-z0-9-]*[a-z0-9])?$ ]]; }
valid_url()   { [[ $1 =~ ^https?://[A-Za-z0-9]([-A-Za-z0-9.]*[A-Za-z0-9])?(:[0-9]{1,5})?(/[A-Za-z0-9._~/-]*)?$ ]]; }
valid_path()  { [[ $1 =~ ^[A-Za-z0-9._/~+@:\ -]+$ ]]; }                 # a file path (spaces allowed); never contents
valid_replicas() { [[ $1 =~ ^[1-9][0-9]?$ ]] && (( 10#$1 <= 20 )); }
valid_mode()  { [[ $1 =~ ^[abc]$ ]]; }
valid_pwmode() { [[ $1 =~ ^[gt]$ ]]; }
valid_kind()  { [[ $1 =~ ^[A-Za-z]+$ ]]; }
valid_uint()  { [[ $1 =~ ^(0|[1-9][0-9]{0,5})$ ]]; }                    # a plain whole number, no leading zero (seconds, counts)
# A typed password: printable ASCII, 12..128 characters, and none of the characters that break a
# connection string or a SQL literal: ; = ' " \ and space.
valid_password() {
  local re='^[A-Za-z0-9._~@#%^*+!:/,?-]{12,128}$'
  [[ $1 =~ $re ]]
}
# password_file_ok FILE: the password in FILE follows the valid_password rules. Prints nothing.
password_file_ok() {
  local pw rc=1
  pw=$(<"$1")
  valid_password "$pw" && rc=0
  pw=""
  return $rc
}

# validate_env: values that come only from the environment (or the answers file) and are used in arithmetic, in
# kubectl arguments or as names. Refuses anything else, before use.
validate_env() {
  local v
  for v in CS_POLL_INTERVAL CS_MIGRATE_TIMEOUT CS_ROLLOUT_TIMEOUT CS_FORWARD_MAX; do
    [[ -z ${!v-} ]] && continue
    if [[ $v != CS_POLL_INTERVAL ]]; then printf -v "$v" '%s' "${!v%s}"; fi    # "300s" is accepted
    valid_uint "${!v}" || die "$v must be a whole number of seconds (digits only, no leading zero). Got something else."
  done
  if [[ -n ${CS_POLL_INTERVAL-} ]] && (( CS_POLL_INTERVAL < 1 )); then die "CS_POLL_INTERVAL must be 1 or more."; fi
  for v in CS_MIGRATE_TIMEOUT CS_ROLLOUT_TIMEOUT CS_FORWARD_MAX; do
    if [[ -n ${!v-} ]] && (( ${!v} < 1 )); then die "$v must be 1 or more (0 would mean wait forever)."; fi
  done
  for v in CS_INGRESS_NS CS_PG_CONTAINER; do
    [[ -z ${!v-} ]] && continue
    valid_dns1123 "${!v}" || die "$v is not a valid Kubernetes name."
  done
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
# CS_SHM_DIR overrides /dev/shm, and only when CS_TEST_MODE=1 (a test hook; ignored otherwise). If /dev/shm exists but mktemp fails there, the folder is made in
# ${TMPDIR:-/tmp} instead, with a warning.
init_secdir() {
  [[ -z $SECDIR ]] || return 0
  local base=${CS_TMPBASE:-} shm=/dev/shm made="" old
  [[ ${CS_TEST_MODE:-} != 1 ]] || shm=${CS_SHM_DIR:-/dev/shm}
  old=$(umask); umask 077
  if [[ -z $base && -d $shm && -w $shm ]]; then
    if ! made=$(mktemp -d "$shm/configsvc.XXXXXX" 2>/dev/null); then made=""; warn "Could not make a private folder in $shm. Falling back to ${TMPDIR:-/tmp}."; fi
  fi
  if [[ -z $made ]]; then
    [[ -n $base ]] || base=${TMPDIR:-/tmp}
    [[ -d $base && -w $base ]] || { umask "$old"; die "The temporary folder '$base' is not writable. Set CS_TMPBASE to a private folder."; }
    made=$(mktemp -d "$base/configsvc.XXXXXX") || { umask "$old"; die "Cannot create a private folder in $base."; }
    warn "Secrets use the folder $made (not memory) while the script runs. The files are shredded and removed on exit."
  fi
  umask "$old"
  SECDIR=$made
  chmod 700 "$SECDIR"
}

# is_sudo_word WORD: true for "sudo" or a path such as /usr/bin/sudo (the file name is sudo).
is_sudo_word() { [[ ${1##*/} == sudo && -n ${1-} ]]; }

# stop_bg: stop the background processes (port-forwards).
# A plain job is sent TERM (to its whole process group), then KILL after 2 seconds.
# A sudo job (see start_bg) leads its own process group; the whole group gets TERM (some sudo versions ignore a TERM that
# comes from their parent's group, so signalling sudo alone is not enough), then KILL after 2 seconds. As a last check, if a
# forward port still accepts connections, a warning names the command that finds and stops the leftover forward.
# Only a pid that is still a running job of THIS shell is signalled (a finished job's pid may be reused by another process).
stop_bg() {
  local p i alive running=" " port left=""
  for p in $(jobs -pr 2>/dev/null); do running+="$p "; done
  for p in "${BG_PIDS[@]+"${BG_PIDS[@]}"}"; do
    [[ $running == *" $p "* ]] || continue
    kill -TERM -- "-$p" 2>/dev/null || kill -TERM "$p" 2>/dev/null || true
  done
  for p in "${BG_PIDS[@]+"${BG_PIDS[@]}"}"; do
    [[ $running == *" $p "* ]] || continue
    alive=1
    for i in $(seq 1 20); do
      kill -0 "$p" 2>/dev/null || { alive=0; break; }
      sleep 0.1
    done
    if (( alive )); then kill -KILL -- "-$p" 2>/dev/null || kill -KILL "$p" 2>/dev/null || true; fi
    wait "$p" 2>/dev/null || true
  done
  if (( ${#BG_SUDO_PORTS[@]} )); then
    sleep 0.3
    for port in "${BG_SUDO_PORTS[@]}"; do
      if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then left+=" $port"; fi
    done
    if [[ -n $left ]]; then
      warn "A port-forward that runs through sudo may still be running (port(s):$left still accept connections). It stops by itself after CS_FORWARD_MAX seconds when 'timeout' exists. To stop it now, run: sudo pkill -f '[p]ort-forward .* <port>:' (use the port number from above). It may also match port-forwards of other users, so check first with: pgrep -af '[p]ort-forward .* <port>:'."
    fi
  fi
  BG_PIDS=(); BG_SUDO_PORTS=()
}

# start_bg COMMAND...: run a command in the background, quiet. "exec" makes the pid the pid of the command itself (not of a
# subshell). With setsid (own process group) so that stop_bg reaches every process in it.
# A command that starts with sudo (the word, or a path whose file name is sudo) is different: setsid would drop the
# controlling terminal, and sudo's credential cache is tied to that terminal ("a terminal is required"). So it stays in this
# session, but in its own process group: "set -m" around the start (job control makes the job a group leader), so stop_bg can
# signal the whole group. It runs as "sudo -n" (never asks for a password; stdin is /dev/null) and, when the command exists,
# through "timeout CS_FORWARD_MAX" (default 600 seconds), so a forward that was left behind ends by itself.
start_bg() {
  if is_sudo_word "$1"; then
    local sudo=$1 max=${CS_FORWARD_MAX:-600} last=${!#}
    shift
    local cmd=("$@")
    # --foreground keeps timeout in the same process group as sudo (so a group signal reaches it); used only when supported.
    # timeout always goes inside sudo (never outside: it could not stop a root process). It is used only when sudo allows it
    # ("sudo -n -l timeout" succeeds); a sudo rule that allows only kubectl would refuse "sudo timeout ..." and the forward would not start.
    if [[ ${1-} == -* ]]; then
      say "sudo options are used ('$1'), so the port-forward time limit (CS_FORWARD_MAX) is off; stop_bg still stops it." >&2
    elif ! command -v timeout >/dev/null 2>&1; then :
    elif ! "$sudo" -n -l timeout >/dev/null 2>&1; then
      say "sudo does not allow 'timeout'; the port-forward time limit (CS_FORWARD_MAX) is off; stop_bg still stops it." >&2
    elif timeout --foreground 1 true >/dev/null 2>&1; then cmd=(timeout --foreground "$max" "$@")
    else cmd=(timeout "$max" "$@"); fi
    set -m
    ( exec "$sudo" -n "${cmd[@]}" </dev/null >/dev/null 2>&1 ) &
    set +m
    [[ $last =~ ^([0-9]+):[0-9]+$ ]] && BG_SUDO_PORTS+=("${BASH_REMATCH[1]}")
  elif command -v setsid >/dev/null 2>&1; then
    ( exec setsid "$@" >/dev/null 2>&1 ) &
  else
    ( exec "$@" >/dev/null 2>&1 ) &
  fi
  BG_PIDS+=("$!")
}

# need_sudo_ready: when kubectl runs through sudo, a background port-forward cannot ask for a password. Stop with a clear
# message unless sudo works without one now. The probe is "sudo -n kubectl version --client", so a sudo rule that allows only
# kubectl passes too.
need_sudo_ready() {
  is_sudo_word "${KC[0]-}" || return 0
  "${KC[0]}" -n "${KC[@]:1}" version --client >/dev/null 2>&1 || die "sudo needs a password, and a background port-forward cannot ask for it. Run 'sudo -v' in this terminal first, then run this step again."
}

cleanup() {
  local rc=$?
  trap - EXIT INT TERM HUP
  stop_bg
  if [[ -n $CLEAN_POD && ${#KC[@]} -gt 0 ]]; then
    "${KC[@]}" -n "${CLEAN_POD%%/*}" delete pod "${CLEAN_POD#*/}" --ignore-not-found --wait=false >/dev/null 2>&1 || true
  fi
  if [[ -n $SECDIR && -d $SECDIR ]]; then
    if command -v shred >/dev/null 2>&1; then
      find "$SECDIR" -type f -exec shred -u -- {} + 2>/dev/null || true
    fi
    rm -rf -- "$SECDIR"
  fi
  exit "$rc"
}
install_traps() { trap cleanup EXIT; trap 'exit 130' INT; trap 'exit 143' TERM; trap 'exit 129' HUP; }

# Where hidden input comes from. A terminal is always fine. A pipe or file on stdin is accepted ONLY with
# CS_SECRETS_FROM_STDIN=1 (use "< file" from a private folder; never echo or printf a secret into a pipe, it can be seen in
# the process list and the shell history). Otherwise the script reads /dev/tty (CS_TTY overrides it only for a character device or in CS_TEST_MODE=1), or refuses.
# Sets SECRET_SRC to "stdin" or "tty".
SECRET_SRC=""
pick_secret_source() {
  [[ -z $SECRET_SRC ]] || return 0
  local tty; tty=$(secret_tty)
  if [[ -t 0 ]]; then SECRET_SRC=stdin
  elif [[ ${CS_SECRETS_FROM_STDIN:-} == 1 ]]; then SECRET_SRC=stdin
  elif [[ -r $tty ]] && { : < "$tty"; } 2>/dev/null; then SECRET_SRC=tty
  else die "Secrets are asked on a terminal, but there is none (stdin is not a terminal). Run the script in a terminal, or set CS_SECRETS_FROM_STDIN=1 and give the secrets as '< file' from a private folder (mode 600). Never echo or printf a secret into a pipe."
  fi
}
# secret_tty: /dev/tty. CS_TTY replaces it only when it is a character device (a real terminal), or with CS_TEST_MODE=1 (tests).
secret_tty() {
  if [[ -n ${CS_TTY:-} ]]; then
    if [[ ${CS_TEST_MODE:-} == 1 || -c $CS_TTY ]]; then printf '%s' "$CS_TTY"; return 0; fi
    warn "CS_TTY is ignored: it is not a character device (a terminal)." 
  fi
  printf '/dev/tty'
}
# read_secret_line VAR: one hidden line from the chosen source.
read_secret_line() {
  if [[ $SECRET_SRC == tty ]]; then IFS= read -rs "$1" < "$(secret_tty)"; else IFS= read -rs "$1"; fi
}

# read_secret_file DEST PROMPT [twice]: reads a hidden line and writes it to DEST (mode 600, no newline).
# With "twice" the value is asked two times and must match. Dry run: nothing is asked; the file holds ***.
read_secret_file() {
  local dest=$1 prompt=$2 twice=${3-} a b
  init_secdir
  if (( DRYRUN )); then say "(dry run) would ask, hidden: $prompt"; ( umask 077; printf '***' > "$dest" ); return 0; fi
  pick_secret_source
  while :; do
    printf '%s (hidden): ' "$prompt" >&2
    read_secret_line a || die "No more input while asking: $prompt"
    echo >&2
    a=${a%$'\r'}
    [[ -n $a ]] || { warn "An empty value is not accepted."; continue; }
    if [[ -n $twice ]]; then
      printf 'Again, to check (hidden): ' >&2
      read_secret_line b || die "No more input while asking: $prompt"
      echo >&2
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
