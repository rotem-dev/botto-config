# shellcheck shell=bash
set +x    # never trace (also when this file is sourced alone)
# overlay: a private, git-ignored kustomize overlay made from the answers. Sourced by configsvc.sh.
# It follows deploy/k8s/overlays/test: same patches, with the placeholders filled in and the exposure mode applied.
# Everything written here is non-secret (host names, ports, image names, Keycloak address).

overlay_dir() { printf '%s/deploy/k8s/overlays/local-%s' "$REPO_ROOT" "$CS_NAMESPACE"; }

# ---- images -----------------------------------------------------------------------------------------------
# Highest x.y.z tag of the API image, found with the anonymous GHCR token flow (public images need no login).
# The anonymous token goes to curl in a header file, not on the command line.
latest_image_tag() {
  local owner=$1 tok tags
  init_secdir
  tok=$(curl -fsS --max-time 15 "https://ghcr.io/token?service=ghcr.io&scope=repository:$owner/botto-config-api:pull" 2>/dev/null \
          | sed -n 's/.*"token" *: *"\([^"]*\)".*/\1/p') || return 1
  [[ -n $tok ]] || return 1
  ( umask 077; printf 'Authorization: Bearer %s\n' "$tok" > "$SECDIR/ghcr.hdr" )
  tok=""
  tags=$(curl -fsS --max-time 15 -H "@$SECDIR/ghcr.hdr" "https://ghcr.io/v2/$owner/botto-config-api/tags/list?n=1000" 2>/dev/null \
          | tr ',' '\n' | sed -n 's/.*"\([0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*\)".*/\1/p' | sort -V | tail -n 1) || return 1
  [[ -n $tags ]] || return 1
  printf '%s' "$tags"
}

# ---- questions --------------------------------------------------------------------------------------------
ask_overlay_basics() {
  local found=""
  ask CS_KC_URL "Keycloak base URL (with /auth if your Keycloak uses it, no trailing slash)" "" valid_url
  CS_KC_URL=${CS_KC_URL%/}
  ask CS_KC_REALM "Keycloak realm" "" valid_word
  ask CS_UI_CLIENT_ID "Keycloak client id of the admin UI" "configuration-admin-ui" valid_word
  ask CS_API_AUDIENCE "API audience (the aud claim the API requires)" "configuration-api" valid_word
  ask CS_SYNC_CLIENT_ID "Client id of the registry-sync client" "configuration-registry-sync" valid_word
  ask CS_IMAGE_OWNER "GitHub owner (lower case) of ghcr.io/<owner>/botto-config-api" "" valid_owner
  if [[ -z ${CS_IMAGE_VERSION:-} ]]; then
    found=$(latest_image_tag "$CS_IMAGE_OWNER" 2>/dev/null || true)
    if [[ -n $found ]]; then say "Latest release tag found on ghcr.io: $found"; else say "Could not look up the latest tag (no network, or no release). Please type the version."; fi
  fi
  ask CS_IMAGE_VERSION "Image version (for example 0.2.0)" "$found" valid_word
  CS_IMAGE_VERSION=${CS_IMAGE_VERSION#v}
  ask CS_ENV_NAME "Environment name shown in the UI band" "test" valid_word
  ask CS_ENV_KIND "Environment kind (dev, test or production)" "test" valid_kind
  ask CS_API_REPLICAS "Replicas of the API and the UI" "2" valid_replicas
}

# validate_overlay_basics: the overlay values may come from the environment or the answers file without passing "ask".
# They go into YAML, so they get the same checks as the questions before anything is written.
validate_overlay_basics() {
  local pair k fn
  CS_KC_URL=${CS_KC_URL%/}
  CS_IMAGE_VERSION=${CS_IMAGE_VERSION#v}
  for pair in CS_KC_URL:valid_url CS_KC_REALM:valid_word CS_UI_CLIENT_ID:valid_word CS_API_AUDIENCE:valid_word \
              CS_SYNC_CLIENT_ID:valid_word CS_IMAGE_OWNER:valid_owner CS_IMAGE_VERSION:valid_word CS_ENV_NAME:valid_word \
              CS_ENV_KIND:valid_kind CS_API_REPLICAS:valid_replicas; do
    k=${pair%%:*}; fn=${pair#*:}
    "$fn" "${!k-}" || die "The value of $k is not valid. Fix it in the answers file or the environment, or run: configsvc.sh overlay"
  done
}

ask_overlay_answers() {
  ask_overlay_basics
  ask_exposure
}

ask_exposure() {
  local def
  ask CS_UI_HOST "Host name of the admin UI (public name)" "" valid_hostname
  ask CS_API_HOST "Host name of the API (public name)" "" valid_hostname
  say "How is the service reached?"
  say "  a) Traefik Ingress with a TLS secret (you have a certificate and key file)"
  say "  b) Traefik Ingress, plain http, behind a load balancer that ends TLS"
  say "  c) k3s ServiceLB ports, for an external load balancer that forwards http to the node"
  ask CS_EXPOSE_MODE "Exposure mode (a, b or c)" "a" valid_mode
  case $CS_EXPOSE_MODE in
    a|b)
      ask CS_INGRESS_CLASS "Ingress class" "traefik" valid_dns1123
      def=ingress-nginx
      [[ $CS_INGRESS_CLASS != traefik ]] || def=kube-system
      ask CS_INGRESS_NS "Namespace of the ingress controller (allowed to reach the API on 8080)" "$def" valid_dns1123
      if [[ $CS_EXPOSE_MODE == a ]]; then ask CS_TLS_SECRET "Name for the TLS Secret" "configuration-tls" valid_dns1123; fi ;;
    c)
      CS_INGRESS_NS=${CS_INGRESS_NS:-kube-system}
      valid_dns1123 "$CS_INGRESS_NS" || die "CS_INGRESS_NS is not a valid Kubernetes name."
      ask CS_NODE_IP "Private IP address of this node (for example 10.0.0.5)" "" valid_ipv4
      ask CS_LB_IP "Private IP address of the external load balancer (for example 10.0.0.9)" "" valid_ipv4
      ask CS_UI_PORT "Node port for the UI (the load balancer forwards http here)" "8081" valid_port
      ask CS_API_PORT "Node port for the API" "8082" valid_port
      [[ $CS_UI_PORT != "$CS_API_PORT" ]] || die "The UI and the API need two different ports."
      case "$CS_UI_PORT $CS_API_PORT" in
        *" 80"|*" 443"|"80 "*|"443 "*) warn "Ports 80 and 443 are used by Traefik's own ServiceLB. Pick other ports unless Traefik is disabled." ;;
      esac ;;
  esac
}

# ---- writing the overlay ----------------------------------------------------------------------------------
emit_ingress_patches() {
  local mode=$CS_EXPOSE_MODE which name h ep=web
  if [[ $mode == c ]]; then
    cat <<'EOT'
  # Mode c: no Ingress. The two LoadBalancer Services in exposure-lb.yaml carry the traffic.
  - target: {kind: Ingress, name: configuration-api}
    patch: |-
      $patch: delete
      apiVersion: networking.k8s.io/v1
      kind: Ingress
      metadata:
        name: configuration-api
  - target: {kind: Ingress, name: configuration-admin-ui}
    patch: |-
      $patch: delete
      apiVersion: networking.k8s.io/v1
      kind: Ingress
      metadata:
        name: configuration-admin-ui
EOT
    return 0
  fi
  [[ $mode != a ]] || ep=websecure
  for which in api ui; do
    name=configuration-api; h=$CS_API_HOST
    if [[ $which == ui ]]; then name=configuration-admin-ui; h=$CS_UI_HOST; fi
    cat <<EOT
  - target: {kind: Ingress, name: $name}
    patch: |-
      - op: replace
        path: /spec/ingressClassName
        value: "$CS_INGRESS_CLASS"
      - op: replace
        path: /spec/rules/0/host
        value: "$h"
EOT
    if [[ $mode == a ]]; then
      cat <<EOT
      - op: replace
        path: /spec/tls/0/hosts/0
        value: "$h"
      - op: replace
        path: /spec/tls/0/secretName
        value: "$CS_TLS_SECRET"
EOT
    else
      cat <<'EOT'
      - op: remove
        path: /spec/tls
EOT
    fi
    if [[ $CS_INGRESS_CLASS == traefik ]]; then
      if [[ $which == api ]]; then
        cat <<EOT
      - op: add
        path: /metadata/annotations/traefik.ingress.kubernetes.io~1router.entrypoints
        value: $ep
EOT
      else
        cat <<EOT
      - op: add
        path: /metadata/annotations
        value:
          traefik.ingress.kubernetes.io/router.entrypoints: $ep
EOT
      fi
    fi
  done
}

emit_policy_patch() {
  cat <<EOT
  # Port 8080 of the API is reachable from the ingress controller's namespace.
  - target: {kind: NetworkPolicy, name: configuration-api}
    patch: |-
      - op: replace
        path: /spec/ingress/0/from/0/namespaceSelector/matchLabels/kubernetes.io~1metadata.name
        value: "$CS_INGRESS_NS"
EOT
  if [[ $CS_EXPOSE_MODE == c ]]; then
    cat <<EOT
  # Mode c: kube-router rejects traffic that comes from outside the cluster unless a rule names its source. On the first
  # real run the API refused the load balancer's traffic until this rule existed, so keep it. It is also a second layer
  # (defense in depth) next to loadBalancerSourceRanges on the Services: the load balancer and the node itself may reach the
  # API on 8080. The UI has no NetworkPolicy.
  - target: {kind: NetworkPolicy, name: configuration-api}
    patch: |-
      - op: add
        path: /spec/ingress/-
        value:
          from:
            - ipBlock: {cidr: "$CS_LB_IP/32"}
EOT
    if [[ $CS_NODE_IP != "$CS_LB_IP" ]]; then printf '            - ipBlock: {cidr: "%s/32"}\n' "$CS_NODE_IP"; fi
    cat <<'EOT'
          ports:
            - {protocol: TCP, port: 8080}
EOT
  fi
}

emit_kustomization() {
  local res="  - ../../base" extra=""
  if [[ $CS_EXPOSE_MODE == c ]]; then res+=$'\n  - exposure-lb.yaml'; fi
  if [[ ${CS_KC_URL,,} == http://* ]]; then extra="      - Authentication__RequireHttpsMetadata=false"; fi
  cat <<EOT
# GENERATED by deploy/scripts/configsvc.sh ($(date -u +%Y-%m-%dT%H:%MZ)). Private and git-ignored. Holds no secrets.
# Change the answers and run "configsvc.sh overlay" again instead of editing by hand.
apiVersion: kustomize.config.k8s.io/v1beta1
kind: Kustomization
namespace: $CS_NAMESPACE
resources:
$res
components:
  - ../../components/admin-ui
images:
  - name: configuration-api
    newName: ghcr.io/$CS_IMAGE_OWNER/botto-config-api
    newTag: "$CS_IMAGE_VERSION"
  - name: configuration-admin-ui
    newName: ghcr.io/$CS_IMAGE_OWNER/botto-config-admin-ui
    newTag: "$CS_IMAGE_VERSION"
configMapGenerator:
  - name: configuration-api
    behavior: merge
    literals:
      - Authentication__Authority=$CS_KC_URL/realms/$CS_KC_REALM
      - Authentication__Audience=$CS_API_AUDIENCE
      - Service__EnvironmentName=$CS_ENV_NAME
      - Notifications__PollIntervalMs=1000
      - KeycloakSync__ClientId=$CS_SYNC_CLIENT_ID
      - Authorization__OrganizationClaimsEnabled=false
$extra
  - name: configuration-admin-ui
    literals:
      - UI_ENVIRONMENT_NAME=$CS_ENV_NAME
      - UI_ENVIRONMENT_KIND=$CS_ENV_KIND
      - UI_KEYCLOAK_AUTHORITY=$CS_KC_URL/realms/$CS_KC_REALM
      - UI_KEYCLOAK_CLIENT_ID=$CS_UI_CLIENT_ID
      - UI_API_UPSTREAM=configuration-api.$CS_NAMESPACE.svc.cluster.local:80
patches:
  # No External Secrets Operator: the two Secrets are made by "configsvc.sh secrets".
  - target: {kind: ExternalSecret, name: configuration-db}
    patch: |-
      \$patch: delete
      apiVersion: external-secrets.io/v1beta1
      kind: ExternalSecret
      metadata:
        name: configuration-db
  - target: {kind: ExternalSecret, name: configuration-keycloak-sync}
    patch: |-
      \$patch: delete
      apiVersion: external-secrets.io/v1beta1
      kind: ExternalSecret
      metadata:
        name: configuration-keycloak-sync
  - target: {kind: Deployment, name: configuration-api}
    patch: |-
      - op: replace
        path: /spec/replicas
        value: $CS_API_REPLICAS
  - target: {kind: Deployment, name: configuration-admin-ui}
    patch: |-
      - op: replace
        path: /spec/replicas
        value: $CS_API_REPLICAS
EOT
  emit_ingress_patches
  emit_policy_patch
}

emit_lb_services() {
  cat <<EOT
# GENERATED by deploy/scripts/configsvc.sh (exposure mode c). k3s ServiceLB opens these ports on the node.
# Point the external load balancer at http://$CS_NODE_IP:$CS_UI_PORT (UI) and http://$CS_NODE_IP:$CS_API_PORT (API).
# WARNING (Not tested): these two ports speak plain http on EVERY address of the node. loadBalancerSourceRanges lets only
# the load balancer ($CS_LB_IP) in through ServiceLB. Also keep a firewall in front of the node. The UI has no NetworkPolicy.
# Each LoadBalancer Service also gets a NodePort (30000-32767) on every node address, which loadBalancerSourceRanges does not
# protect. Block those node ports (or the whole range) from outside the node, or allow only $CS_LB_IP.
# Optional: label the node(s) that should open the ports: kubectl label node NODE_NAME svccontroller.k3s.cattle.io/enablelb=true
# (once any node has that label, ServiceLB runs only on labelled nodes).
apiVersion: v1
kind: Service
metadata:
  name: configuration-api-lb
spec:
  type: LoadBalancer
  loadBalancerSourceRanges:
    - "$CS_LB_IP/32"
  selector:
    app.kubernetes.io/name: configuration-api
  ports:
    - name: http
      port: $CS_API_PORT
      targetPort: http
---
apiVersion: v1
kind: Service
metadata:
  name: configuration-admin-ui-lb
spec:
  type: LoadBalancer
  loadBalancerSourceRanges:
    - "$CS_LB_IP/32"
  selector:
    app.kubernetes.io/name: configuration-admin-ui
  ports:
    - name: http
      port: $CS_UI_PORT
      targetPort: http
EOT
}

write_overlay() {
  local d; d=$(overlay_dir)
  if (( DRYRUN )); then
    say "[dry-run] would write $d/kustomization.yaml:"
    emit_kustomization | sed 's/^/    /'
    if [[ $CS_EXPOSE_MODE == c ]]; then say "[dry-run] would write $d/exposure-lb.yaml:"; emit_lb_services | sed 's/^/    /'; fi
    return 0
  fi
  mkdir -p -- "$d"
  emit_kustomization > "$d/kustomization.yaml"
  if [[ $CS_EXPOSE_MODE == c ]]; then emit_lb_services > "$d/exposure-lb.yaml"; else rm -f -- "$d/exposure-lb.yaml"; fi
  say "Wrote the private overlay: $d (git-ignored)"
}

# ---- render and summary -----------------------------------------------------------------------------------
# render_overlay: renders to $SECDIR/render.yaml and prints kinds, names, images and hosts.
render_overlay() {
  local d out; d=$(overlay_dir)
  [[ -f $d/kustomization.yaml ]] || die "No overlay yet. Run: configsvc.sh overlay"
  init_secdir
  out="$SECDIR/render.yaml"
  kc kustomize "$d" > "$out" || die "kubectl kustomize failed for $d. Read the message above."
  say "Rendered objects (kind, name):"
  awk '
    function flush() { if (kind != "") printf "  %-24s %s\n", kind, name; kind = ""; name = ""; meta = 0 }
    /^---/ { flush(); next }
    /^kind:/ { kind = $2 }
    /^metadata:/ { meta = 1; next }
    /^[a-z]/ { meta = 0 }
    meta && /^  name:/ { name = $2; meta = 0 }
    END { flush() }' "$out"
  say "Images:"
  { grep -E '^[[:space:]]+image:' "$out" | sed 's/.*image: *//' | sort -u | sed 's/^/  /'; } || true
  say "Hosts:"
  { grep -E 'host: ' "$out" | sed 's/.*host: *//' | tr -d '"' | sort -u | sed 's/^/  /'; } || true
  if grep -q 'type: LoadBalancer' "$out"; then
    say "LoadBalancer ports:"
    awk '/^---/ {s=0} /^kind: Service$/ {s=1} s && /^ +port: [0-9]+/ {print "  " $2}' "$out" | sort -u
  fi
}

keycloak_check() {
  local url="$CS_KC_URL/realms/$CS_KC_REALM/.well-known/openid-configuration" ns=$CS_NAMESPACE out code=""
  ns_exists || ns=default
  say "Checking from inside the cluster that Keycloak answers: $url"
  say "(A 'would violate PodSecurity' warning is harmless: it is a short-lived curl pod.)"
  # The image is pinned by tag only. A digest was not added because it cannot be checked offline; add @sha256:... after you verify it.
  local pod="cs-kc-check-$$" image=curlimages/curl:8.11.1
  if (( DRYRUN )); then
    dry "${KC[@]}" -n "$ns" run "$pod" --rm -i --restart=Never --quiet --pod-running-timeout=60s "--image=$image" -- curl -sS -o /dev/null -w '%{http_code}' --max-time 15 "$url"
    dry "${KC[@]}" -n "$ns" delete pod "$pod" --ignore-not-found
    return 0
  fi
  CLEAN_POD="$ns/$pod"
  out=$(kc -n "$ns" run "$pod" --rm -i --restart=Never --quiet --pod-running-timeout=60s "--image=$image" -- \
          curl -sS -o /dev/null -w '%{http_code}' --max-time 15 "$url" 2>/dev/null < /dev/null) || out=""
  kc -n "$ns" delete pod "$pod" --ignore-not-found >/dev/null 2>&1 || true
  CLEAN_POD=""
  if [[ $out =~ ([0-9]{3}) ]]; then code=${BASH_REMATCH[1]}; fi
  if [[ $code == 200 ]]; then say "Keycloak answered 200 from inside the cluster."
  else warn "Keycloak did not answer 200 from inside the cluster (got: ${code:-no answer}). Check the URL, the realm, and DNS or firewall rules for the pods."; fi
}

keycloak_reminder() {
  cat <<EOT

Keycloak: set these on the client "$CS_UI_CLIENT_ID" (realm $CS_KC_REALM), or sign-in fails with "Invalid parameter: redirect_uri":
  Valid redirect URIs:             https://$CS_UI_HOST/*
  Valid post logout redirect URIs: https://$CS_UI_HOST/*
  Web origins:                     https://$CS_UI_HOST
EOT
}

help_overlay() { cat <<'EOT'
configsvc.sh overlay

  Asks for the Keycloak address, realm, client ids, image owner and version (the latest release tag is looked up
  on ghcr.io without a token), the host names and the exposure mode (a, b or c). Writes a private overlay to
  deploy/k8s/overlays/local-<namespace>/ (git-ignored), renders it with "kubectl kustomize" and prints a summary
  (kinds, names, images, hosts). Offers a Keycloak reachability check from inside the cluster and prints the
  exact Keycloak client settings. Nothing is applied to the cluster.
  Answers: CS_KC_URL, CS_KC_REALM, CS_UI_CLIENT_ID, CS_API_AUDIENCE, CS_SYNC_CLIENT_ID, CS_IMAGE_OWNER,
  CS_IMAGE_VERSION, CS_ENV_NAME, CS_ENV_KIND, CS_API_REPLICAS, CS_UI_HOST, CS_API_HOST, CS_EXPOSE_MODE,
  CS_INGRESS_CLASS, CS_INGRESS_NS, CS_TLS_SECRET, CS_NODE_IP, CS_LB_IP, CS_UI_PORT, CS_API_PORT.
EOT
}

cmd_overlay() {
  step "Overlay"
  show_target
  ask_overlay_answers
  write_overlay
  if (( ! DRYRUN )); then render_overlay; fi
  if [[ $CS_EXPOSE_MODE == c ]]; then print_nginx_hint; fi
  if confirm "Check from inside the cluster that Keycloak is reachable?" y; then keycloak_check; fi
  keycloak_reminder
  save_answers
}
