# shellcheck shell=bash
# teardown. Sourced by configsvc.sh.

help_teardown() { cat <<'EOT'
configsvc.sh teardown

  Deletes the namespace (and so everything in it, including the Secrets). You must type the namespace name.
  Optionally drops the database and the three roles. You must type the database name for each destructive step.
  The roles are shared by every database on that server that uses them: they are dropped only if a query finds no
  other database that is owned by them or holds objects or grants for them.
  Non-interactive: pass --confirm <name> for each name that may be deleted (the namespace, the database).
  Your private overlay folder and the answers file stay; delete them by hand if you like.
EOT
}

cmd_teardown() {
  step "Teardown"
  need_kubectl_cluster
  show_target
  if ns_exists; then
    if confirm_name "This deletes the namespace $CS_NAMESPACE with all its workloads and Secrets." "$CS_NAMESPACE"; then
      kmut delete namespace "$CS_NAMESPACE" --wait=true --timeout=180s
    else
      die "Confirmation did not match. Nothing was deleted."
    fi
  else
    say "Namespace $CS_NAMESPACE does not exist; nothing to delete there."
  fi

  if confirm "Also drop the database and the three roles in PostgreSQL?" n CS_DROP_DB; then
    discover_pg
    local saved=${CS_DB_NAME-} typed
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
    init_secdir
    local r list="" users
    for r in "${DB_ROLES[@]}"; do list+="'$r',"; done
    list=${list%,}
    if confirm_name "This drops the database $CS_DB_NAME and all its data. It cannot be undone." "$CS_DB_NAME"; then
      pg_apply_sql postgres "DROP DATABASE IF EXISTS \"$CS_DB_NAME\";"
    else
      die "Confirmation did not match. The database was not dropped."
    fi
    users=$(other_dbs_using_roles) || die "Could not check whether other databases use the roles, so the roles were kept."
    users=${users//$'\r'/}
    if [[ -n $users ]]; then
      warn "The roles are NOT dropped: these other databases use them: $(printf '%s' "$users" | tr '\n' ' ')"
    elif confirm_name "This drops the roles configuration_owner, configuration_api and configuration_retention (no other database uses them)." "$CS_DB_NAME"; then
      local sql=""
      for r in "${DB_ROLES[@]}"; do sql+="DROP ROLE IF EXISTS \"$r\";"$'\n'; done
      pg_apply_sql postgres "$sql"
    else
      say "The roles were kept."
    fi
  fi
  say "Teardown finished. Your overlay folder ($(overlay_dir)) and the answers file were not touched."
}
