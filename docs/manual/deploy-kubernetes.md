# Configuration Service: deploy to the on-premise TEST cluster (Kubernetes)

For: the owner, or whoever runs the test server.

Other manuals: [start page](README.md) | [service manual](service-manual.md) | [Keycloak guide](keycloak-guide.md) |
[admin UI manual](admin-ui-manual.md) | [client manual](client-manual.md) | [deploy/README.md](../../deploy/README.md)

This guide takes you from nothing to a working Configuration Service on your **test** Kubernetes cluster. Do one step at a time. Each step
says **where** to run it, **what to run**, **what you should see**, and **what to do if you do not**. Do not skip ahead: later steps
need the results of earlier steps.

Nothing in this guide was run against a real cluster. Every place where that matters is marked **Not tested**. The manifests were
rendered with `kubectl kustomize` (see section 19), and the database queries were run against the local dev database. The rest is
written from the repository and from the documentation of Kubernetes, k3s, Traefik and PostgreSQL. Expect to meet small differences, and
read the "If not" line of the step when you do.

## Contents

0. [How to read this guide](#0-how-to-read-this-guide)
1. [Before you start: tools and the right cluster](#1-before-you-start-tools-and-the-right-cluster)
2. [Collect the facts](#2-collect-the-facts)
3. [Look at the cluster (k3s, Traefik, network rules)](#3-look-at-the-cluster-k3s-traefik-network-rules)
4. [How the images reach the cluster](#4-how-the-images-reach-the-cluster)
5. [Create the namespace](#5-create-the-namespace)
6. [Keycloak side (do this early)](#6-keycloak-side-do-this-early)
7. [PostgreSQL: database, roles, extension](#7-postgresql-database-roles-extension)
8. [Kubernetes Secrets](#8-kubernetes-secrets)
9. [Choose how people reach the service (Ingress and TLS)](#9-choose-how-people-reach-the-service-ingress-and-tls)
10. [Fill in the test overlay and render it](#10-fill-in-the-test-overlay-and-render-it)
11. [Deploy: migrate first, then the API and the UI](#11-deploy-migrate-first-then-the-api-and-the-ui)
12. [Verify everything](#12-verify-everything)
13. [What is inside the manifests: probes, resources, network rules](#13-what-is-inside-the-manifests-probes-resources-network-rules)
14. [Backup and restore](#14-backup-and-restore)
15. [Upgrade and rollback](#15-upgrade-and-rollback)
16. [Security notes](#16-security-notes)
17. [Production later: what changes](#17-production-later-what-changes)
18. [Problems and fixes](#18-problems-and-fixes)
19. [What was checked, and the "Not tested" list](#19-what-was-checked-and-the-not-tested-list)

---

## 0. How to read this guide

**Words.**
- **Cluster**: the group of servers that runs Kubernetes. **Node**: one server of it. **Pod**: one running copy of a container.
- **Namespace**: a folder inside the cluster. The service gets its own: `configuration-test`.
- **Secret**: Kubernetes' place for passwords. **ConfigMap**: its place for normal (non-secret) settings.
- **Job**: runs once and ends. **CronJob**: a Job on a schedule. **Deployment**: keeps pods running.
- **Ingress**: the front door. It takes web traffic from your network and sends it to the right service. On k3s the front door is **Traefik**.
- **kubectl**: the command-line tool for Kubernetes.

**Where to run.** There are two places:
- **Admin shell**: a Linux-style shell (bash) on a computer that can reach the cluster, with `kubectl` and a copy of this repository.
  This can be the cluster server itself, a Linux PC, or WSL or Git Bash on Windows. Almost all commands run here.
  All "Admin shell" commands run from the **repository folder** unless the step says otherwise.
- **PowerShell**: only for the two check scripts in section 12 (`verify-tokens.ps1` and the sample). They run on your Windows PC.

**Placeholders.** Words in angle brackets are for you to replace. Do not type the brackets.

| Placeholder | Meaning |
|---|---|
| `<PG_NAMESPACE>` | the namespace where the existing PostgreSQL (`postgres-0`) runs |
| `<UI_HOST>` | the name people type for the admin UI, for example `config-admin.test.local` |
| `<API_HOST>` | the name applications use for the API, for example `config-api.test.local` |
| `<KEYCLOAK_HOST>` | the host name of Keycloak only, **without** `https://` and without a path, for example `keycloak.test.local` |
| `<KEYCLOAK_BASE>` | `https://<KEYCLOAK_HOST>`, plus the path prefix `/auth` if your Keycloak has one (without `/realms/...`), for example `https://keycloak.test.local` |
| `<REALM>` | the realm name for test |
| `<OWNER>` | the GitHub account that owns the repository (lower case) |
| `<TAG>` | the image version, for example `0.3.0` |

**Rules that keep you safe.**
- Never type a password or secret on a command line. This guide uses prompts that do not show what you type.
- Never put a secret in a file inside the repository, and never commit one.
- Keep the namespace name `configuration-test` unless you have a reason. If you change it, change it in the overlay too (section 10).

---

## 1. Before you start: tools and the right cluster

### Step 1.1. Check your tools

**Where:** Admin shell.

```bash
kubectl version --client
openssl version
git --version
```

**You should see:** a `Client Version`, an OpenSSL version (1.1.1 or newer), and a git version. The built-in kustomize (a tool that
builds the final files from the base and the overlay) comes with `kubectl` 1.14 and newer.

**If not:** install the missing tool with your normal software process, then try again. The commands in this guide were written for
`kubectl` 1.36 (the version in this repository's checks). Older versions down to about 1.27 should work (**Not tested**).

### Step 1.2. Make sure you are on the TEST cluster

This step protects production. A wrong context (the saved "which cluster am I talking to") is how people change the wrong cluster.

**Where:** Admin shell.

```bash
kubectl config get-contexts
kubectl config current-context
kubectl cluster-info
```

**You should see:** the context marked with `*` is the one for your TEST cluster, and `cluster-info` shows the address of your test
server (for example `https://172.18.x.x:6443`).

**If not:** pick the right one with `kubectl config use-context <name>`. If you do not see your test cluster at all, copy its
kubeconfig file from the server (on k3s it is `/etc/rancher/k3s/k3s.yaml`; replace `127.0.0.1` in it with the server's address) and
use it with `export KUBECONFIG=<path>`. If the current context says `docker-desktop`, you are talking to Docker Desktop on your PC,
**not** your test server. Stop and fix this first.

To be extra safe, set the namespace choice only through `-n` in every command (this guide does that), and look at the server address
in `kubectl cluster-info` before each big step (steps 11 and 14).

---

## 2. Collect the facts

Write these down (a text note on your PC is fine, **not** secrets). You need them in later steps.

| Fact | Where to find it | Example |
|---|---|---|
| `<PG_NAMESPACE>` | `kubectl get statefulset -A` and look for `postgres` | `databases` |
| PostgreSQL version | step 7.1 (must be **15 or newer**) | 16.x |
| `<KEYCLOAK_HOST>` and `<REALM>` | your Keycloak administrator. The realm for this service is proposed as `configuration-test` (not confirmed) | `keycloak.test.local` (host only), `configuration-test` |
| `<KEYCLOAK_BASE>` | `https://<KEYCLOAK_HOST>`, and `/auth` after it if your Keycloak has that prefix | `https://keycloak.test.local` |
| The Keycloak issuer | `<KEYCLOAK_BASE>/realms/<REALM>` | `https://keycloak.test.local/realms/configuration-test` |
| `<UI_HOST>`, `<API_HOST>` | you decide (section 9). They need DNS names or entries in the hosts files of the people who use them | |
| The registry and `<OWNER>` | section 4 | `ghcr.io`, `rotem-dev` |
| `<TAG>` | section 4 | `0.3.0` |

Test the issuer from your PC browser: open `<KEYCLOAK_BASE>/realms/<REALM>/.well-known/openid-configuration`. You should see
JSON with an `issuer` field. **The `issuer` text in that JSON is the exact value you must use** for `Authentication__Authority`. If it
differs from what you expected (for example it has `/auth`, or a different host name), use the one in the JSON.

---

## 3. Look at the cluster (k3s, Traefik, network rules)

### Step 3.1. Is it k3s?

**Where:** Admin shell.

```bash
kubectl get nodes -o wide
```

**You should see:** one or more nodes in `Ready`. For k3s, the `VERSION` column ends with `+k3s1` (or similar), and the `CONTAINER-RUNTIME`
is `containerd`. The `INTERNAL-IP` is the address of each node. Write down the node count: with more than one node, option (c) in
section 4 must be done on every node.

**If not:** if the version has no `k3s`, the cluster is another kind (kubeadm, RKE2, and so on). The guide still works, but: the ingress
class may not be `traefik` (see 3.2), and the image import command in section 4, option (c), is different.

### Step 3.2. Is Traefik there?

```bash
kubectl -n kube-system get pods,svc | grep -i traefik
kubectl get ingressclass
```

**You should see:** a `traefik` pod `Running`, a Service `traefik` of type `LoadBalancer` with an `EXTERNAL-IP` (for you probably
`172.18.x.x`), and an ingress class named `traefik`. **Write down that EXTERNAL-IP.** `<UI_HOST>` and `<API_HOST>` must point to it.

**If not:** Traefik may be switched off (k3s `--disable traefik`) and another ingress controller used. Use its class name in
section 10 instead of `traefik`, and its namespace instead of `kube-system` in the network rule patch. If there is no ingress
controller at all, read section 9, option D.

### Step 3.3. Does the cluster enforce NetworkPolicy?

A **NetworkPolicy** is a rule about which pods may talk to which pods. If the cluster does not enforce them, the rules in the manifests
do nothing (no harm, but no protection either). k3s enforces them with its built-in controller (kube-router), unless it was started
with `--disable-network-policy`.

**Where:** on the k3s **server** (SSH).

```bash
sudo cat /etc/rancher/k3s/config.yaml 2>/dev/null
ps -o args= -C k3s | tr ' ' '\n' | grep -i network
```

**You should see:** nothing about `disable-network-policy`. (**Not tested**: the exact output differs between installs.)

**A real test (optional, 3 minutes), Admin shell:**

```bash
kubectl create namespace np-test
kubectl -n np-test run web --image=nginx:stable-alpine --port=80
kubectl -n np-test expose pod web --port=80
kubectl -n np-test wait --for=condition=Ready pod/web --timeout=120s
kubectl -n np-test run probe --rm -i --restart=Never --image=busybox:stable -- wget -q -O- -T 3 http://web | head -3
```
You should see the nginx welcome page text. Now block everything and try again:

```bash
kubectl -n np-test apply -f - <<'EOF'
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata: {name: deny-all}
spec: {podSelector: {}, policyTypes: [Ingress]}
EOF
kubectl -n np-test run probe2 --rm -i --restart=Never --image=busybox:stable -- wget -q -O- -T 3 http://web
```
**You should see:** `wget: download timed out`. That proves rules are enforced. If you still see the nginx page, rules are **not**
enforced on this cluster. Clean up in both cases: `kubectl delete namespace np-test`.

**If not:** if `ps` or the config file shows `disable-network-policy`, or the second `wget` still shows the page, the rules are not enforced. The manifests still work, but the
protection is missing: tell the cluster admin before real use. If `Forbidden` appears on `create namespace`, your account may not create namespaces: skip this test. If the nginx pod never
becomes ready, the cluster cannot pull the image (see the next paragraph).

**If the images cannot be pulled** (no internet on the cluster): use any small web image and any image with `wget` that you already have. **Not tested.**

---

## 4. How the images reach the cluster

The service has two images, both built from this repository:

| Image | Name on GitHub's registry |
|---|---|
| API (and the jobs) | `ghcr.io/<OWNER>/botto-config-api` |
| Admin UI | `ghcr.io/<OWNER>/botto-config-admin-ui` |

The release workflow (`.github/workflows/release-images.yml`) builds them when a version tag such as `v0.3.0` is pushed. Each image gets
two tags: `0.3.0` and `sha-<12 characters of the commit>`. There is **no** `latest` tag, on purpose.

**Always use a fixed version tag (or a digest), never a moving name.** "Digest" is the exact fingerprint of an image
(`sha256:...`). A version tag is simple and good enough for test. A digest is stronger because nobody can change what it points to.

**Choose one option. Recommended: (a).**

| | Option | Good | Bad |
|---|---|---|---|
| (a) | **Public GHCR images** (recommended) | No registry to run. No secret in the cluster. Same images as production later. | The cluster needs internet access to `ghcr.io`. The packages must be set to **Public** once on GitHub. The images exist only after a release tag was pushed. |
| (b) | A private registry on your network, with an `imagePullSecret` | Works without internet on the cluster. You control access. | You must run and maintain a registry. One more secret. |
| (c) | No registry: `docker save`, then import on every node | Works with no network at all, and with images built on your PC today. | Manual. Every node needs the import. Every upgrade repeats it. Easy to forget a node. |

### Option (a): public GHCR images

**Where:** your browser, on GitHub (only once, after the first release). Open each of the two packages (your profile, **Packages**),
**Package settings**, **Change visibility**, **Public**. Then check from the cluster:

**Where:** Admin shell.

```bash
kubectl run pulltest --rm -i --restart=Never --image=ghcr.io/<OWNER>/botto-config-admin-ui:<TAG> --command -- true
```
**You should see:** the pod runs and ends (the command `true` may not exist in the image; an error from the container start, such as
`executable file not found`, still proves the **pull** worked). `ErrImagePull` or `ImagePullBackOff` means the pull failed: run
`kubectl describe pod pulltest` and read the Events. Delete it afterwards: `kubectl delete pod pulltest --ignore-not-found`.

**If it fails:** `unauthorized` or `403`: the package is still private. `no such host` or timeout: the cluster has no internet or no DNS
for `ghcr.io`: use option (b) or (c).

Nothing more to do. The overlay in section 10 already names `ghcr.io/rotem-dev/botto-config-api` and `...-admin-ui`. Change `rotem-dev` only if the
account differs.

### Option (b): a private registry on your network

1. Get the images into your registry (a machine that can pull from GHCR or build locally: `docker pull`, `docker tag`, `docker push`).
   Use the same version tags.
2. Create the pull secret. **Where:** Admin shell (section 5 must be done first). The password is typed at a hidden prompt:

   The password is never put on a command line (a command line is visible to other users of the machine). It goes into a small
   `.dockerconfigjson` file that only you can read. The file is made in a folder on `/dev/shm` (memory, not disk) where that exists:

   ```bash
   OLD_UMASK=$(umask); umask 077
   DCJ=$(mktemp -d /dev/shm/regcfg.XXXXXX 2>/dev/null || mktemp -d)
   read -rp 'Registry user: ' REGUSER
   read -rsp 'Registry password: ' REGPW; echo
   AUTH=$(printf '%s:%s' "$REGUSER" "$REGPW" | base64 | tr -d '\n')
   printf '{"auths":{"<REGISTRY_HOST>":{"auth":"%s"}}}' "$AUTH" > "$DCJ/.dockerconfigjson"
   unset REGUSER REGPW AUTH
   kubectl -n configuration-test create secret generic registry-pull \
     --type=kubernetes.io/dockerconfigjson --from-file=.dockerconfigjson="$DCJ/.dockerconfigjson"
   shred -u "$DCJ/.dockerconfigjson"; rmdir "$DCJ"; umask "$OLD_UMASK"
   ```
   **You should see:** `secret/registry-pull created`. (`shred` is best effort on journaling file systems and SSDs; that is why the file is kept on `/dev/shm`.)
3. Tell the service accounts to use it. The API, the jobs and the UI use the service accounts `configuration-api` and `configuration-admin-ui`. After the first apply (section 11), run:

   ```bash
   kubectl -n configuration-test patch serviceaccount configuration-api -p '{"imagePullSecrets":[{"name":"registry-pull"}]}'
   kubectl -n configuration-test patch serviceaccount configuration-admin-ui -p '{"imagePullSecrets":[{"name":"registry-pull"}]}'
   ```
   (Better: add `imagePullSecrets` to the overlay with a patch, so that it stays after every apply. **Not tested.**)
4. In the overlay (section 10) set `newName` to `<REGISTRY_HOST>/<path>/botto-config-api` and the same for the UI.

**If not:** `unauthorized` or `ImagePullBackOff` on a pod: the user or password is wrong, `<REGISTRY_HOST>` in the file does not equal the host in the image name, or step 3 was not done
(`kubectl -n configuration-test describe pod <name>` shows the Events). Delete the Secret (`kubectl -n configuration-test delete secret registry-pull`) and make it again. If `/dev/shm` does not exist, `mktemp -d` uses the normal temp folder.

### Option (c): no registry (images built on your PC, copied to the nodes)

**Where:** your PC (build and save), then each node (import).

1. Build, on the PC with Docker, from the repository folder. Use a clear test tag such as `0.0.0-test1`:

   ```bash
   docker build -t configuration-api:0.0.0-test1 .
   docker build -f web/admin-ui/Dockerfile -t configuration-admin-ui:0.0.0-test1 .
   docker save configuration-api:0.0.0-test1 configuration-admin-ui:0.0.0-test1 -o configuration-images.tar
   ```
   **You should see:** the builds end with `naming to docker.io/library/...` and a file `configuration-images.tar` appears.
2. Copy it to **each** node (`scp configuration-images.tar <user>@<node>:`).
3. On **each** node (SSH), import it into the k3s container runtime. The `k8s.io` namespace is the one Kubernetes uses:

   ```bash
   sudo k3s ctr images import configuration-images.tar
   sudo k3s ctr images ls | grep configuration
   ```
   **You should see:** the import prints `docker.io/library/configuration-api:0.0.0-test1 ... done` and `ls` lists both images.
   (Older k3s versions need `sudo k3s ctr -n k8s.io images import ...`; try that if the first form lists nothing for Kubernetes.)
4. In the overlay (section 10): `newName: configuration-api` and `configuration-admin-ui` (no registry), `newTag: 0.0.0-test1`. Then set
   `imagePullPolicy: IfNotPresent` so Kubernetes never tries to pull. (A tag that is not `latest` already defaults to `IfNotPresent`. Say it
   anyway with this patch in the overlay, to be clear:)

   ```yaml
   patches:
     - target: {kind: Deployment}
       patch: |-
         - op: add
           path: /spec/template/spec/containers/0/imagePullPolicy
           value: IfNotPresent
   ```
   The Job and the two CronJobs also use the API image; add the same patch for `kind: Job` and `kind: CronJob` (the path for a
   CronJob is `/spec/jobTemplate/spec/template/spec/containers/0/imagePullPolicy`). **Not tested.**
5. Delete `configuration-images.tar` when done. It is only an image (no secrets), but it is large.

**If not:** if the pod shows `ErrImageNeverPull` or `ImagePullBackOff` with option (c), the import is missing on the node that the pod landed on: run step 3 on that node
(`kubectl -n configuration-test get pod -o wide` shows the node). `k3s: command not found` on a node: it is not k3s; import with that runtime's own tool (for example `ctr -n k8s.io images import`). `docker build` fails: read the first error line, and check you are in the repository folder.

---

## 5. Create the namespace

**Where:** Admin shell.

```bash
kubectl create namespace configuration-test
kubectl label namespace configuration-test pod-security.kubernetes.io/warn=restricted
kubectl get namespace configuration-test --show-labels
```

**You should see:** `namespace/configuration-test created` and the label in the list. The label makes Kubernetes **warn** (not block) if a
pod in this namespace is less strict than the "restricted" security standard. The service's pods are written to meet it (non-root, read-only
files, no extra rights). **Not tested** on a real cluster.

**If not:** `AlreadyExists` is fine. `Forbidden` means your account may not create namespaces: ask the cluster admin.

---

## 6. Keycloak side (do this early)

You need a client secret from Keycloak for step 8, so do this part first. The full, click-by-click procedure is in the
[Keycloak guide](keycloak-guide.md). **Do not repeat it here.** For this test environment you need these results:

| Item | Value for this environment | Keycloak guide |
|---|---|---|
| Realm | `<REALM>` (proposed: `configuration-test`) with Organizations on and an access token lifetime of at most 5 minutes | A1, section 6 |
| Client scope `configuration-api` | with an **audience mapper** that puts `configuration-api` into `aud`. The API refuses tokens without it | A3 |
| Client `configuration-api` and its role `platform-admin` | the audience client | A4 |
| Admin UI client `configuration-admin-ui` | public client, standard flow, PKCE `S256`. **Valid redirect URIs:** `https://<UI_HOST>/*`. **Valid post logout redirect URIs:** `https://<UI_HOST>/*`. **Web origins:** `https://<UI_HOST>`. No wildcard host | A6 |
| Registry-sync client `configuration-registry-sync` | confidential, service account on, the five read-only `realm-management` roles, scope `kc-admin-api` as Default. **Copy its client secret to your password manager** | A7 |
| One consumer client per application and tenant pair, for example `billing-acme` | as in the guide | A8 |
| Users and roles | real people through your normal process. The `platform-admin` role for the first administrator | A9 |
| Client `configuration-verify` and the test users | only if you want to run `verify-tokens.ps1` (section 12). Remove them afterwards if you can | section 3, A11 |

**Use the exact HTTPS address of the UI.** If the UI address is wrong here, sign-in ends with "Invalid redirect URI".

**The issuer must match.** The API compares the `iss` claim of every token with `Authentication__Authority`. If Keycloak is reached by
two different names (for example inside and outside), the token carries the name that the **browser** used. Use that one.

**The API pod must be able to reach and trust Keycloak.** The API downloads the signing keys from `<issuer>/.well-known/openid-configuration`
from **inside the cluster**. Two things can break this:
- The cluster DNS cannot resolve `<KEYCLOAK_HOST>`. Test in step 12.2.
- Keycloak uses a certificate from your internal CA or a self-signed one. The .NET runtime in the API image then rejects it, and every call
  fails with 401. The fix is to add your CA certificate to the pod (a ConfigMap with the CA file, mounted, and the environment variable
  `SSL_CERT_FILE` pointing to it). **This is not in the manifests, and it is Not tested.** Ask the platform team for the patch
  when you know your Keycloak uses a private CA.
- If your test Keycloak is plain `http://`: set `Authentication__RequireHttpsMetadata=false` in the overlay (test only). Browsers also
  refuse sign-in from an `https` UI to an `http` Keycloak in some setups. **Not tested.**

---

## 7. PostgreSQL: database, roles, extension

The service needs, inside your existing PostgreSQL:
- one **database**, `configuration`;
- three **roles** (a role is a database login):

| Role | Used by | May do |
|---|---|---|
| `configuration_owner` | the migration Job only | owns the database and the tables. Creates and changes tables. Not a superuser. |
| `configuration_api` | the API, registry sync, rotate-epoch | read and write the live tables; only add to history. Set by migrations 002, 003 and 004 |
| `configuration_retention` | the retention CronJob | read and delete old history (`change_set`), read `change_operation`. Nothing else. |

- the `citext` **extension** (case-insensitive text; the key names use it). It is created by migration 001 with `CREATE EXTENSION IF NOT EXISTS citext`.
  A normal user may not create most extensions. In PostgreSQL 13 and newer `citext` is marked "trusted", so the database owner may create it.
  To not depend on that, **a superuser (`postgres`) creates it once, now**, in step 7.4. The migration then finds it and does nothing.

**The roles must exist before the migration runs.** Migration 002 gives rights only to roles that exist at that moment. If you create a
role later, you must run the grant block of `002_grants.sql` again as `configuration_owner` (and the grant lines of 003 and 004).

### Step 7.1. Open psql inside the postgres pod

**Where:** Admin shell.

```bash
kubectl exec -it postgres-0 -n <PG_NAMESPACE> -- psql -U postgres
```

**You should see:** the prompt `postgres=#`. If the pod has several containers kubectl says which one it picked; that is fine.

**If not:** `password authentication failed` means the local login needs the admin password. In the pod the admin password is usually in the
environment variable `POSTGRES_PASSWORD`; do not print it. Use `kubectl exec -it postgres-0 -n <PG_NAMESPACE> -- sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" psql -U postgres'`.
If `Error from server (NotFound)`, the namespace in `-n` is wrong.

Everything in 7.2 to 7.5 is typed at this `postgres=#` prompt. Check the version first:

```sql
SHOW server_version;
```
**You should see** 15 or higher. The schema uses `NULLS NOT DISTINCT`, which needs PostgreSQL 15. With 14 or lower, **stop** and tell the
platform team. `SHOW log_statement;` should say `none` or `ddl`; if it says `all`, passwords sent as text would be logged, which is why we use `\password`.

### Step 7.2. Create the roles (without passwords)

```sql
CREATE ROLE configuration_owner     LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE;
CREATE ROLE configuration_api       LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE;
CREATE ROLE configuration_retention LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE;
```
**You should see:** `CREATE ROLE` three times. If a role exists already you see `already exists`: check with step 7.5 that it has the
settings above, and carry on.

### Step 7.3. Set the passwords (they are not shown)

`\password <role>` asks you twice for the new password. What you type is **not shown** and **not saved in your shell history**, and psql
sends it already scrambled (hashed), so the server log never holds the plain text. (A plain `ALTER ROLE ... PASSWORD 'text'` would put the
text in your history and maybe in the server log. Do not use it.)

Use a long random password for each role (32 or more characters). **Use only letters and digits**: the password goes into a connection string, where the characters `;` `=` `'` `"` and spaces break it. Make
them in your password manager, and keep them there: you type each of them once more in step 8.

```
\password configuration_owner
\password configuration_api
\password configuration_retention
```
**You should see:** `Enter new password for user "configuration_owner":` and `Enter it again:`, and no echo. Three times.

**If not:** `role "..." does not exist`: step 7.2 did not run for that role (list roles with `\du`). `Passwords didn't match`: you typed two different texts; run the same `\password` line again.
`permission denied`: you are not connected as `postgres` (step 7.1).

### Step 7.4. Create the database, close it to others, create citext

```sql
CREATE DATABASE configuration OWNER configuration_owner;
REVOKE ALL ON DATABASE configuration FROM PUBLIC;
GRANT CONNECT ON DATABASE configuration TO configuration_api, configuration_retention;
\c configuration
CREATE EXTENSION IF NOT EXISTS citext;
\dx
```
**You should see:** `CREATE DATABASE`, `REVOKE`, `GRANT`, then `You are now connected to database "configuration" as user "postgres".`,
`CREATE EXTENSION`, and a list that includes `citext`.

What each line does: the database belongs to the owner role, so the owner may create the schema `config` and the table `public.schema_migrations`
there (in PostgreSQL 15 and newer the database owner owns schema `public`). `REVOKE ... FROM PUBLIC` removes the default right of every
login to connect to this database. Only the two runtime roles (and the owner, as owner) may connect. The table grants are **not** done by hand: the
migrations do them (step 11.2). **Do not give the two runtime roles any more rights than this**; they must not own tables, create tables or reach other databases.

**If not:** `permission denied to create extension "citext"` means you are not connected as a superuser. `could not open extension control file`
means the `postgresql-contrib` part is missing in that image. The official `postgres` image has it. Ask the platform team.

### Step 7.5. Check the roles (shows no secrets)

Still in psql:

```sql
\c postgres
SELECT rolname, rolsuper, rolcreatedb, rolcreaterole, rolcanlogin, (rolpassword IS NOT NULL) AS has_password
FROM pg_authid WHERE rolname LIKE 'configuration%' ORDER BY 1;
SELECT datname, pg_get_userbyid(datdba) AS owner FROM pg_database WHERE datname = 'configuration';
```
**You should see** three rows, all with `rolsuper f`, `rolcreatedb f`, `rolcreaterole f`, `rolcanlogin t`, `has_password t`; and the database owner
`configuration_owner`. The query shows only "is there a password", never the password or its hash.

**If not:** fewer than three rows: run step 7.2 for the missing role. A role with `rolsuper t` or `rolcreatedb t`: `ALTER ROLE <name> NOSUPERUSER NOCREATEDB NOCREATEROLE;`.
`has_password f`: run step 7.3 for that role. A wrong owner: `ALTER DATABASE configuration OWNER TO configuration_owner;`. No database row: step 7.4 did not run.

Leave psql with `\q`.

### Step 7.6. Check that each role can log in over the network (passwords typed at a hidden prompt)

**Where:** Admin shell. This goes through the cluster name that the API will use, so it also proves the name and the password rules. Each command asks for the role's
password (not shown).

```bash
kubectl exec -it postgres-0 -n <PG_NAMESPACE> -- psql -h postgres.<PG_NAMESPACE>.svc.cluster.local -U configuration_api -d configuration -c 'SELECT current_user'
```
**You should see:** `current_user` = `configuration_api`. Repeat with `configuration_retention` and with `configuration_owner`.

**If not:** `password authentication failed`: you typed another password than in step 7.3, or `pg_hba.conf` does not allow the pod network (ask the platform team).
`no pg_hba.conf entry`: same. `database "configuration" does not exist`: step 7.4 did not run.

---

## 8. Kubernetes Secrets

Two Secrets are needed. The names and keys are fixed by the manifests:

| Secret | Keys | Used by |
|---|---|---|
| `configuration-db` | `ConnectionStrings__Configuration` (role `configuration_api`), `ConnectionStrings__Retention` (role `configuration_retention`), `ConnectionStrings__Migrations` (role `configuration_owner`) | API, retention, registry sync (api string); retention Job (retention string); migrate Job (owner string, **only** the migrate Job) |
| `configuration-keycloak-sync` | `KeycloakSync__ClientSecret` | the registry-sync CronJob |

(The base manifests describe these as External Secrets for Key Vault. The test overlay removes them, so Kubernetes does not need the External Secrets
Operator. See the overlay in section 10.)

The database host is the cluster DNS name `postgres.<PG_NAMESPACE>.svc.cluster.local` (the `postgres` Service). This works from any namespace. The
`postgres` Service is type LoadBalancer, but inside the cluster you use its normal cluster address, so the API **never** goes out to the outside address.

### Step 8.1. Write the secret files (tight permissions, outside the repository)

**Where:** Admin shell. `read -rsp` asks for a value and shows nothing; `printf` writes it into a file. The value is never printed and not saved in the history.

```bash
OLD_UMASK=$(umask); umask 077
mkdir -p ~/configuration-test-secrets && cd ~/configuration-test-secrets
HOST=postgres.<PG_NAMESPACE>.svc.cluster.local

read -rsp 'Password of configuration_api: ' PW; echo
printf 'Host=%s;Port=5432;Database=configuration;Username=configuration_api;Password=%s' "$HOST" "$PW" > ConnectionStrings__Configuration

read -rsp 'Password of configuration_retention: ' PW; echo
printf 'Host=%s;Port=5432;Database=configuration;Username=configuration_retention;Password=%s' "$HOST" "$PW" > ConnectionStrings__Retention

read -rsp 'Password of configuration_owner: ' PW; echo
printf 'Host=%s;Port=5432;Database=configuration;Username=configuration_owner;Password=%s' "$HOST" "$PW" > ConnectionStrings__Migrations

read -rsp 'Client secret of configuration-registry-sync (from Keycloak): ' PW; echo
printf '%s' "$PW" > KeycloakSync__ClientSecret
unset PW
umask "$OLD_UMASK"
ls -l
```
(The first line saves your old `umask` and the line before `ls` puts it back, so the rest of your shell session is not changed.)

**You should see:** four files, each `-rw-------` (only you can read them), and the prompts showing no text. `printf '%s'` adds no line
ending, which matters (a line ending inside a connection string breaks it).

**If not:** if the files are `-rw-r--r--`, `umask 077` did not apply: run `chmod 600 *`. If `read: Illegal option -s`, you are not in bash: run `bash` first.

The connection string uses the Npgsql defaults (`SSL Mode` is `Prefer`: TLS if the server offers it). If your PostgreSQL has TLS and a
certificate that the API pod trusts, you may add `;SSL Mode=Require`. **Not tested.** Never add `Trust Server Certificate=true` on a real network.

### Step 8.2. Create the Secrets in the cluster

**Where:** the same shell, same folder.

```bash
kubectl -n configuration-test create secret generic configuration-db \
  --from-file=ConnectionStrings__Configuration \
  --from-file=ConnectionStrings__Retention \
  --from-file=ConnectionStrings__Migrations

kubectl -n configuration-test create secret generic configuration-keycloak-sync \
  --from-file=KeycloakSync__ClientSecret
```
(`--from-file=<name>` uses the file name as the key. The file names above are the exact keys.)

**You should see:** `secret/configuration-db created` and `secret/configuration-keycloak-sync created`.

**If not:** `AlreadyExists`: delete it (`kubectl -n configuration-test delete secret <name>`) and run the command again. `No such file or directory`: you are not in the secrets folder (`cd ~/configuration-test-secrets`)
or step 8.1 did not finish. `namespaces "configuration-test" not found`: section 5. `Forbidden`: your account may not create Secrets here; ask the cluster admin.

### Step 8.3. Check them without showing them, then delete the files

```bash
kubectl -n configuration-test get secret configuration-db configuration-keycloak-sync \
  -o go-template='{{range .items}}{{.metadata.name}}{{"\n"}}{{range $k,$v := .data}}  {{$k}}  ({{len $v}} bytes, base64){{"\n"}}{{end}}{{end}}'
```
**You should see:** the key names with sizes, no values. (Do **not** use `-o yaml` or `-o json` on a secret: they print the values.)

**If not:** `NotFound`: step 8.2 did not create that Secret. A missing key name or a size of 0: delete the Secret, make the file again (step 8.1) and redo 8.2. Do not delete the files before this check passes.

Now remove the files and go back to the repository folder:

```bash
cd ~ && shred -u ~/configuration-test-secrets/* 2>/dev/null; rm -rf ~/configuration-test-secrets
```
Keep the passwords only in your password manager.

`shred` is best effort. On journaling file systems (ext4, XFS and others) and on SSDs it cannot promise that old copies are gone. Where you can, make the secret files in a memory
folder instead (for example `/dev/shm/configuration-test-secrets` in step 8.1: it never reaches the disk). If `shred` is not found, `rm -rf` is the fallback.

**Good to know.** A Kubernetes Secret is only base64, not encryption. People who may read Secrets in this namespace can read the passwords.
Give that right to as few people as possible. k3s can encrypt Secrets on disk (`--secrets-encryption` on the server; **Not tested**, ask the cluster admin).

**To change a password later:** change it in PostgreSQL (`\password <role>`), build the file again, then
`kubectl -n configuration-test create secret generic configuration-db ... --dry-run=client -o yaml | kubectl -n configuration-test apply -f -` (**Not tested**), then
`kubectl -n configuration-test rollout restart deploy/configuration-api`. Secrets read as environment variables are only read at pod start.

---

## 9. Choose how people reach the service (Ingress and TLS)

**This needs a decision from you.** The admin UI must be reached through HTTPS in real use. Reason: the sign-in uses PKCE (a secure code
exchange) in the browser, and browsers give the needed crypto functions only to HTTPS pages (and to `localhost`). Over plain `http://<UI_HOST>` sign-in is
expected to fail with a message about missing crypto support. **Not tested.** The sign-in cookie and the Keycloak settings also assume HTTPS.

Two names are used (you may use one name for both, see below):
- `<UI_HOST>`: people open this in the browser. The UI proxies `/v1/admin/` to the API, so the browser stays on this one address (same origin, no CORS).
- `<API_HOST>`: applications (the .NET client) call this. It publishes only `/v1`. Health and metrics (port 9090) are **never** published.

Both names must point to the Traefik address from step 3.2 (DNS records, or the hosts file of each PC for a quick test).

| Option | What it is | For | Against |
|---|---|---|---|
| **A. Traefik Ingress with a certificate from your internal CA** | You (or IT) create a certificate for the two names, signed by your company CA. Put it in a Secret. | Browsers that already trust the company CA show no warning. Closest to production. | You need access to the CA. |
| **B. Traefik Ingress with a self-signed certificate** | You make one certificate yourself (step 9.1). | Fast. No other tools. | Every browser and every application PC must be told to trust it, or shows warnings. The .NET client refuses it. |
| **C. cert-manager** | A cluster add-on that makes and renews certificates by itself (from a CA you give it). | No manual renewal. | An add-on to install and run. **Not installed here, not in the manifests, Not tested.** Check: `kubectl get crd \| grep cert-manager`. |
| **D. Plain HTTP, no TLS** | Remove `tls` from the ingresses. | Simplest for the API only. | **The admin UI sign-in will most likely not work** (see above). Tokens and settings travel unencrypted. Test network only. |
| **E. LoadBalancer Service** | The Service itself gets an address (k3s gives it a node address and a port). No Ingress. | Needs no ingress controller. | No host names, no TLS. Not usable for the UI. Only for a quick API check. |

**Recommended:** **A** if you have an internal CA, otherwise **B** for the first test, and cert-manager (**C**) as the step
towards production. Do not use D for the UI. Use two host names (`<UI_HOST>` and `<API_HOST>`); they can point to the same Traefik address.

**HTTPS only.** The test overlay puts the annotation `traefik.ingress.kubernetes.io/router.entrypoints: websecure` on both Ingresses. Traefik then serves them only on its HTTPS entry point, so tokens never travel over plain HTTP.
Option D (plain HTTP) must remove or change this annotation (see the patch below).

**One name instead of two** also works: set `<UI_HOST>` and `<API_HOST>` to the same name. Traefik then sends `/v1` to the API and everything else to the UI
(the longer path wins). The Keycloak URI for the UI is then that name.

### Step 9.1. (Options A and B) Make the TLS secrets

**Option B, self-signed.** Where: Admin shell, in a throw-away folder outside the repository.

```bash
OLD_UMASK=$(umask); umask 077
mkdir -p ~/configuration-test-tls && cd ~/configuration-test-tls
openssl req -x509 -newkey rsa:2048 -sha256 -days 365 -nodes \
  -keyout tls.key -out tls.crt -subj "/CN=<UI_HOST>" \
  -addext "subjectAltName=DNS:<UI_HOST>,DNS:<API_HOST>"
openssl x509 -in tls.crt -noout -subject -ext subjectAltName -enddate
umask "$OLD_UMASK"
```
**You should see:** the subject, both names in the alternative-name list, and an end date a year away.

**Option A, internal CA.** Ask IT for a certificate and key for both names (as `tls.crt`, with the full chain, and `tls.key`). Put them in the same folder.

Then, for both options:

```bash
kubectl -n configuration-test create secret tls configuration-api-tls      --cert=tls.crt --key=tls.key
kubectl -n configuration-test create secret tls configuration-admin-ui-tls --cert=tls.crt --key=tls.key
cd ~ && shred -u ~/configuration-test-tls/tls.key; rm -rf ~/configuration-test-tls
```
(`shred` is best effort on journaling disks and SSDs; use a memory folder such as `/dev/shm/configuration-test-tls` if you have one. For option A, run `umask "$OLD_UMASK"` after you copy the files in.)
**You should see:** `secret/... created` twice. (If you chose option B and want to trust the certificate on your PCs, keep a copy of `tls.crt` before you delete the
folder; it is the public part and needs no protection.) The names of the two secrets are what the manifests expect.

**If not:** `error: failed to create secret ... already exists`: delete it (`kubectl -n configuration-test delete secret <name>`) and create it again.

### Option D (plain HTTP) and E (LoadBalancer): patches

Only if you chose them. Add to the `patches:` list in the overlay (section 10). Both snippets were rendered successfully with `kubectl kustomize`.

```yaml
  # Option D: no TLS on any Ingress, and no "websecure only" annotation (it would make the Ingress unreachable over HTTP)
  - target: {kind: Ingress}
    patch: |-
      - op: remove
        path: /spec/tls
      - op: remove
        path: /metadata/annotations/traefik.ingress.kubernetes.io~1router.entrypoints
  # Option E: the API Service gets its own address, on port 8081 (see the note below)
  - target: {kind: Service, name: configuration-api}
    patch: |-
      - op: replace
        path: /spec/type
        value: LoadBalancer
      - op: replace
        path: /spec/ports/0/port
        value: 8081
```
**Option E and port 8081.** k3s's built-in load balancer (ServiceLB) opens the Service port on the node itself. Traefik already holds ports 80 and 443 there, so a LoadBalancer Service on port 80 would clash with it (pending or failing). The patch
therefore uses port 8081; call the API as `http://<NODE_ADDRESS>:8081/v1/...`. Pick another free port if 8081 is taken. Note that the UI proxy (`UI_API_UPSTREAM`) uses the **cluster** address on port 80 (`configuration-api.<namespace>.svc.cluster.local:80`); with this patch change it to `:8081`.

Then skip step 9.1 (no TLS secrets) and use `http://` instead of `https://` in this guide (and in Keycloak). **Not tested.**

---

## 10. Fill in the test overlay and render it

An **overlay** is a small folder that changes the base manifests for one environment. The test overlay is already in the repository:
`deploy/k8s/overlays/test/kustomization.yaml`. It sets the namespace, the image tags, the host names, the settings, the Traefik class, and it
removes the two External Secrets (you made the Secrets by hand).

### Step 10.1. Edit the overlay

**Where:** Admin shell, in the repository folder. Open `deploy/k8s/overlays/test/kustomization.yaml` in an editor and replace every `REPLACE_...`:

| Replace | With |
|---|---|
| `REPLACE_WITH_RELEASE_TAG` (twice) | `<TAG>` from section 4 |
| `REPLACE_KEYCLOAK_HOST/realms/REPLACE_REALM` (twice) | the exact issuer from section 2, **after** the `https://` that is already there: `<KEYCLOAK_HOST>`, then the `/auth` prefix if you have one, then `/realms/<REALM>`. Example: `keycloak.test.local/realms/configuration-test` (or `keycloak.test.local/auth/realms/configuration-test`) |
| `REPLACE_API_HOST` (twice) | `<API_HOST>` |
| `REPLACE_UI_HOST` (twice) | `<UI_HOST>` |
| `ghcr.io/rotem-dev/...` | your registry and path, if not GHCR (section 4, options b and c) |

Settings the overlay already sets, and what they mean:

| Setting | Value | Meaning |
|---|---|---|
| `Authentication__Authority` | the issuer | where tokens come from, and the exact `iss` they must carry |
| `Authentication__Audience` | `configuration-api` | the `aud` that tokens must carry |
| `Service__EnvironmentName` | `test` | label in the UI band. Must equal `UI_ENVIRONMENT_NAME` (it does), or the UI warns |
| `Service__OperationsPort` (base) | `9090` | health and metrics only on this port, so they stay internal |
| `Authorization__OrganizationClaimsEnabled` | `false` | **Organization claims are OFF in test.** This is by design (ADR-0002). Pair editors get no access while it is off; only platform administrators and shared grants do. Do not turn it on here |
| `Notifications__PollIntervalMs` | `1000` | how fast changes reach applications |
| `KeycloakSync__ClientId` | `configuration-registry-sync` | the sync client (its secret is in `configuration-keycloak-sync`) |
| `UI_ENVIRONMENT_NAME` / `UI_ENVIRONMENT_KIND` | `test` / `test` | band text and colour |
| `UI_KEYCLOAK_AUTHORITY`, `UI_KEYCLOAK_CLIENT_ID` | issuer, `configuration-admin-ui` | where the browser signs in. The origin of the issuer is the only foreign address that the UI's security policy allows |
| `UI_API_UPSTREAM` | `configuration-api.configuration-test.svc.cluster.local:80` | where the UI's nginx sends `/v1/admin/` (see 10.3) |

**You should see no leftover placeholders:**

```bash
grep -n "REPLACE\|example.invalid" deploy/k8s/overlays/test/kustomization.yaml
```
This must print nothing.

**If not:** each line shown is a value you did not replace: open the file at that line number and replace it with the value from the table. `example.invalid` or `REPLACE_..._HOST` left over means
a host name is missing.

### Step 10.2. Render and read it

```bash
kubectl kustomize deploy/k8s/overlays/test > /tmp/test-rendered.yaml
echo "exit code: $?"
grep -c '^kind:' /tmp/test-rendered.yaml
grep -n 'image:' /tmp/test-rendered.yaml
grep -n 'ExternalSecret\|REPLACE\|example.invalid' /tmp/test-rendered.yaml
```
**You should see:** exit code `0`, **15** objects (2 ServiceAccounts, 2 ConfigMaps, 2 Services, 2 Deployments, 2 CronJobs, PodDisruptionBudget, Job,
2 Ingresses, NetworkPolicy), five `image:` lines with your registry and tag, and the last command printing nothing.

**If not:** `error: ... does not exist; cannot merge or replace` means a name in `configMapGenerator` or a patch `target` does not match: check spelling. A YAML
error names the line.

### 10.3. How the UI finds the API (nothing for you to do; good to know)

The UI is nginx. It reads `/config.json` from **environment variables** (`UI_*` in the ConfigMap `configuration-admin-ui`), written at container start into
`/tmp`. There is no file mounted by hand, and `config.json` holds only public values (never a secret).

nginx finds the API through `UI_API_UPSTREAM`. nginx looks this name up itself, directly at the cluster DNS server (the first one in the pod's
`/etc/resolv.conf`), and **it ignores the DNS search list**. A short name such as `configuration-api` would therefore **not** be found. The overlay
uses the full name: `configuration-api.configuration-test.svc.cluster.local:80` (the Service port is 80). `cluster.local` is the k3s default. If your cluster
uses another domain, change it. If you change the namespace, change this too. The name is looked up again every 10 seconds, so pods that restart are found again.
The UI's NetworkPolicy rule (the component adds it) lets the UI pods reach the API on port 8080.

---

## 11. Deploy: migrate first, then the API and the UI

The order matters. **The database tables must exist before the API starts.** The Job `configuration-migrate` creates them. API pods never migrate.

**Before you start, once more:** `kubectl config current-context` and `kubectl cluster-info` show your **test** cluster (step 1.2).

### Step 11.1. Apply the first part (everything except the API, UI and schedules)

The manifests carry a label `app.kubernetes.io/component` on the Deployments (`api`, `ui`) and the CronJobs (`cron`). The `-l` selector below
applies everything **except** those. The ServiceAccount, ConfigMaps, Services, Ingresses, NetworkPolicy and the migrate Job are in.

**Where:** Admin shell, repository folder.

```bash
kubectl -n configuration-test delete job configuration-migrate --ignore-not-found
kubectl apply -k deploy/k8s/overlays/test -l 'app.kubernetes.io/component notin (api,ui,cron)'
```
**You should see:** lines `...created` for serviceaccount, configmaps, services, ingresses, networkpolicy, poddisruptionbudget and
`job.batch/configuration-migrate created`. No Deployment, no CronJob.

**If not:** if kubectl refuses `-l` together with `-k`: this part is **Not tested**. The fallback is to apply everything with
`kubectl apply -k deploy/k8s/overlays/test` in one go and then watch the migrate Job. API pods then start before the tables exist, are "not ready" for a short time, and
become ready by themselves after the migrate Job has finished. (Not tested; the API was not tried with an empty database.)
`unable to recognize ... ExternalSecret` means the overlay still has the External Secret: check that the two `$patch: delete` blocks are in the overlay.
`namespaces "configuration-test" not found`: do section 5.

### Step 11.2. Watch the migration

```bash
kubectl -n configuration-test get pods -w
```
Stop watching with Ctrl+C when the pod `configuration-migrate-xxxxx` shows `Completed`. Then:

```bash
kubectl -n configuration-test wait --for=condition=complete job/configuration-migrate --timeout=10m
kubectl -n configuration-test logs job/configuration-migrate
```
**You should see:** `job.batch/configuration-migrate condition met`, and a log line `Migration job finished: 5 migration(s) applied.` (A line about
`libgssapi_krb5.so.2` before it is harmless noise.) On a second run it says `0 migration(s) applied`. The log never shows passwords or values.

**Check the table rights that the migrations gave (psql again, Step 7.1):**

```sql
\c configuration
SELECT c.relname AS "table", pg_get_userbyid(a.grantee) AS role, string_agg(a.privilege_type, ', ' ORDER BY a.privilege_type) AS privileges
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
CROSS JOIN LATERAL aclexplode(c.relacl) a
WHERE n.nspname = 'config' AND c.relkind = 'r' AND a.grantee <> c.relowner
GROUP BY 1, 2 ORDER BY 2, 1;
```
**You should see exactly** (this query was run on the local dev database, which was set up the same way):

```
       table       |          role           |           privileges
-------------------+-------------------------+--------------------------------
 application       | configuration_api       | DELETE, INSERT, SELECT, UPDATE
 change_operation  | configuration_api       | INSERT, SELECT
 change_set        | configuration_api       | INSERT, SELECT
 config_revision   | configuration_api       | SELECT, UPDATE
 key_definition    | configuration_api       | DELETE, INSERT, SELECT, UPDATE
 registry_change   | configuration_api       | INSERT, SELECT
 registry_sync_run | configuration_api       | INSERT, SELECT
 scoped_value      | configuration_api       | DELETE, INSERT, SELECT, UPDATE
 service_account   | configuration_api       | DELETE, INSERT, SELECT, UPDATE
 shared_grant      | configuration_api       | DELETE, INSERT, SELECT, UPDATE
 tenant            | configuration_api       | DELETE, INSERT, SELECT, UPDATE
 change_operation  | configuration_retention | SELECT
 change_set        | configuration_retention | DELETE, SELECT
```
The history tables (`change_set`, `change_operation`, `registry_change`, `registry_sync_run`) have no UPDATE and no DELETE for the API role. The retention
role can delete only `change_set` (its rows in `change_operation` go away by cascade, done by the table owner). This is the design.

**If a table is missing in this list, or a role is missing:** the role did not exist when the migration ran. Create it (step 7.2) and run the grant lines of
`src/ConfigurationService.Persistence.PostgreSql/Migrations/002_grants.sql`, `003_registry_sync_log.sql` and `004_registry_admin.sql` as `configuration_owner` (the `DO $$ ... $$` blocks).
If the Job **failed**, go to section 18, "The migrate Job failed".

### Step 11.3. Apply the rest (API, UI, schedules)

```bash
kubectl apply -k deploy/k8s/overlays/test
kubectl -n configuration-test rollout status deploy/configuration-api --timeout=5m
kubectl -n configuration-test rollout status deploy/configuration-admin-ui --timeout=5m
kubectl -n configuration-test get pods,svc,ingress,cronjob
```
**You should see:** the Job is `unchanged` (it ran already), then `deployment "configuration-api" successfully rolled out` and the same for the UI.
Pods: 2 of `configuration-api-...` `1/1 Running`, 2 of `configuration-admin-ui-...` `1/1 Running`. Both ingresses list your hosts and the Traefik address. Two CronJobs.

(The Job is kept for 24 hours after it ends. If you run this command later, the finished Job is gone, and this command creates it again. It then runs migrate once more, which is
harmless: it finds nothing to do.)

**If not:** `ImagePullBackOff` or `ErrImagePull`: section 4. `CreateContainerConfigError`: a Secret or key is missing (`kubectl -n configuration-test describe pod <name>`,
see Events): redo section 8. Pods `Running` but `0/1` for long: the readiness check fails. Read the log: `kubectl -n configuration-test logs deploy/configuration-api`.
Probable causes are a wrong connection string (log says the database could not be reached) or a wrong host name (`Name or service not known`).

### Step 11.4. Run the registry sync once, by hand

The CronJob runs every 5 minutes. To not wait, and to see the result:

```bash
kubectl -n configuration-test create job --from=cronjob/configuration-registry-sync registry-sync-first
kubectl -n configuration-test wait --for=condition=complete job/registry-sync-first --timeout=4m
kubectl -n configuration-test logs job/registry-sync-first
```
**You should see:** `Registry sync finished: ran=True succeeded=True tenants=<n> applications=<n> serviceAccounts=<n> ...` with the counts of your realm.

**If not:** `succeeded=False` with an error type. `HttpRequestException`: the pod cannot reach Keycloak (DNS, firewall, or a private-CA certificate: section 6).
`401` or `unauthorized_client`: wrong client secret, or the sync client lacks the scope `kc-admin-api` (Keycloak guide A7 and section 8). `mass_deactivation_blocked` or
`empty_source`: the safety guard stopped it; read the log text before you ever use `--force`. Delete the test Job after: `kubectl -n configuration-test delete job registry-sync-first`.
The scheduled sync does the same later. The retention job runs daily at 02:17 UTC; to try it once: `kubectl -n configuration-test create job --from=cronjob/configuration-retention retention-first`
and read its log (`Retention job finished: ran=True deleted=0 ...`).

---

## 12. Verify everything

### Step 12.1. Health, through a port-forward

A **port-forward** opens a temporary tunnel from your PC to a pod. It needs no ingress. The ports below are 19090 and 18080, so they do not clash with a
local development stack (which uses 8080, 9090 and 4200).

**Where:** Admin shell. Terminal 1:

```bash
kubectl -n configuration-test port-forward deploy/configuration-api 19090:9090 18080:8080
```
Terminal 2:

```bash
curl -s -o /dev/null -w "ready: %{http_code}\n"  http://127.0.0.1:19090/health/ready
curl -s -o /dev/null -w "live: %{http_code}\n"   http://127.0.0.1:19090/health/live
curl -s -o /dev/null -w "ready on 8080 (must be 404): %{http_code}\n" http://127.0.0.1:18080/health/ready
curl -s http://127.0.0.1:19090/metrics | head -5
```
**You should see:** `ready: 200`, `live: 200`, and `404` on 8080 (health lives only on the operations port). Metrics text lines.
Stop the tunnel with Ctrl+C in terminal 1.

**If not:** `ready` 503: the log says why (`kubectl -n configuration-test logs deploy/configuration-api`): usually the database.

### Step 12.2. Check that the API can reach Keycloak

```bash
kubectl -n configuration-test run kc-check --rm -i --restart=Never --image=curlimages/curl:8.11.1 -- \
  curl -s -o /dev/null -w "keycloak: %{http_code}\n" <KEYCLOAK_BASE>/realms/<REALM>/.well-known/openid-configuration
```
**You should see:** `keycloak: 200`. (This uses a small public image; if your cluster cannot pull it, use any image that has `curl`.) The pod runs inside the
namespace, so the NetworkPolicy of the API (which only limits traffic **to** the API) does not matter here. If you get a certificate error (`60`), your Keycloak uses a private CA: section 6.

### Step 12.3. Through the front door (Ingress)

Make sure `<UI_HOST>` and `<API_HOST>` point to the Traefik address (DNS or hosts file). Then, from your PC:

```bash
curl -k -s -o /dev/null -w "ui: %{http_code}\n"            https://<UI_HOST>/ui-health
curl -k -s -o /dev/null -w "ui config: %{http_code}\n"     https://<UI_HOST>/config.json
curl -k -s -o /dev/null -w "api no token (401): %{http_code}\n" https://<API_HOST>/v1/runtime/configuration
curl -k -s -o /dev/null -w "api health on front door (404): %{http_code}\n" https://<API_HOST>/health/ready
```
(`-k` skips the certificate check. Use it only for option B. Remove it for option A.)

**You should see:** `200`, `200`, `401` (no token, which proves the API answers and checks tokens), and `404` (health is not published). The first one
passes through the UI's nginx. `curl -k https://<UI_HOST>/config.json` shows five public values (`environmentName`, `environmentKind`, `keycloakUrl`, `realm`,
`clientId`) and no secret.

**If not:** `Could not resolve host`: DNS. `404 page not found` from Traefik: the Ingress host does not match the name you used (`kubectl -n configuration-test describe ingress`).
A `502`/`504` on `/v1/admin/...` from the UI: the UI cannot reach the API: check `UI_API_UPSTREAM` (10.3) and the NetworkPolicy (section 13). **Not tested.**

### Step 12.4. Check the tokens with `verify-tokens.ps1` (against the test realm)

This script asks Keycloak for real tokens and checks their shape (see the [Keycloak guide](keycloak-guide.md), section 7). It needs the client
`configuration-verify` and the test users in the **test** realm. Create them only for this check, and remove them afterwards if you can.

**Where:** PowerShell, repository folder, on your PC. Put the secrets in the environment **without** showing them or typing them on the command line:

```powershell
function Read-SecretToEnv([string]$Name) {
  $s = Read-Host $Name -AsSecureString
  Set-Item -Path "Env:$Name" -Value ([System.Net.NetworkCredential]::new('', $s).Password)
}
Read-SecretToEnv VERIFY_ADMIN_PASSWORD
Read-SecretToEnv VERIFY_EDITOR_ACME_PASSWORD
Read-SecretToEnv VERIFY_EDITOR_BOTH_PASSWORD
Read-SecretToEnv VERIFY_SHARED_PASSWORD
Read-SecretToEnv VERIFY_SERVICE_ACCOUNT_SECRET
New-Item -ItemType Directory -Force local-results | Out-Null
./docs/keycloak/verify-tokens.ps1 -BaseUrl <KEYCLOAK_BASE> -Realm <REALM> -EvidenceFile ./local-results/ac6-evidence-test.json
Remove-Item Env:VERIFY_* -ErrorAction SilentlyContinue
```
`-BaseUrl` is the Keycloak address **without** `/realms/...` (with `/auth` if your Keycloak has it). `<REALM>` is your test realm (the script's default is `configuration-test`).
Skip a variable by pressing Enter; that check is then reported as SKIP (never PASS).

**You should see:** a list of PASS lines, and no FAIL. In the dev realm this gave `PASS=27 FAIL=0 SKIP=0`; for test, the count depends on which users you made. **Not tested**
on the test realm. The file in `local-results/` holds only claim names and types (git-ignored): do not commit it. If the script cannot sign in with a cert error, your PC does not trust Keycloak's certificate.

### Step 12.5. Sign in to the admin UI

**Where:** your browser (on a PC that resolves `<UI_HOST>`).

1. Open `https://<UI_HOST>`. If you used option B, the browser shows a certificate warning once: accept it for this test (or import `tls.crt`).
2. The page says "Signing you in..." and moves to Keycloak. Sign in as a user with the `platform-admin` role.
3. You come back to the **Settings** page. The band at the top says **test**.

**If not:** Keycloak says "Invalid redirect URI": step 6, the UI client's redirect URIs. A white page or "The application is not set up": `config.json` is bad
(`kubectl -n configuration-test logs deploy/configuration-admin-ui` shows the start error of the container). "No access": the user lacks the `platform-admin` role. A banner
that says the environment names differ: `Service__EnvironmentName` and `UI_ENVIRONMENT_NAME` differ. Sign-in loops or "crypto" errors: the page is not HTTPS (section 9).
After sign-in the UI says "Service unavailable": the UI cannot reach the API: see step 12.3. The usage of the UI is in the [admin UI manual](admin-ui-manual.md).

### Step 12.6. Run the sample application against the test API

The sample reads two keys `Sample.Greeting` and `Sample.MaxItems` as the pair `billing/acme`. Create these keys and values in the UI first (see the "quick start" of the [manuals page](README.md), steps 4 and 5), and make sure
the registry knows the pair (step 11.4).

**Where:** PowerShell, repository folder, on your PC.

```powershell
$env:ConfigurationService__ApiBaseUrl = 'https://<API_HOST>'
$env:ConfigurationService__Authority  = '<KEYCLOAK_BASE>/realms/<REALM>'
$s = Read-Host 'client secret of billing-acme' -AsSecureString
$env:ConfigurationService__ClientSecret = [System.Net.NetworkCredential]::new('', $s).Password
dotnet run --project samples/ConfigurationService.Client.Sample
```
**You should see:** `Loaded <n> settings at revision <epoch>.<number>` and `Sample options: Greeting = ..., MaxItems = ...`. Change the value in the UI: the sample prints the new one within seconds.
Stop it with Ctrl+C, then `Remove-Item Env:ConfigurationService__ClientSecret`.

**If not:** read the word in brackets in the sample's message (see the [client manual](client-manual.md), section 16): `(Network)` or a TLS error: the PC does not trust the certificate of `<API_HOST>`
(option B: import `tls.crt` into the Windows "Trusted Root Certification Authorities", or use option A); `(TokenRefused)`: wrong client or secret; `(AccessDenied)`: the registry does not know the pair.
**Not tested** against a real cluster.

---

## 13. What is inside the manifests: probes, resources, network rules

The manifests in `deploy/k8s` were checked for these. All of this was read from the files and rendered; **none was run on a cluster**.

| Item | API Deployment | Admin UI Deployment | Jobs and CronJobs |
|---|---|---|---|
| Health checks (probes) | `startupProbe` and `livenessProbe` on `/health/live`, `readinessProbe` on `/health/ready`, all on port 9090 (named `ops`) | all three on `/ui-health`, port 8080 | none (they run to the end) |
| Requests and limits | CPU 100m / 1, memory 192Mi / 512Mi | CPU 10m / 200m, memory 32Mi / 128Mi | CPU 50m / 500m, memory 128Mi / 256Mi |
| Security | non-root (1654), read-only root files, no extra rights, `/tmp` is a small scratch volume | non-root (101), same | same as the API |
| Rolling update | 2 pods, never fewer than all available during an update; 60 s shutdown time, 10 s wait so streams end cleanly | 2 pods, same | `backoffLimit`: migrate 2, sync 0, retention 1 |
| Disruption | PodDisruptionBudget: at least 1 pod stays | none (add if needed) | not applicable |
| Observability | pod annotations for Prometheus (`/metrics` on 9090); logs to the container output | logs to the container output (access log without query strings) | logs of each Job pod (`kubectl logs job/<name>`) |

A **request** is what the scheduler reserves for the pod. A **limit** is the most it may use. Small test values are used. If a pod shows `OOMKilled`, it hit its memory limit: raise it in an overlay patch.

**NetworkPolicy** (`configuration-api`). It limits who may reach the **API pods**: port 8080 only from the ingress controller's namespace (the test overlay changes
this to `kube-system`, where k3s runs Traefik) and from the UI pods; port 9090 only from a namespace named `monitoring`. The base file said `ingress-nginx`, which is wrong on k3s: with that
value Traefik could not reach the API and every request would time out. This was changed (the test overlay patch; see the summary of changes). Egress (traffic out of the pods) is not limited.
There is no policy on the UI pods, so Traefik may reach them.

- Kubelet probes come from the node itself. k3s's controller lets node traffic through, so port 9090 probes should work although the namespace `monitoring` does not exist. **Not tested.**
  If pods never become ready while the log looks healthy, test with the policy removed (`kubectl -n configuration-test delete networkpolicy configuration-api`) to find out, then ask for help.
- With no `monitoring` namespace, nothing else can reach 9090. That is intended.
- To check what applies: `kubectl -n configuration-test get networkpolicy` and `kubectl -n configuration-test describe networkpolicy configuration-api`.
- Does the PostgreSQL namespace have its own policy that blocks other namespaces? Check: `kubectl get networkpolicy -n <PG_NAMESPACE>`. If it lists a policy, it must allow port 5432 from `configuration-test`.

---

## 14. Backup and restore

The database is the only thing that holds your data. Pods, Secrets and manifests can be rebuilt. Back up the `configuration` database.

**Where:** Admin shell. The dump file contains **all settings and the history**. Treat it like a secret: store it with tight permissions, never in git.

### Step 14.1. Make a backup

```bash
OLD_UMASK=$(umask); umask 077
mkdir -p ~/configuration-backups
kubectl exec -n <PG_NAMESPACE> postgres-0 -- pg_dump -U postgres -Fc configuration > ~/configuration-backups/configuration-$(date +%Y%m%d-%H%M).dump
umask "$OLD_UMASK"
ls -l ~/configuration-backups
```
`-Fc` is the "custom" format: compressed and good for `pg_restore`. **You should see:** a file with size above zero (a few tens of kB for a small database).
There is no `-t` flag, so the binary data is not changed on the way.

**If not:** `password authentication failed` or a prompt that cannot be answered: use
`kubectl exec -n <PG_NAMESPACE> postgres-0 -- sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" pg_dump -U postgres -Fc configuration' > <file>`. A file of zero bytes means the command failed: run it again without `> file` to read the error.

Check that the file is readable (lists its contents, changes nothing):

```bash
kubectl exec -i -n <PG_NAMESPACE> postgres-0 -- pg_restore -l < ~/configuration-backups/<file>.dump | head -20
```
**You should see:** lines with `TABLE config ...` and `EXTENSION - citext`.

Schedule this (a CronJob, or your normal backup system) and copy the files off the cluster. How to schedule it is **not decided and not in these manifests**. The roles are **not**
in a per-database dump. After a rebuild of the PostgreSQL server you must create the roles first (step 7.2 and 7.3), with the same names.

### Step 14.2. A restore test (do this once, now, before you need it)

This restores into a **scratch database** next to the real one. It changes nothing in `configuration`.

```bash
kubectl exec -n <PG_NAMESPACE> postgres-0 -- psql -U postgres -c 'CREATE DATABASE configuration_restore_test'
kubectl exec -i -n <PG_NAMESPACE> postgres-0 -- pg_restore -U postgres -d configuration_restore_test < ~/configuration-backups/<file>.dump
```
**You should see:** `CREATE DATABASE`, and `pg_restore` ending without errors. A few notices about the extension or about roles are possible; read them. (**Not tested.**) Now compare counts:

```bash
for d in configuration configuration_restore_test; do
  echo "== $d"
  kubectl exec -n <PG_NAMESPACE> postgres-0 -- psql -U postgres -d $d -At -c \
   "SELECT 'key_definition', count(*) FROM config.key_definition UNION ALL SELECT 'scoped_value', count(*) FROM config.scoped_value UNION ALL SELECT 'change_set', count(*) FROM config.change_set"
done
```
**You should see:** the same numbers for both (if people changed settings between the dump and now, the live numbers are higher).
Clean up: `kubectl exec -n <PG_NAMESPACE> postgres-0 -- psql -U postgres -c 'DROP DATABASE configuration_restore_test'`.

**If not:** `database "configuration_restore_test" already exists`: an earlier test was not cleaned up; drop it with the clean-up command above and start again. `role "..." does not exist` in `pg_restore`: create the roles first (step 7.2).
`No such file or directory`: the dump path is wrong (`ls ~/configuration-backups`). Counts that differ much, or a restore that stops with errors: do not trust that dump; make a new one (step 14.1).

### Step 14.3. A real restore (after data loss), with the rotate-epoch step

**Why the epoch step matters.** Every change moves a **revision** (`epoch` plus a number). Applications remember the last revision they saw, and **ignore**
a revision that is equal to or older than the one they hold **inside the same epoch**. A restore brings back the old numbers *and the old epoch*. Without a new epoch, an
application that had seen revision 120 would ignore the restored revisions 101 to 120 and keep serving values that no longer exist, with no error. `rotate-epoch` gives the
service a new epoch, so every client sees "a new generation" and reloads everything. **Run it once after every restore.**

1. Stop the writers. **Where:** Admin shell.

   ```bash
   kubectl -n configuration-test scale deploy/configuration-api --replicas=0
   kubectl -n configuration-test patch cronjob configuration-registry-sync -p '{"spec":{"suspend":true}}'
   kubectl -n configuration-test patch cronjob configuration-retention -p '{"spec":{"suspend":true}}'
   ```
   Applications keep their last values while the API is down (the client keeps serving the last snapshot).

   **If not:** `NotFound` for the Deployment or a CronJob: the name or the namespace is wrong (`kubectl -n configuration-test get deploy,cronjob`). `Forbidden`: your account may not scale or patch here. Do not go on to step 2 until the API shows `0/0` replicas
   (`kubectl -n configuration-test get deploy configuration-api`), or `DROP DATABASE` will fail or lose writes.
2. Replace the database (the old one is deleted: be sure the dump is the one you want, and make a fresh dump first if the old data is still readable):

   ```bash
   kubectl exec -n <PG_NAMESPACE> postgres-0 -- psql -U postgres -c 'DROP DATABASE configuration WITH (FORCE)'
   kubectl exec -n <PG_NAMESPACE> postgres-0 -- psql -U postgres -c 'CREATE DATABASE configuration OWNER configuration_owner'
   kubectl exec -n <PG_NAMESPACE> postgres-0 -- psql -U postgres -d configuration -c 'REVOKE ALL ON DATABASE configuration FROM PUBLIC; GRANT CONNECT ON DATABASE configuration TO configuration_api, configuration_retention'
   kubectl exec -i -n <PG_NAMESPACE> postgres-0 -- pg_restore -U postgres -d configuration < ~/configuration-backups/<file>.dump
   ```
   The dump has the table rights, so they come back with it. The roles must exist (step 7). **Not tested.**

   **If not:** `database "configuration" is being accessed by other users`: something still holds a connection (the API pods, a job or an admin tool): check step 1, then `kubectl exec -n <PG_NAMESPACE> postgres-0 -- psql -U postgres -c "SELECT pid, usename, application_name FROM pg_stat_activity WHERE datname='configuration'"`.
   `role "configuration_owner" does not exist`: step 7.2. `No such file or directory` for the dump: check the path. Errors from `pg_restore`: read them; if the restore is incomplete, repeat this step (the `DROP DATABASE` line makes it start clean).
3. Start the API and wait until it is ready:

   ```bash
   kubectl -n configuration-test scale deploy/configuration-api --replicas=2
   kubectl -n configuration-test rollout status deploy/configuration-api --timeout=5m
   ```

   **If not:** the rollout does not finish: read why (`kubectl -n configuration-test logs deploy/configuration-api`, and `describe pod`). Usually the database (step 2 did not finish, or a password differs), a missing Secret, or an image pull problem (section 4).
4. **Rotate the epoch**, as a one-time Job made from the registry-sync CronJob with another argument. It needs only the API database role:

   ```bash
   kubectl -n configuration-test create job --from=cronjob/configuration-registry-sync rotate-epoch-manual --dry-run=client -o yaml \
     | sed 's/^\( *\)- registry-sync$/\1- rotate-epoch/' | kubectl -n configuration-test create -f -
   kubectl -n configuration-test wait --for=condition=complete job/rotate-epoch-manual --timeout=3m
   kubectl -n configuration-test logs job/rotate-epoch-manual
   ```
   **You should see:** `Revision epoch rotated; revision number stays <n>. Clients will refetch their snapshot.` **Not tested** on a cluster. If `sed` changed nothing, the job would run the
   sync again and not rotate: check with `kubectl -n configuration-test get job rotate-epoch-manual -o jsonpath='{.spec.template.spec.containers[0].args}'`, which must show `["--job","rotate-epoch"]`.
   Then delete the Job: `kubectl -n configuration-test delete job rotate-epoch-manual`.
5. Start the schedules again and check the service:

   ```bash
   kubectl -n configuration-test patch cronjob configuration-registry-sync -p '{"spec":{"suspend":false}}'
   kubectl -n configuration-test patch cronjob configuration-retention -p '{"spec":{"suspend":false}}'
   ```
   Then repeat step 12.1 and the sample (12.6): its `revision` shows a **new epoch** and it reloads.

   **If not:** `NotFound`: the CronJob name is wrong (`kubectl -n configuration-test get cronjob`). After the patch the `SUSPEND` column must say `False` for both. If the sample still shows the old epoch, step 4 did not run or `sed` changed nothing: check the Job arguments as described in step 4.

---

## 15. Upgrade and rollback

### Upgrade to a new version

1. Make a backup (14.1).
2. Edit the two tags in `deploy/k8s/overlays/test/kustomization.yaml` (`newTag`) to the new `<TAG>` (for option c, import the new images on every node first). Render: `kubectl kustomize deploy/k8s/overlays/test > /dev/null && echo ok`. Read what will change: `kubectl diff -k deploy/k8s/overlays/test` (this reads the cluster; changes nothing).
3. Run the migration **first**, with the new image (same as steps 11.1 and 11.2):

   ```bash
   kubectl -n configuration-test delete job configuration-migrate --ignore-not-found
   kubectl apply -k deploy/k8s/overlays/test -l 'app.kubernetes.io/component notin (api,ui,cron)'
   kubectl -n configuration-test wait --for=condition=complete job/configuration-migrate --timeout=10m
   kubectl -n configuration-test logs job/configuration-migrate
   ```
   (A finished Job cannot be changed, so it is deleted first.)
4. Then roll out the API, UI and schedules (step 11.3): `kubectl apply -k deploy/k8s/overlays/test`, then `rollout status` of both Deployments. Pods are replaced one at a time and never
   fewer than all stay available.
5. Verify (section 12.1 at least).

If you only changed a ConfigMap value (for example the issuer): the API ConfigMap keeps its name, so pods do **not** restart by themselves. Restart them: `kubectl -n configuration-test rollout restart deploy/configuration-api` (and the same for the cron schedules, which pick up
the value at their next run). The UI ConfigMap has a hash in its name, so the UI restarts by itself.

### If the migration fails

Each migration runs in its own database transaction. A failed one leaves **nothing** half done, and the ones before it stay. The old API pods keep running on the old tables because you have not done step 4.
1. Read the log: `kubectl -n configuration-test logs job/configuration-migrate`. A line `Job migrate failed ...` shows the cause. A failed **data check** names the keys you must fix (never values).
2. Fix the cause (database reachable? role rights? the data check?). Then delete the Job and run step 3 again. The runner holds a database lock, so a repeat is safe.
3. If you cannot fix it quickly, stay on the old version: do not do step 4. Restore the backup only if the database was damaged (it should not be).

### Roll back

- **UI:** `kubectl -n configuration-test rollout undo deploy/configuration-admin-ui`. Always safe: it has no database.
- **API:** `kubectl -n configuration-test rollout undo deploy/configuration-api` goes back to the previous image. **This is only safe if the new database tables still work for the old
  image.** Migrations only go forward, and there is no "down" migration. If the new version's migration changed or removed something the old image needs, the old image breaks. Rule: rolling back one version is safe only if the release notes say the migration is
  backward compatible (expand, then contract). Otherwise you have two ways: **fix forward** (a new version with the fix, my recommendation), or **restore the backup from step 1** (section 14.3, including rotate-epoch), which loses every change made since the backup.
- `kubectl rollout undo` does not undo the ConfigMap, the Secrets or the Job. Edit the overlay back and apply again.

---

## 16. Security notes

**1. The PostgreSQL Service is a LoadBalancer.** On your cluster the `postgres` Service is of type `LoadBalancer`, so the database port 5432 is reachable from the
network **outside** the cluster, not only from pods. Why this matters: anyone on that network can try to guess passwords of **every** role in the server (the admin `postgres` role included), and
all databases on it are exposed to those guesses, not only `configuration`. The `configuration` service does not need this: it uses the cluster name `postgres.<PG_NAMESPACE>.svc.cluster.local`, which stays
inside the cluster. Recommended order:
   1. **Change the Service to `ClusterIP`** if nothing outside the cluster needs the database. (`kubectl -n <PG_NAMESPACE> patch svc postgres -p '{"spec":{"type":"ClusterIP"}}'`. First ask who uses it from outside: other apps, admin tools, backups.) **This is the owner's decision. This guide changes nothing.**
   2. If outside access is needed: allow only known addresses (firewall at the server or the network, or `loadBalancerSourceRanges` where supported, **Not tested** on servicelb), and make PostgreSQL accept only `scram-sha-256` passwords and prefer TLS.
   3. Add a NetworkPolicy in `<PG_NAMESPACE>` that allows 5432 only from the namespaces that need it. This limits pod traffic only; it does not replace 1 or 2.
   Whatever you do: strong passwords, and never use the `postgres` admin login for an application.

**2. Never reuse the dev secrets.** The dev passwords, the dev client secrets and the dev test-user passwords are placeholders for a PC. They must not appear in test or
production. Production secrets are made new for the production realm ([deploy/README.md](../../deploy/README.md), "Before production"). The test secrets in this guide are new ones too.

**3. TLS.** Use HTTPS for the UI and the API (section 9). Without it, tokens, settings and the sign-in code travel in the clear. A self-signed certificate protects the data but trains people to click through warnings: use your internal CA when you can.
Add HSTS (a header that tells browsers to always use HTTPS) at the ingress for production (**Not tested**; the UI container does not send it on purpose).

**4. Least privilege for the roles.** Three different logins, so a bug or leak in one part gives only that part's rights. The API cannot change or delete history. The retention job can only delete old history. Only
the migrate Job gets the owner login, and only while it runs; the API pods never get it (check: `kubectl -n configuration-test get deploy configuration-api -o yaml` shows only `ConnectionStrings__Configuration`).
The service accounts of the pods have no Kubernetes API token (`automountServiceAccountToken: false`).

**5. Organization claims stay OFF** in test (and production). See section 10.

**6. Secrets and who can read them.** Keep the Keycloak sync secret read-only in Keycloak (the five `realm-management` view roles, no more). Rotate it if it was ever shown. Limit who may `kubectl get secret` in the namespace. Do not run `kubectl get secret -o yaml` on a shared screen.

**7. Metrics and health are internal.** They answer only on port 9090, which is in no Service and no Ingress. Keep it so.

---

## 17. Production later: what changes

Production follows the same pattern. Create a new overlay `deploy/k8s/overlays/prod` from `overlays/test` (the prod overlay today has the old placeholders and does not include the UI yet). What changes:

| Topic | Test | Production |
|---|---|---|
| Namespace, hosts, realm | `configuration-test`, test hosts, test realm | its own namespace, hosts and realm. Nothing shared |
| Secrets | by hand (`kubectl create secret`) | from Key Vault or your approved secret store (the base `externalsecret.yaml` is written for it), and generated new. **Never** copied from test or dev |
| Database | a role set in the shared test PostgreSQL | its own database (best: its own server), backups scheduled and tested, the service **not** exposed with a LoadBalancer |
| Images | version tag | digest (`sha256:...`) |
| TLS | self-signed or internal CA | internal CA or cert-manager, HSTS |
| Replicas | API 2, UI 2 | API 3 (as the prod overlay), UI 2 or more, pod anti-affinity by node, PDB for the UI |
| Keycloak | test realm, `configuration-verify` allowed for a check | no `configuration-verify`, no test users with passwords, exact HTTPS redirect URIs ([Keycloak guide](keycloak-guide.md), section 3) |
| Organization claims | OFF | OFF until the evidence in `docs/keycloak/README.md` and the owner's confirmation |
| Monitoring | none | Prometheus scrape of 9090, alerts. **Not built yet** (`deploy/README.md`) |
| NetworkPolicy | ingress only | add rules for the monitoring namespace and limit traffic out of the pods |

---

## 18. Problems and fixes

| What you see | Likely cause and what to do |
|---|---|
| The migrate Job failed | `kubectl -n configuration-test logs job/configuration-migrate`. `Job migrate failed (NpgsqlException)` or `PostgresException`: connection or rights. Test with step 7.6 using the **owner** role. `permission denied for schema public` or `database`: the owner role does not own the database: check step 7.5 (owner column). `permission denied to create extension`: step 7.4 was skipped. Then delete the Job and apply again (section 15) |
| `Job migrate failed ...` names keys | A migration data check. Fix those keys' data (names only are shown) and run again |
| Pod `CreateContainerConfigError` | A Secret or a key is missing. `kubectl -n configuration-test describe pod <pod>`. Redo section 8 |
| Pod `ImagePullBackOff` | Section 4 |
| API pod not ready | `kubectl -n configuration-test logs deploy/configuration-api`. Database not reachable, or the readiness check; `kubectl -n configuration-test describe pod <pod>` shows the failing probe |
| Every API call gives 401 | The issuer or audience is wrong, or the API cannot fetch the keys (DNS, firewall, private CA). Compare `iss` of a token with `Authentication__Authority` character by character. Check the API log |
| Every API call gives 403 | The user or client has no role or scope (Keycloak guide, section 8), or you expected a pair editor while organization claims are off |
| Browser timeout at the front door | NetworkPolicy blocks the ingress controller (the namespace in the policy), or DNS points to the wrong address |
| UI shows "502 The API is not reachable" | `UI_API_UPSTREAM` wrong, API pods not ready, or the NetworkPolicy blocks the UI. Test: `kubectl -n configuration-test logs deploy/configuration-admin-ui` |
| Changes arrive in applications late | The ingress buffers or times out the change stream. Applications still get changes by polling every 5 s. See [deploy/README.md](../../deploy/README.md), "Ingress and SSE". Traefik does not buffer streaming responses by default. **Not tested** |

Useful commands: `kubectl -n configuration-test get events --sort-by=.lastTimestamp`, `kubectl -n configuration-test describe <kind> <name>`, `kubectl -n configuration-test logs <pod> --previous` (the log of the last crashed run).

---

## 19. What was checked, and the "Not tested" list

**Checked (by the platform engineer, on a PC, no cluster):**
- `kubectl kustomize deploy/k8s/overlays/dev`, `.../test` and `.../prod` render with exit code 0 (kubectl v1.36.1, kustomize v5.8.1). The test render has 14 objects, no ExternalSecret, no leftover placeholder other than the intended `REPLACE_...` values of the overlay.
- The two optional patches of section 9 (remove `tls`, Service `LoadBalancer`) were rendered.
- The role, grant, citext and migration-table queries of sections 7 and 11 were run (read only) on the local dev database (PostgreSQL 16) that was set up the same way, and gave the results shown.
- `kubectl apply --dry-run=client` does **not** work offline: it must ask the cluster which resource kinds exist. It was tried against an address with nothing behind it, and failed with `unable to recognize ... connection refused`. So no client dry run was done.

**Not tested:**
- Everything on a real cluster: apply, the migrate Job, the API, UI and CronJobs running, probes, resource limits, the pod security warnings.
- `kubectl apply -k ... -l '<selector>'` (the staged apply in 11.1 and section 15).
- That the API and UI images exist in a registry (no release tag has been pushed yet), and image pulls from GHCR, a private registry, or `k3s ctr images import`.
- k3s checks (3.1 to 3.3): `+k3s` in the version, Traefik, whether NetworkPolicy is enforced. Also that kubelet probes pass through the policy on port 9090.
- Traefik with the service: the Ingress objects, TLS, and the long-lived change stream (SSE) through Traefik.
- TLS secrets (options A and B), cert-manager (option C), plain HTTP (D), LoadBalancer Service (E). Whether browsers allow the admin UI sign-in over plain HTTP (expected not to).
- A Keycloak with a private CA certificate. (The needed change in the pod is not in the manifests.)
- PostgreSQL steps on **your** server: version, `pg_hba.conf` rules, `\password`, the `postgres` Service name and port, a possible NetworkPolicy in `<PG_NAMESPACE>`, a `postgres` login that needs a password.
- `pg_dump`, `pg_restore`, the restore test, the real restore, and the `rotate-epoch` Job built with `sed` from the CronJob.
- `verify-tokens.ps1` against the test realm (it passed 27 of 27 on the **dev** realm only), the sample application against the test API, and the real UI sign-in on the test host (the sign-in was checked on the local dev stack only).
- Whether the API starts and stays ready with an empty database (the fallback in 11.1).
- Connection strings with `SSL Mode=Require` and PostgreSQL TLS.
- k3s Secret encryption.

**Changes made to the manifests while writing this guide** (all small):
1. `base/configmap.yaml`: added `Service__EnvironmentName: "REPLACE_ME"`. It was missing, so the API always said `dev` and the admin UI would warn about a mismatch. The three overlays set it (`dev`, `test`, `prod`).
2. `base/deployment.yaml`, `cronjob-*.yaml`, `migration-job.yaml`: added the label `app.kubernetes.io/component` so the migration can be applied first (section 11).
3. New `components/admin-ui` (UI Deployment, Service, Ingress, and a NetworkPolicy rule that lets the UI reach the API on 8080). Without the rule the UI could not call the API, because the base policy allowed port 8080 only from the ingress controller.
4. `overlays/test`: rewritten for this cluster (Traefik class, `kube-system` in the network rule, no External Secrets, the UI, the settings). The dev and prod overlays only got the environment name.
