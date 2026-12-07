#!/usr/bin/env bash
# configsvc.sh: guided deployment of the Configuration Service to a Kubernetes (k3s) cluster.
# Run it on the k3s node, or on any host that has kubectl. Read deploy/scripts/README.md first.
# Not tested on a real cluster. Secrets are never printed, never put on a command line and never written outside
# a private temp folder that is removed on exit.
set -euo pipefail
set +x    # never trace: a trace would print secrets

if (( BASH_VERSINFO[0] < 4 )); then
  echo "ERROR: bash 4 or newer is needed (found $BASH_VERSION)." >&2
  exit 1
fi

CS_DIR=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
REPO_ROOT=$(cd "$CS_DIR/../.." && pwd)
export CS_DIR REPO_ROOT

# shellcheck source=lib/common.sh
source "$CS_DIR/lib/common.sh"
# shellcheck source=lib/cluster.sh
source "$CS_DIR/lib/cluster.sh"
# shellcheck source=lib/database.sh
source "$CS_DIR/lib/database.sh"
# shellcheck source=lib/secrets.sh
source "$CS_DIR/lib/secrets.sh"
# shellcheck source=lib/overlay.sh
source "$CS_DIR/lib/overlay.sh"
# shellcheck source=lib/deploy.sh
source "$CS_DIR/lib/deploy.sh"
# shellcheck source=lib/teardown.sh
source "$CS_DIR/lib/teardown.sh"

STEPS=(preflight namespace database secrets overlay deploy expose verify)
ALL_COMMANDS=("${STEPS[@]}" teardown all)

usage() {
  cat <<'EOT'
Usage: configsvc.sh [options] <subcommand>

Subcommands, in order:
  preflight   check tools, show the cluster, confirm it, find PostgreSQL
  namespace   create the namespace
  database    create roles and database, set passwords, test logins
  secrets     create or replace the Kubernetes Secrets
  overlay     write and render the private overlay
  deploy      apply, migrate, roll out, first registry sync
  expose      Ingress or LoadBalancer ports (modes a, b, c)
  verify      health checks, 401 check, optional token test
  teardown    delete the namespace (and optionally the database and roles)
  all         run preflight .. verify in order, asking before each step
  help [subcommand]   this text, or the help of one subcommand

Options (before or after the subcommand):
  --dry-run         print every state-changing command (secrets shown as ***); change nothing.
                    Read-only discovery (kubectl get, SELECT queries, GHCR tag lookup) still runs.
  --yes, -y         do not ask for non-secret values: use environment variables, the answers file or defaults.
                    Secrets are still asked on the terminal (stdin only with CS_SECRETS_FROM_STDIN=1; see README).
  -n, --namespace NAME   namespace (default: ask; the answers file is deploy/scripts/.answers.<namespace>.env)
  --answers FILE    use this answers file
  --kubectl "CMD"   the kubectl command, for example "sudo kubectl" (or set KUBECTL)
  --confirm WORD    pre-typed confirmation (repeat): the namespace name, reset, drop-db:<name>, drop-foreign-db, drop-roles
  -h, --help        help (also: <subcommand> --help)
EOT
}

help_all() { cat <<'EOT'
configsvc.sh all

  Runs preflight, namespace, database, secrets, overlay, deploy, expose and verify in order. Before each step it asks
  whether to continue. Run any step alone to repeat it.
EOT
}

cmd_all() {
  local s
  for s in "${STEPS[@]}"; do
    if ! confirm "Next step: $s. Continue?" y; then say "Stopped before $s."; return 0; fi
    "cmd_$s"
  done
  say "All steps finished."
}

main() {
  local cmd="" want_help=0 helparg=""
  while (( $# )); do
    case $1 in
      --dry-run) DRYRUN=1 ;;
      --yes|-y) NONINTERACTIVE=1 ;;
      -h|--help) want_help=1 ;;
      -n|--namespace) [[ $# -ge 2 ]] || die "$1 needs a value."; CS_NAMESPACE=$2; shift ;;
      --answers) [[ $# -ge 2 ]] || die "$1 needs a value."; ANSWERS_FILE=$2; shift ;;
      --kubectl) [[ $# -ge 2 ]] || die "$1 needs a value."; KUBECTL=$2; shift ;;
      --confirm) [[ $# -ge 2 ]] || die "$1 needs a value."; CONFIRMS+=("$2"); shift ;;
      -*) die "Unknown option: $1 (see: configsvc.sh --help)" ;;
      *) if [[ -z $cmd ]]; then cmd=$1; elif [[ $cmd == help && -z $helparg ]]; then helparg=$1; else die "Unexpected argument: $1"; fi ;;
    esac
    shift
  done

  if [[ $cmd == help || -z $cmd ]]; then
    if [[ -n $helparg ]]; then cmd=$helparg; want_help=1; else usage; return 0; fi
  fi
  [[ " ${ALL_COMMANDS[*]} " == *" $cmd "* ]] || die "Unknown subcommand: $cmd (see: configsvc.sh --help)"
  if (( want_help )); then "help_$cmd"; return 0; fi

  install_traps
  (( ! DRYRUN )) || say "DRY RUN: state-changing commands are printed, not run. Read-only discovery still runs."
  [[ -z $ANSWERS_FILE ]] || load_answers || true
  setup_namespace
  validate_env
  setup_kubectl
  init_secdir   # in this shell, so the exit trap removes it (a $(...) subshell does not run the trap)
  "cmd_$cmd"
}

main "$@"
