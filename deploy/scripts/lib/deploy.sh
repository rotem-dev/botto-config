# shellcheck shell=bash
set +x    # never trace (also when this file is sourced alone)
# deploy, expose, verify. Sourced by configsvc.sh.

# ---- helpers ----------------------------------------------------------------------------------------------
# wait_job NAME TIMEOUT_SECONDS: 0 = succeeded, 1 = timeout, 2 = failed.
wait_job() {
  local name=$1 timeout=$2 poll=${CS_POLL_INTERVAL:-5} tries=0 max ok failed
  (( poll >= 1 )) && max=$(( timeout / poll + 1 )) || max=$(( timeout + 1 ))
  while (( tries < max )); do
    ok=$(kc -n "$CS_NAMESPACE" get job "$name" -o jsonpath='{.status.succeeded}' 2>/dev/null || true)
    failed=$(kc -n "$CS_NAMESPACE" get job "$name" -o jsonpath='{.status.conditions[?(@.type=="Failed")].status}' 2>/dev/null || true)
    if [[ ${ok:-0} =~ ^[0-9]+$ ]] && (( ${ok:-0} >= 1 )); then return 0; fi
    [[ $failed != True ]] || return 2
    sleep "$poll"
    tries=$(( tries + 1 ))
  done
  return 1
}

show_job_logs() { kc -n "$CS_NAMESPACE" logs "job/$1" --tail=40 2>&1 | sed 's/^/    | /' || true; }

require_secrets() {
  local s
  for s in configuration-db configuration-keycloak-sync; do
    if ! kc -n "$CS_NAMESPACE" get secret "$s" >/dev/null 2>&1; then
      if (( DRYRUN )); then warn "Secret $s is missing (a real run would stop here). Run: configsvc.sh secrets"
      else die "Secret $s is missing in namespace $CS_NAMESPACE. Run: configsvc.sh secrets"; fi
    fi
  done
}

# ---- deploy -----------------------------------------------------------------------------------------------
help_deploy() { cat <<'EOT'
configsvc.sh deploy

  Renders the private overlay, shows a summary and asks before applying. Then:
    1. deletes the old migrate Job (Jobs are immutable), applies part 1 (everything except the api, ui and cron
       workloads: config, services, policy, the migrate Job);
    2. waits for the migrate Job (CS_MIGRATE_TIMEOUT seconds, default 300) and shows its logs;
    3. applies the rest, waits for the API and UI rollouts (CS_ROLLOUT_TIMEOUT seconds, default 300);
    4. starts the first registry sync from the CronJob and shows its logs.
  Needs: the overlay (configsvc.sh overlay) and both Secrets (configsvc.sh secrets).
EOT
}

cmd_deploy() {
  step "Deploy"
  need_kubectl_cluster
  show_target
  local d job
  d=$(overlay_dir)
  local have_overlay=1
  if [[ ! -f $d/kustomization.yaml ]]; then
    have_overlay=0
    if (( DRYRUN )); then warn "No overlay file yet. A real run would stop here; run 'configsvc.sh overlay' first (it creates $d/kustomization.yaml). The dry run goes on without rendering."
    else die "No overlay for namespace $CS_NAMESPACE. Run: configsvc.sh overlay"; fi
  fi
  if ! ns_exists; then
    if (( DRYRUN )); then warn "Namespace $CS_NAMESPACE is missing (a real run would stop here)."; else die "Namespace $CS_NAMESPACE does not exist. Run: configsvc.sh namespace"; fi
  fi
  require_secrets
  init_secdir
  if (( have_overlay )); then render_overlay; fi
  confirm "Apply this overlay to the cluster now?" y || die "Cancelled. Nothing was applied."

  kmut -n "$CS_NAMESPACE" delete job configuration-migrate --ignore-not-found
  step "Part 1: namespace objects and the migrate Job"
  kmut apply -k "$d" -l 'app.kubernetes.io/component notin (api,ui,cron)'
  if (( ! DRYRUN )); then
    say "Waiting for the migrate Job (up to ${CS_MIGRATE_TIMEOUT:-300} seconds)..."
    local rc=0
    wait_job configuration-migrate "${CS_MIGRATE_TIMEOUT:-300}" || rc=$?
    say "Migrate Job logs:"
    show_job_logs configuration-migrate
    case $rc in
      0) say "Migration finished." ;;
      2) die "The migrate Job failed. Read the logs above. Common causes: wrong owner password (rerun 'database'), citext missing, a role missing." ;;
      *) die "The migrate Job did not finish in time. Check: $KUBECTL -n $CS_NAMESPACE describe job configuration-migrate" ;;
    esac
  else
    say "[dry-run] would wait for the migrate Job and show its logs."
  fi

  step "Part 2: the rest"
  kmut apply -k "$d"
  kmut -n "$CS_NAMESPACE" rollout status deployment/configuration-api --timeout="${CS_ROLLOUT_TIMEOUT:-300}s"
  kmut -n "$CS_NAMESPACE" rollout status deployment/configuration-admin-ui --timeout="${CS_ROLLOUT_TIMEOUT:-300}s"

  step "First registry sync"
  job="configuration-registry-sync-manual-$(date +%s)"
  kmut -n "$CS_NAMESPACE" create job "$job" --from=cronjob/configuration-registry-sync
  if (( ! DRYRUN )); then
    local rc2=0
    wait_job "$job" 180 || rc2=$?
    say "Registry sync logs:"
    show_job_logs "$job"
    (( rc2 == 0 )) || warn "The first sync did not succeed (code $rc2). Check the Keycloak client id, its secret and the realm. The CronJob retries every 5 minutes."
  fi
  save_answers
  say "Deploy step finished. Next: configsvc.sh expose, then configsvc.sh verify."
}

# ---- TLS file checks (mode a) -----------------------------------------------------------------------------
# openssl as the same user that will read the files (sudo when kubectl runs with sudo). Nothing secret is printed.
ossl() { if is_sudo_word "${KC[0]}"; then "${KC[0]}" openssl "$@"; else openssl "$@"; fi; }

# host_in_cert HOST SANTEXT: the host is listed as DNS:host, or covered by a wildcard DNS:*.rest
# The match ignores case. A host without a dot never matches a wildcard (the wildcard covers one label only).
host_in_cert() {
  local h=${1,,} s rest
  s=" ${2//,/ } "; s=${s,,}
  [[ $s == *" dns:$h "* ]] && return 0
  [[ $h == *.* ]] || return 1
  rest=${h#*.}
  [[ $s == *" dns:*.$rest "* ]]
}

# check_tls_files CERT KEY HOST...: fails (returns 1) with a clear message. Prints no key material.
check_tls_files() {
  local cert=$1 key=$2 h san subj h1 h2 bad=0; shift 2
  if ! command -v openssl >/dev/null 2>&1; then warn "openssl is not installed, so the certificate was not checked."; return 0; fi
  ossl x509 -in "$cert" -noout >/dev/null 2>&1 || { warn "The certificate file is not readable or not a PEM certificate: $cert"; return 1; }
  san=$(ossl x509 -in "$cert" -noout -ext subjectAltName 2>/dev/null | grep -i 'DNS:' | tr -d '
' | sed 's/^[[:space:]]*//' || true)
  subj=$(ossl x509 -in "$cert" -noout -subject 2>/dev/null || true)
  say "Certificate subject: ${subj#subject=}"
  for h in "$@"; do
    if host_in_cert "$h" "$san"; then say "  covers $h: yes"
    else warn "The certificate does not cover the host $h (subject alternative names: ${san:-none})."; bad=1; fi
  done
  if ! ossl x509 -in "$cert" -noout -checkend 0 >/dev/null 2>&1; then warn "The certificate has expired: $(ossl x509 -in "$cert" -noout -enddate 2>/dev/null)"; bad=1
  elif ! ossl x509 -in "$cert" -noout -checkend 1209600 >/dev/null 2>&1; then warn "The certificate expires in under 14 days: $(ossl x509 -in "$cert" -noout -enddate 2>/dev/null)"
  else say "  not after: $(ossl x509 -in "$cert" -noout -enddate 2>/dev/null | sed 's/^notAfter=//') (more than 14 days left)"; fi
  h1=$(ossl x509 -in "$cert" -noout -pubkey 2>/dev/null | ossl sha256 2>/dev/null | awk '{print $NF}') || h1=""
  h2=$(ossl pkey -in "$key" -pubout -passin pass: 2>/dev/null | ossl sha256 2>/dev/null | awk '{print $NF}') || h2=""
  if [[ -z $h2 ]]; then warn "The key file is not readable, is not a PEM private key, or is protected by a passphrase (not supported; remove the passphrase from a copy): $key"; bad=1
  elif [[ -z $h1 || $h1 != "$h2" ]]; then warn "The private key does not belong to the certificate (the public key hashes differ)."; bad=1
  else say "  key matches the certificate: yes"; fi
  (( bad == 0 )) || return 1
}

# ---- expose -----------------------------------------------------------------------------------------------
print_nginx_hint() {
  cat <<EOT

Hint for the external nginx (it ends TLS and forwards plain http to this node):
  upstream configuration_ui  { server $CS_NODE_IP:$CS_UI_PORT; }
  upstream configuration_api { server $CS_NODE_IP:$CS_API_PORT; }
  # server_name $CS_UI_HOST  -> proxy_pass http://configuration_ui;
  # server_name $CS_API_HOST -> proxy_pass http://configuration_api;
  # In both: proxy_set_header Host \$host;  proxy_set_header X-Forwarded-Proto https;  proxy_http_version 1.1;
  # API (long-lived stream /v1/runtime/changes): proxy_buffering off;  proxy_read_timeout 3600s;
  # If nginx logs "Connection refused" or clients get 502, check the NetworkPolicy rule for $CS_LB_IP and $CS_NODE_IP.

WARNING (Not tested): the ports $CS_UI_PORT and $CS_API_PORT speak plain http on EVERY address of this node, not only for the load balancer.
  * The Services carry loadBalancerSourceRanges for $CS_LB_IP/32 only. Also close the two ports with a firewall for everyone else.
  * Each LoadBalancer Service ALSO gets a NodePort (range 30000-32767) on every node address. loadBalancerSourceRanges does NOT
    protect it, and its traffic arrives from the node IP, which the NetworkPolicy rule allows. 'expose' prints the two allocated
    node ports. With the firewall, block those two ports (or the whole range 30000-32767) from outside the node, or allow only $CS_LB_IP.
  * Option to try (Not tested; k3s ServiceLB may forward through the NodePort, so it may break the ports): allocateLoadBalancerNodePorts: false
    on the two Services. This script does not set it.
  * The UI has no NetworkPolicy. The API has one (a second layer: it lets in $CS_LB_IP and $CS_NODE_IP on 8080).
  * Optional: to open the ports only on chosen nodes, label them: kubectl label node NODE_NAME svccontroller.k3s.cattle.io/enablelb=true
EOT
}

# print_nodeports: mode c. Every LoadBalancer Service also gets a NodePort (30000-32767) on every node address.
print_nodeports() {
  local np
  np=$(kc -n "$CS_NAMESPACE" get svc configuration-api-lb configuration-admin-ui-lb \
         -o jsonpath='{range .items[*]}{.metadata.name}{" "}{.spec.ports[0].nodePort}{"\n"}{end}' 2>/dev/null) || np=""
  if [[ -n $np ]]; then
    say "Allocated node ports (service, nodePort):"
    printf '%s\n' "$np" | sed 's/^/  /'
    say "These two ports are open on EVERY address of the node. loadBalancerSourceRanges does not protect them. Block them from outside the node (or block the whole range 30000-32767), or allow only $CS_LB_IP."
  else
    warn "Could not read the allocated node ports. Run: $KUBECTL -n $CS_NAMESPACE get svc configuration-api-lb configuration-admin-ui-lb -o wide"
  fi
}

help_expose() { cat <<'EOT'
configsvc.sh expose

  Makes the service reachable. It asks the host names and the mode again (saved answers are the defaults), rewrites
  the private overlay and applies it.
    a) Traefik Ingress with a TLS secret: asks for the certificate and key FILE paths and creates a
       kubernetes.io/tls Secret from them (the key is never printed).
    b) Traefik Ingress, plain http (entrypoint web, no tls block) behind a load balancer that ends TLS.
    c) Two Services of type LoadBalancer (k3s ServiceLB opens your two ports on the node, with
       loadBalancerSourceRanges for the load balancer IP/32) and one extra NetworkPolicy rule on 8080 for the load
       balancer IP/32 and the node IP/32 (a second layer); prints an nginx upstream hint and the two node ports that
       Kubernetes allocates. Not tested. Your two ports AND those node ports are plain http on every node address:
       close them with a firewall. The UI has no NetworkPolicy.
  The ingress class is asked too (default traefik).
EOT
}

cmd_expose() {
  step "Expose"
  need_kubectl_cluster
  show_target
  ask_exposure
  init_secdir
  # The overlay answers (Keycloak, images) normally come from the answers file. If one is missing, ask for them.
  local k miss=0
  for k in CS_KC_URL CS_KC_REALM CS_UI_CLIENT_ID CS_API_AUDIENCE CS_SYNC_CLIENT_ID CS_IMAGE_OWNER CS_IMAGE_VERSION CS_ENV_NAME CS_ENV_KIND CS_API_REPLICAS; do
    [[ -n ${!k-} ]] || miss=1
  done
  if (( miss )); then ask_overlay_basics; fi
  validate_overlay_basics    # reused values (environment, answers file) get the same checks as the questions
  if [[ $CS_EXPOSE_MODE == a ]]; then
    # The certificate is checked BEFORE anything is written: a failed check leaves the overlay and the cluster as they were.
    ask CS_TLS_CERT "Path of the certificate file (full chain, PEM)" "" valid_path
    ask CS_TLS_KEY "Path of the private key file (PEM; its contents are never printed)" "" valid_path
    check_tls_files "$CS_TLS_CERT" "$CS_TLS_KEY" "$CS_UI_HOST" "$CS_API_HOST" || die "The certificate check failed (see above). Nothing was written or created. Fix the files or the host names and run expose again."
  fi
  write_overlay
  case $CS_EXPOSE_MODE in
    a)
      ensure_namespace
      apply_secret tls "$CS_TLS_SECRET" "--cert=$CS_TLS_CERT" "--key=$CS_TLS_KEY" ;;
    b) say "Mode b: plain http through Traefik (entrypoint web). The load balancer in front must end TLS and forward to this node." ;;
    c) print_nginx_hint ;;
  esac
  if (( ! DRYRUN )); then render_overlay; fi
  confirm "Apply the overlay with this exposure now?" y || die "Cancelled. The overlay file was rewritten, but nothing was applied."
  kmut apply -k "$(overlay_dir)"
  if (( ! DRYRUN )); then
    say "Ingresses:"; kc -n "$CS_NAMESPACE" get ingress 2>&1 | sed 's/^/  /' || true
    say "Services:";  kc -n "$CS_NAMESPACE" get svc 2>&1 | sed 's/^/  /' || true
    if [[ $CS_EXPOSE_MODE == c ]]; then print_nodeports; fi
  fi
  if [[ $CS_EXPOSE_MODE == a || $CS_EXPOSE_MODE == b ]]; then
    say "Note: newer k3s ships Traefik v3, whose default read timeout may cut the change stream about every 60 seconds. Applications still poll, so this is harmless but noisy. An optional fix (not applied by this script, Not tested) is in docs/manual/deploy-kubernetes.md, section 6, problem 12."
  fi
  keycloak_reminder
  save_answers
}

# ---- verify -----------------------------------------------------------------------------------------------
# curl_code URL [extra curl args]: prints the HTTP status only.
curl_code() {
  local url=$1; shift
  curl -sS -o /dev/null -w '%{http_code}' --max-time 15 "$@" "$url" 2>/dev/null || printf '000'
}

# start_forward TARGET LOCALPORT:REMOTEPORT: background port-forward (goes through the kubelet, so a NetworkPolicy does not block it).
start_forward() {
  start_bg "${KC[@]}" -n "$CS_NAMESPACE" port-forward "$1" "$2"
}

wait_port_code() { # wait_port_code URL: waits until the forward answers (any code but 000)
  local i c
  for i in 1 2 3 4 5 6 7 8 9 10; do
    c=$(curl_code "$1")
    [[ $c != 000 ]] && return 0
    sleep "${CS_POLL_INTERVAL:-1}"
  done
  return 1
}

report_check() { # report_check "label" expected got
  if [[ $2 == "$3" ]]; then say "  PASS  $1 (HTTP $3)"; else say "  FAIL  $1 (expected $2, got $3)"; VERIFY_FAILS=$((VERIFY_FAILS + 1)); fi
}

help_verify() { cat <<'EOT'
configsvc.sh verify

  Checks, through short-lived port-forwards: the pods, /health/live and /health/ready (port 9090), the UI
  health page, and that the API answers 401 without a token. Prints only HTTP status codes.
  Optional: the same 401 and UI check on the public address; Keycloak reachability from the cluster;
  and a token test: asks for a client id and its secret (hidden), gets a token with client_credentials
  (the secret goes to curl from a file, never on the command line), calls the API, prints only the status
  codes (never the token). 200 or 403 means the API accepted the token; 401 means issuer or audience is wrong.
  Answers: CS_PF_API (default 18080), CS_PF_OPS (19090), CS_PF_UI (18081): local ports for the port-forwards.
EOT
}

cmd_verify() {
  step "Verify"
  need_kubectl_cluster
  show_target
  init_secdir
  VERIFY_FAILS=0
  local api_port=${CS_PF_API:-18080} ops_port=${CS_PF_OPS:-19090} ui_port=${CS_PF_UI:-18081} c
  valid_port "$api_port" && valid_port "$ops_port" && valid_port "$ui_port" || die "CS_PF_API, CS_PF_OPS and CS_PF_UI must be ports."
  if [[ -n ${CS_KC_URL:-} ]]; then valid_url "$CS_KC_URL" || die "CS_KC_URL is not valid (http:// or https://, a host name, no quotes or spaces)."; fi
  if [[ -n ${CS_KC_REALM:-} ]]; then valid_word "$CS_KC_REALM" || die "CS_KC_REALM is not valid (letters, digits, dot, underscore, dash)."; fi

  say "Pods:"; kc -n "$CS_NAMESPACE" get pods 2>&1 | sed 's/^/  /' || true
  if (( DRYRUN )); then
    say "[dry-run] would port-forward deployment/configuration-api $ops_port:9090, service/configuration-api $api_port:80 and service/configuration-admin-ui $ui_port:80, and check the status codes."
  else
    need_sudo_ready
    start_forward deployment/configuration-api "$ops_port:9090"
    start_forward service/configuration-api "$api_port:80"
    start_forward service/configuration-admin-ui "$ui_port:80"
    wait_port_code "http://127.0.0.1:$ops_port/health/live" || warn "The port-forward to the API operations port did not come up."
    wait_port_code "http://127.0.0.1:$api_port/v1/admin/me" || warn "The port-forward to the API did not come up."
    wait_port_code "http://127.0.0.1:$ui_port/ui-health" || warn "The port-forward to the UI did not come up."
    say "Checks:"
    report_check "API /health/live" 200 "$(curl_code "http://127.0.0.1:$ops_port/health/live")"
    report_check "API /health/ready" 200 "$(curl_code "http://127.0.0.1:$ops_port/health/ready")"
    report_check "API without a token is refused" 401 "$(curl_code "http://127.0.0.1:$api_port/v1/admin/me")"
    report_check "UI /ui-health" 200 "$(curl_code "http://127.0.0.1:$ui_port/ui-health")"
  fi

  if confirm "Also check the public address?" n CS_VERIFY_PUBLIC; then
    local api_url ui_url
    ask CS_API_HOST "Public host name of the API" "" valid_hostname
    ask CS_UI_HOST "Public host name of the UI" "" valid_hostname
    api_url="https://$CS_API_HOST"; ui_url="https://$CS_UI_HOST"
    if (( DRYRUN )); then say "[dry-run] would call $api_url/v1/admin/me and $ui_url/ui-health"
    else
      report_check "Public API without a token is refused" 401 "$(curl_code "$api_url/v1/admin/me")"
      report_check "Public UI /ui-health" 200 "$(curl_code "$ui_url/ui-health")"
    fi
  fi

  if [[ -n ${CS_KC_URL:-} && -n ${CS_KC_REALM:-} ]] && confirm "Check that the cluster can reach Keycloak?" y; then keycloak_check; fi
  if confirm "Run a token test (asks for a client id and its secret, hidden)?" n CS_VERIFY_TOKEN; then token_test "$api_port"; fi

  stop_bg    # the port-forwards are not needed any more
  if (( VERIFY_FAILS > 0 )); then die "$VERIFY_FAILS check(s) failed. See the lines marked FAIL."; fi
  say "Verify finished."
}

token_test() {
  local api_port=$1 cid code tok
  [[ -n ${CS_KC_URL:-} && -n ${CS_KC_REALM:-} ]] || die "The Keycloak address is not known. Run: configsvc.sh overlay"
  if [[ -n ${CS_TOKEN_CLIENT_ID:-} ]]; then cid=$CS_TOKEN_CLIENT_ID
  else
    printf 'Client id for the token test: ' >&2
    IFS= read -r cid || die "No more input."
    cid=${cid%$'\r'}
  fi
  valid_word "$cid" || die "That client id is not valid."
  local -a proto=(--proto '=https')
  if [[ ${CS_KC_URL,,} == http://* ]]; then
    warn "The Keycloak address is plain http: the client secret would cross the network without encryption."
    confirm "Send the client secret over plain http anyway? (test networks only)" n CS_TOKEN_OVER_HTTP || { warn "Token test skipped."; return 0; }
    proto=()
  fi
  read_secret_file "$SECDIR/tok.secret" "Client secret of $cid"
  if (( DRYRUN )); then
    say "[dry-run] would request a token (client_credentials) from $CS_KC_URL/realms/$CS_KC_REALM/protocol/openid-connect/token and call the API."
    return 0
  fi
  code=$(curl -sS "${proto[@]+"${proto[@]}"}" -o "$SECDIR/tok.json" -w '%{http_code}' --max-time 20 \
           --data-urlencode "grant_type=client_credentials" \
           --data-urlencode "client_id=$cid" \
           --data-urlencode "client_secret@$SECDIR/tok.secret" \
           "$CS_KC_URL/realms/$CS_KC_REALM/protocol/openid-connect/token" 2>/dev/null) || code=000
  say "  Token request: HTTP $code"
  if [[ $code != 200 ]]; then warn "No token. Check the client id, the secret and that the client has service accounts enabled."; return 0; fi
  tok=$(sed -n 's/.*"access_token" *: *"\([^"]*\)".*/\1/p' "$SECDIR/tok.json")
  [[ -n $tok ]] || { warn "The answer held no access_token."; return 0; }
  ( umask 077; printf 'Authorization: Bearer %s\n' "$tok" > "$SECDIR/tok.hdr" )
  tok=""
  code=$(curl_code "http://127.0.0.1:$api_port/v1/admin/me" -H "@$SECDIR/tok.hdr")
  say "  API call with the token (GET /v1/admin/me): HTTP $code"
  case $code in
    200|403) say "  The API accepted the token (403 only means this client has no admin rights)." ;;
    401) warn "The API refused the token: the issuer or the audience (Authentication__Audience) does not match." ;;
    *) warn "Unexpected status." ;;
  esac
}
