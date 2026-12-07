# shellcheck shell=bash
set +x    # never trace (also when this file is sourced alone)
# preflight, namespace, PostgreSQL discovery. Sourced by configsvc.sh.

PG_EXEC_EXTRA=()   # extra kubectl exec arguments: -c <container>, when the postgres pod has several

# ---- PostgreSQL discovery (read-only) -----------------------------------------------------------------------
# Fills defaults for CS_PG_NS, CS_PG_POD, CS_PG_SVC, CS_PG_PORT, CS_PG_ADMIN, then asks the owner to confirm each.
# It reads only the variable POSTGRES_USER of the pod (by name). It never prints the environment.
discover_pg() {
  [[ -z ${CS_PG_DISCOVERED:-} ]] || return 0
  local found ns name first_ns="" first_pod="" svc="" port="" admin=""
  found=$(kc get statefulset -A --no-headers -o custom-columns='NS:.metadata.namespace,NAME:.metadata.name' 2>/dev/null \
            | grep -i postgres || true)
  if [[ -n $found ]]; then
    say "PostgreSQL-like StatefulSets found (namespace, name):"
    while read -r ns name; do
      say "  $ns  $name"
      [[ -n $first_ns ]] || { first_ns=$ns; first_pod="$name-0"; }
    done <<< "$found"
  else
    say "No StatefulSet with 'postgres' in its name was found. You will be asked for the details."
  fi
  ask CS_PG_NS "Namespace of PostgreSQL" "$first_ns" valid_dns1123
  ask CS_PG_POD "Pod to run psql in (the pod name, for example postgres-0)" "$first_pod" valid_dns1123
  svc=$(kc -n "$CS_PG_NS" get svc --no-headers -o custom-columns='NAME:.metadata.name,IP:.spec.clusterIP,PORT:.spec.ports[0].port' 2>/dev/null \
          | awk 'tolower($1) ~ /postgres/ && $2 != "None" {print $1, $3; exit}' || true)
  if [[ -n $svc ]]; then port=${svc#* }; svc=${svc%% *}; fi
  ask CS_PG_SVC "Service name of PostgreSQL (not the headless one)" "$svc" valid_dns1123
  ask CS_PG_PORT "PostgreSQL port" "${port:-5432}" valid_port
  if [[ -n ${CS_PG_CONTAINER:-} ]]; then PG_EXEC_EXTRA=(-c "$CS_PG_CONTAINER"); fi
  admin=$(kc -n "$CS_PG_NS" exec "$CS_PG_POD" "${PG_EXEC_EXTRA[@]+"${PG_EXEC_EXTRA[@]}"}" -- printenv POSTGRES_USER 2>/dev/null || true)
  admin=${admin%$'\r'}
  valid_ident "$admin" || admin=""
  ask CS_PG_ADMIN "PostgreSQL admin user (the image's POSTGRES_USER, often not 'postgres')" "${admin:-postgres}" valid_ident
  CS_PG_DISCOVERED=1
}

# ---- preflight --------------------------------------------------------------------------------------------
help_preflight() { cat <<'EOT'
configsvc.sh preflight

  Checks the tools, shows the cluster (context, nodes, k3s version, Traefik, storage class) and asks you to
  type "yes" to confirm that it is the right cluster. Then it finds PostgreSQL (namespace, pod, service,
  admin user) and asks you to confirm each value. Nothing is changed in the cluster.
  With --yes the confirmation is given for you.
EOT
}

cmd_preflight() {
  step "Preflight"
  local t miss=0
  for t in curl base64 awk sed grep; do
    command -v "$t" >/dev/null 2>&1 && say "tool ok:      $t" || { warn "tool missing: $t"; miss=1; }
  done
  command -v openssl >/dev/null 2>&1 && say "tool ok:      openssl" || say "tool absent:  openssl (the script falls back to /dev/urandom)"
  if find_python >/dev/null; then say "tool ok:      python (passwords are sent to PostgreSQL as SCRAM hashes)"
  else warn "python is absent: passwords will be sent as text over stdin (see README, 'Setting passwords')."; fi
  (( miss == 0 )) || die "Install the missing tools and run preflight again."
  need_kubectl_cluster

  say ""
  say "kubectl command:  $KUBECTL"
  say "Context:          $(kc config current-context 2>/dev/null || echo '(none)')"
  say "Nodes:"
  kc get nodes -o wide 2>&1 | sed 's/^/  /' || true
  say "Kubernetes (k3s) version(s): $(kc get nodes -o jsonpath='{.items[*].status.nodeInfo.kubeletVersion}' 2>/dev/null || true)"
  say "Ingress classes:"
  kc get ingressclass 2>&1 | sed 's/^/  /' || true
  if kc -n kube-system get deployment traefik >/dev/null 2>&1; then say "Traefik: found in kube-system"
  else say "Traefik: NOT found in kube-system (fine only if you use another ingress class, or exposure mode c)"; fi
  say "Storage classes:"
  kc get storageclass 2>&1 | sed 's/^/  /' || true

  if ! confirm_cluster; then die "Cancelled. Nothing was changed. Set KUBECTL or your kubeconfig to the right cluster and run again."; fi
  discover_pg
  save_answers
  say "Preflight finished."
}

confirm_cluster() {
  local typed
  if (( NONINTERACTIVE )); then say "--yes given: cluster confirmed."; return 0; fi
  printf 'Is this the right cluster? Type yes to continue: ' >&2
  IFS= read -r typed || return 1
  [[ ${typed%$'\r'} == yes ]]
}

# ---- namespace --------------------------------------------------------------------------------------------
help_namespace() { cat <<'EOT'
configsvc.sh namespace

  Creates the namespace (asked for first; default "configuration"). It does nothing if the namespace exists.
EOT
}

cmd_namespace() {
  step "Namespace"
  need_kubectl_cluster
  show_target
  ensure_namespace
  save_answers
}

ensure_namespace() {
  if ns_exists; then say "Namespace $CS_NAMESPACE exists."; return 0; fi
  kmut create namespace "$CS_NAMESPACE"
  # Same labels as the manual path (guide section 5.1): warn and audit only. The manifests set runAsNonRoot, a seccomp profile,
  # no privilege escalation and drop ALL capabilities, but "enforce" has not been tried on a real cluster, so it is not set.
  kmut label namespace "$CS_NAMESPACE" pod-security.kubernetes.io/warn=restricted pod-security.kubernetes.io/audit=restricted --overwrite
}
