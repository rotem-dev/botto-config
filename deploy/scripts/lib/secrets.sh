# shellcheck shell=bash
set +x    # never trace (also when this file is sourced alone)
# secrets: the two Kubernetes Secrets the manifests expect. Sourced by configsvc.sh.
#   configuration-db            ConnectionStrings__Configuration, ConnectionStrings__Retention, ConnectionStrings__Migrations
#   configuration-keycloak-sync KeycloakSync__ClientSecret
# Secret values go: terminal -> file in the private folder -> "kubectl create --dry-run=client -o yaml | kubectl replace -f -".
# They are never on a command line and never "applied" (apply would store them in an annotation).

# apply_secret KIND NAME create-args...   KIND is generic or tls; the args are --from-file=KEY=/path pairs, or --cert and --key.
SECRET_REPLACED=0
apply_secret() {
  local kind=$1 name=$2; shift 2
  if kc -n "$CS_NAMESPACE" get secret "$name" >/dev/null 2>&1; then
    if (( DRYRUN )); then
      dry "${KC[@]}" -n "$CS_NAMESPACE" create secret "$kind" "$name" "$@" --dry-run=client -o yaml '|' "${KC[@]}" -n "$CS_NAMESPACE" replace -f -
    else
      kc -n "$CS_NAMESPACE" create secret "$kind" "$name" "$@" --dry-run=client -o yaml | kc -n "$CS_NAMESPACE" replace -f - >/dev/null \
        || die "Replacing the Secret $name failed."
      say "Secret $name replaced."
      SECRET_REPLACED=1
    fi
  else
    kmut -n "$CS_NAMESPACE" create secret "$kind" "$name" "$@"
  fi
}

# offer_restart: after a Secret was replaced, pods and jobs still hold the old value. Offers a rolling restart of the API.
# CronJobs (retention, registry sync) read the Secret when each run starts, so they pick it up on their next run.
offer_restart() {
  (( SECRET_REPLACED )) || return 0
  if (( DRYRUN )) || kc -n "$CS_NAMESPACE" get deployment configuration-api >/dev/null 2>&1; then
    say "The running API pods still use the old Secret. The CronJobs pick up the new one on their next run."
    if confirm "Restart deployment/configuration-api now?" y CS_RESTART_AFTER_SECRET; then
      kmut -n "$CS_NAMESPACE" rollout restart deployment/configuration-api
    fi
  fi
  SECRET_REPLACED=0
}

# store_db_secret: needs $SECDIR/pw.<role> for the three roles and the PostgreSQL answers.
store_db_secret() {
  local host role key f pw args=()
  init_secdir
  host="$CS_PG_SVC.$CS_PG_NS.svc.cluster.local"
  for role in "${DB_ROLES[@]}"; do
    key=$(role_secret_key "$role")
    f="$SECDIR/cs.$key"
    pw=$(<"$SECDIR/pw.$role")
    ( umask 077; printf 'Host=%s;Port=%s;Database=%s;Username=%s;Password=%s' "$host" "$CS_PG_PORT" "$CS_DB_NAME" "$role" "$pw" > "$f" )
    pw=""
    args+=("--from-file=$key=$f")
  done
  apply_secret generic configuration-db "${args[@]}"
}

help_secrets() { cat <<'EOT'
configsvc.sh secrets

  Creates or replaces the two Secrets the manifests expect:
    configuration-db             the three connection strings (host <service>.<namespace>.svc.cluster.local)
    configuration-keycloak-sync  the client secret of the registry-sync client (asked hidden)
  If a Secret exists you are asked before it is replaced. Secrets are replaced with "create --dry-run=client | replace",
  never applied. The database step already stores configuration-db when it sets the passwords; run this step to
  fill a missing Secret by typing the three existing passwords (hidden), or to add the Keycloak secret.
  Answers: CS_REPLACE_DB_SECRET (y or n), CS_REPLACE_SYNC_SECRET (y or n).
EOT
}

cmd_secrets() {
  step "Secrets"
  need_kubectl_cluster
  show_target
  ensure_namespace
  init_secdir
  local role keys

  if kc -n "$CS_NAMESPACE" get secret configuration-db >/dev/null 2>&1; then
    keys=$(kc -n "$CS_NAMESPACE" get secret configuration-db -o go-template='{{range $k, $v := .data}}{{$k}} {{end}}' 2>/dev/null || true)
    say "Secret configuration-db exists (keys: ${keys:-unknown})."
    if confirm "Replace configuration-db with passwords you type now?" n CS_REPLACE_DB_SECRET; then build_db_secret_typed; offer_restart; fi
  else
    build_db_secret_typed
  fi

  if kc -n "$CS_NAMESPACE" get secret configuration-keycloak-sync >/dev/null 2>&1; then
    say "Secret configuration-keycloak-sync exists."
    if confirm "Replace it with a client secret you type now?" n CS_REPLACE_SYNC_SECRET; then store_sync_secret; offer_restart; fi
  else
    store_sync_secret
  fi
  say "Secrets step finished."
}

build_db_secret_typed() {
  local role
  discover_pg
  ask CS_DB_NAME "Database name" "configuration" valid_ident
  say "Type the existing database passwords (hidden). To make new ones, run: configsvc.sh database"
  for role in "${DB_ROLES[@]}"; do
    if [[ ! -s $SECDIR/pw.$role ]]; then
      read_secret_file "$SECDIR/pw.$role" "Password of $role"
      if (( ! DRYRUN )) && ! password_file_ok "$SECDIR/pw.$role"; then
        die "The password of $role has a character this script cannot put into a connection string (a space, ; = ' \" or a backslash), or its length is not 12 to 128. Nothing was stored. Give the role a simpler password, then run this step again."
      fi
    fi
  done
  if (( ! DRYRUN )) && confirm "Test the three logins first?" y; then
    test_logins || die "A login failed, so the Secret was not written. Fix the passwords (configsvc.sh database) and try again."
  fi
  store_db_secret
  save_answers
}

store_sync_secret() {
  read_secret_file "$SECDIR/sync.secret" "Client secret of the registry-sync client (from Keycloak)"
  apply_secret generic configuration-keycloak-sync "--from-file=KeycloakSync__ClientSecret=$SECDIR/sync.secret"
}
