# shellcheck shell=bash
set +x    # never trace (also when this file is sourced alone)
# teardown. Sourced by configsvc.sh.

help_teardown() { cat <<'EOT'
configsvc.sh teardown

  Deletes the namespace (and so everything in it, including the Secrets). You must type the namespace name; the
  text names the kube context so you can see which cluster you are about to change.
  Optionally drops the database and the three roles. Each destructive step has its own typed word:
    the namespace name          deletes the namespace
    drop-db:<database name>     drops the database (the name may equal the namespace name: one word never covers two actions)
    drop-foreign-db             only if the database is NOT owned by configuration_owner (then it was not made by this tool)
    drop-roles                  drops the three roles
  The roles are shared by every database on that server that uses them: they are dropped only if a query finds no
  other database that is owned by them or holds objects or grants for them, and all three in one transaction.
  The database name is checked (letters, digits, underscore) on every path, also with --yes.
  Non-interactive: pass --confirm <word> for each word that may be used (--yes alone confirms nothing).
  Your private overlay folder and the answers file stay; delete them by hand if you like.
EOT
}

cmd_teardown() {
  step "Teardown"
  need_kubectl_cluster
  show_target
  local ctx
  ctx=$(kc config current-context 2>/dev/null || true)
  if ns_exists; then
    if confirm_name "This deletes the namespace $CS_NAMESPACE in the cluster context '${ctx:-unknown}' with all its workloads and Secrets." "$CS_NAMESPACE"; then
      kmut delete namespace "$CS_NAMESPACE" --wait=true --timeout=180s
    else
      die "Confirmation did not match. Nothing was deleted."
    fi
  else
    say "Namespace $CS_NAMESPACE does not exist; nothing to delete there."
  fi

  if confirm "Also drop the database and the three roles in PostgreSQL?" n CS_DROP_DB; then
    discover_pg
    local saved=${CS_DB_NAME-} typed owner
    if [[ -n $saved ]]; then valid_ident "$saved" || die "The saved database name is not valid (letters, digits and underscore only). Nothing was dropped."; fi
    if (( NONINTERACTIVE )); then
      [[ -n $saved ]] || die "No database name. Set CS_DB_NAME and pass --confirm <name>."
    else
      printf 'Type the name of the database to drop (no default): ' >&2
      IFS= read -r typed || die "No more input."
      typed=${typed%$'\r'}
      valid_ident "$typed" || die "That is not a valid database name."
      if [[ -n $saved && $typed != "$saved" ]]; then
        confirm "The saved answer is '$saved', you typed '$typed'. Drop '$typed'?" n || die "Cancelled."
      fi
      CS_DB_NAME=$typed
    fi
    valid_ident "$CS_DB_NAME" || die "That is not a valid database name."
    init_secdir
    local r users
    if confirm_name "This drops the database $CS_DB_NAME and all its data. It cannot be undone." "drop-db:$CS_DB_NAME"; then
      owner=$(pg_query postgres "SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname = '$CS_DB_NAME'") || die "Could not read the owner of the database $CS_DB_NAME. Nothing was dropped."
      owner=${owner%$'\r'}
      if [[ -z $owner ]]; then
        say "The database $CS_DB_NAME does not exist; nothing to drop."
      else
        if [[ $owner != configuration_owner ]]; then
          warn "The database $CS_DB_NAME is owned by '$owner', not by configuration_owner. It was probably not made by this tool."
          confirm_name "Dropping a database that this tool did not make." "drop-foreign-db" || die "Refused. The database was not dropped."
        fi
        pg_apply_sql postgres "DROP DATABASE IF EXISTS \"$CS_DB_NAME\";"
      fi
    else
      die "Confirmation did not match. The database was not dropped."
    fi
    users=$(other_dbs_using_roles) || die "Could not check whether other databases use the roles, so the roles were kept."
    users=${users//$'\r'/}
    if [[ -n $users ]]; then
      warn "The roles are NOT dropped: these other databases use them: $(printf '%s' "$users" | tr '\n' ' ')"
    elif confirm_name "This drops the roles configuration_owner, configuration_api and configuration_retention (no other database uses them)." "drop-roles"; then
      local sql="BEGIN;"$'\n'
      for r in "${DB_ROLES[@]}"; do sql+="DROP ROLE IF EXISTS \"$r\";"$'\n'; done
      sql+="COMMIT;"$'\n'
      pg_apply_sql postgres "$sql" || die "The roles were not dropped. Nothing was dropped (the transaction was rolled back)."
    else
      say "The roles were kept."
    fi
  fi
  say "Teardown finished. Your overlay folder ($(overlay_dir)) and the answers file were not touched."
}
