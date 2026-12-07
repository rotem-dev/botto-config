# Configuration Service: deploy to Kubernetes (k3s)

For: the owner, or whoever runs the server.

Other manuals: [start page](README.md) | [service manual](service-manual.md) | [Keycloak guide](keycloak-guide.md) |
[admin UI manual](admin-ui-manual.md) | [client manual](client-manual.md) | [deploy/README.md](../../deploy/README.md) |
[scripts README](../../deploy/scripts/README.md)

This guide takes you from nothing to a working Configuration Service on a Kubernetes cluster (k3s with Traefik is the model; other
clusters work with small changes). It is **generic**. Every name in it (`example.org`, `10.0.0.5`, `exampleowner`) is an **Example**. Use your own.

The fast way is the **guided scripts** (section 2). The manual commands behind each script step are in section 5.
Each step says **where** to run it, **what to run**, **what you should see**, and **If not**.

**Status.** The scripts and this guide were written from a real first deployment (single node k3s, Traefik, `local-path` storage) and its
problems (section 6). The scripts were tested only with fake `kubectl`, `curl` and `openssl` programs. Everything marked **Not tested**
was not run. See section 10.

**How to type the commands (read once).**
- Where a word still has angle brackets, like `<NAME>`, replace the **whole word, including the angle brackets**. If you type `<` by mistake, the shell
  treats it as "read from a file" and the command fails in a strange way (`No such file or directory`, or it waits for input). The scripts avoid placeholders.
- Run commands one block at a time. Do not paste a block that asks for a hidden password (`read -s`) together with other lines: the next lines are eaten as the password. The scripts are files for this reason.
- Never type a password on a command line. Never print a Secret with `-o yaml`.
- On k3s, `kubectl` needs `sudo` (it reads a root-only file). The scripts offer `sudo kubectl` by themselves. In the manual commands, put `sudo` before **each** `kubectl` if you need it.
  If you use `sudo kubectl`, run `sudo -v` first in the same terminal (it asks for your password once and keeps it for a few minutes). The `verify` step starts port-forwards in the background, and they use that saved sudo login. They cannot ask for a password, so without it `verify` stops with a message.

## Contents

1. [What you need, and the decisions](#1-what-you-need-and-the-decisions)
2. [The scripted path (do this first)](#2-the-scripted-path-do-this-first)
3. [Keycloak settings for the environment](#3-keycloak-settings-for-the-environment)
4. [Fresh test run (a second install, then clean up)](#4-fresh-test-run-a-second-install-then-clean-up)
5. [The manual path (the commands behind the scripts)](#5-the-manual-path-the-commands-behind-the-scripts)
6. [Troubleshooting](#6-troubleshooting)
7. [External nginx load balancer (modes b and c)](#7-external-nginx-load-balancer-modes-b-and-c)
8. [Backup, restore, upgrade and rollback](#8-backup-restore-upgrade-and-rollback)
9. [Before production (items for IT)](#9-before-production-items-for-it)
10. [What was checked, and the "Not tested" list](#10-what-was-checked-and-the-not-tested-list)

---

## 1. What you need, and the decisions

**You need:**
- A Kubernetes cluster and `kubectl` that can reach it (on a k3s node: `sudo kubectl get nodes` works).
- PostgreSQL **15 or newer** that runs **in the same cluster** as a pod you can `kubectl exec` into. It may be in any namespace. Its admin user is **not always `postgres`**: the scripts read the pod's `POSTGRES_USER`. (Managed or outside PostgreSQL: section 5, "Roles by hand".)
- Keycloak that the **pods** can reach, with the realm set up as in section 3.
- The images `ghcr.io/exampleowner/botto-config-api` and `.../botto-config-admin-ui` (Example owner). They exist after a release tag was pushed and both packages were set to **Public** on GitHub.
  The cluster then pulls them with **no secret**. (Private images, a private registry or no registry: see "Other image sources" below.)
- Two public host names that point to the cluster or to the load balancer, one for the UI and one for the API. Example: `config-ui.example.org` and `config-api.example.org`.
- `bash` 4+, `curl`, `base64`, `awk`, `sed`, `grep`, and `python3` (used to hash passwords; there is a fallback without it) on the host where you run the scripts.

**Decision 1: how people reach the service (the "exposure mode").**

| Mode | What it is | Choose it when | TLS ends at |
|---|---|---|---|
| a | Traefik Ingress with a TLS Secret | you have a certificate and key file for both names and Traefik is the front door | Traefik |
| b | Traefik Ingress, plain http | an external load balancer ends TLS and forwards http to Traefik on the node (port 80) | the external load balancer |
| c | two `LoadBalancer` Services (k3s ServiceLB) on two node ports | an external load balancer ends TLS and forwards http to **two node ports** (Example: 8081 for the UI, 8082 for the API) | the external load balancer |

For b and c, the nginx example is in section 7. Mode c adds a NetworkPolicy rule for the load balancer (see section 6, problem 1).

**Mode c: read this before you choose it (Not tested).** The two node ports speak **plain http on every address of the node**, not only for the load balancer. The two `LoadBalancer`
Services carry `loadBalancerSourceRanges` for the load balancer IP/32, but you must **also close the two ports with a firewall** for everyone else. Each Service also gets a **NodePort** (30000-32767) on every node address that `loadBalancerSourceRanges` does not protect: `expose` prints the two numbers, and the firewall must block them too (or the whole range), or allow only the load balancer. The UI has **no NetworkPolicy**. The NetworkPolicy rule for the API
is a second layer (defense in depth). Optional: label the node(s) that should open the ports with `kubectl label node NODE_NAME svccontroller.k3s.cattle.io/enablelb=true` (replace the whole word NODE_NAME with the node name; once one node has the label, ServiceLB runs only on labelled nodes).

**Modes a and b: Traefik v3 may cut the change stream every 60 seconds (Not tested).** Recent k3s versions ship Traefik v3, whose entrypoint read timeout defaults to 60 seconds. Applications poll every 5 seconds, so nothing breaks. An optional fix is in section 6, problem 12.

**Decision 2: where PostgreSQL is.** The scripts find it (StatefulSets with `postgres` in the name) and ask you to confirm: namespace, pod, service, port and admin user.

**Decision 3: the namespace and database names.** Defaults: namespace `configuration`, database `configuration`. The three database role names are **fixed**
(`configuration_owner`, `configuration_api`, `configuration_retention`; see section 4).

**Other image sources** (only if you cannot use public GHCR images):
- *Private GHCR images:* make a **classic** personal access token with only `read:packages`, put it in a docker config file at a hidden prompt, and create a `kubernetes.io/dockerconfigjson` Secret. Attach it to the service accounts `configuration-api` and `configuration-admin-ui` with `kubectl patch serviceaccount ... -p '{"imagePullSecrets":[{"name":"registry-pull"}]}'`. A better way is a patch in the overlay. Pulls of **new** pods fail with `unauthorized` when the token expires.
- *A private registry:* copy the images in (`docker pull`, `docker tag`, `docker push`), make the same pull Secret with the registry host, and set `newName` in the overlay.
- *No registry:* `docker build` on a PC, `docker save`, copy to **every** node, `sudo k3s ctr images import file.tar`, set `newName` without a registry and `imagePullPolicy: IfNotPresent` in the overlay. `ErrImageNeverPull` means a node is missing the import.
  All of this is **Not tested**.

---

## 2. The scripted path (do this first)

The script is `deploy/scripts/configsvc.sh`. It asks questions, shows you what it will do, runs `kubectl`, and never prints a password.
It saves your non-secret answers in `deploy/scripts/.answers.NAMESPACE.env` (git-ignored; the scripts README has the list). Details of every step: [scripts README](../../deploy/scripts/README.md).

### Step 2.1. Get the repository

**Where:** the k3s node (or any host that has `kubectl` for the cluster).

```bash
git clone https://github.com/exampleowner/botto-config.git
cd botto-config
```
Replace `exampleowner` with the GitHub account that holds the repository. No `git` on the node? Download the release tarball of the same version on a PC, copy it with `scp`, and run `tar xzf` (**Not tested**).

**You should see:** a folder with `deploy/`, `docs/`, `src/`. **If not:** `Repository not found`: the account name is wrong, or the repository is private (log in first).
Use the tag of the version you deploy for a stable copy: `git checkout v0.3.0` (Example version).

### Step 2.2. Look first: a dry run of everything

**Where:** the same host as step 2.1, in the repository folder.

```bash
bash deploy/scripts/configsvc.sh --dry-run all
```
**You should see:** every state-changing command printed as `[dry-run] ...`, secrets as `***`. Nothing changes. (Read-only discovery still runs: `kubectl get`, `SELECT` queries, the image tag lookup at `ghcr.io`.)
It asks for the namespace first. Answer the questions as for the real run; answers are **not** saved in a dry run. On a first install the overlay file does not exist yet: the `overlay` step prints what it would write, and `deploy` warns that a real run needs it. That is normal.

**If not:** `bash 4 or newer is needed`: use a newer bash. `kubectl cannot reach the cluster`: try `--kubectl "sudo kubectl"`. Any other error names the missing tool or value.

### Step 2.3. Run the steps in order

**Where:** the same host, in the repository folder. Each step needs the one before it.

Run `bash deploy/scripts/configsvc.sh all` to do everything with a question before each step, or run each subcommand alone (and repeat any of them).
Add `-n NAME` to name the namespace on the command line (Example: `-n configuration`).

| Step | Command | What you should see | If not |
|---|---|---|---|
| 1 | `bash deploy/scripts/configsvc.sh preflight` | tools ok; the cluster context, nodes, k3s version, Traefik, storage class. You type `yes` to confirm this is the right cluster. Then the PostgreSQL it found (namespace, pod, service, port, admin user) for you to confirm | Wrong cluster: type `no` and fix `kubectl config`. PostgreSQL not found: you type the values by hand. Admin user wrong (`role "..." does not exist`): see section 6, problem 5 |
| 2 | `bash deploy/scripts/configsvc.sh namespace` | `namespace/NAMESPACE created` (or "exists"). The script sets the labels `pod-security.kubernetes.io/warn=restricted` and `audit=restricted` (they only warn and audit; nothing is blocked; the manual path, section 5.1, sets the same two) | `Forbidden`: your account may not create namespaces |
| 3 | `bash deploy/scripts/configsvc.sh database` | the roles, the database, grants and `citext` in place; passwords: type `g` (random, kept only in the Secret) or `t` (typed, hidden, twice); then `has_password=t for all three roles` and `login ok` for each role through the cluster DNS name | `has_password` is `f`, or a login fails: section 6, problem 6. PostgreSQL older than 15: stop, upgrade it |
| 4 | `bash deploy/scripts/configsvc.sh secrets` | `configuration-db` exists (made in step 3). It asks for the registry-sync client secret (hidden) and stores `configuration-keycloak-sync` | `Replace ...?` questions: answer `n` to keep what is there |
| 5 | `bash deploy/scripts/configsvc.sh overlay` | questions: Keycloak address, realm, client ids, image owner and version (the latest release tag is looked up for you), host names, mode a, b or c. Then the private overlay is written to `deploy/k8s/overlays/local-NAMESPACE/` and rendered (kinds, names, images, hosts). A Keycloak check from inside the cluster should say `answered 200`. It prints the Keycloak client settings (section 3) | `Keycloak did not answer 200`: section 6, problem 9. Version not found: type it (the release tag without `v`) |
| 6 | `bash deploy/scripts/configsvc.sh deploy` | the old migrate Job deleted, part 1 applied, the migrate Job log (`Migration job finished: N migration(s) applied.`), then the rest applied, the rollouts done, and the first registry sync log (`Registry sync finished: ran=True succeeded=True ...`) | Migrate Job failed: section 6, problem 7. `ImagePullBackOff`: the package is not Public, or the tag does not exist (`kubectl -n NAMESPACE describe pod`) |
| 7 | `bash deploy/scripts/configsvc.sh expose` | mode a: a TLS Secret made from your certificate and key **files** (the key is never printed); mode b: plain http Ingress; mode c: two LoadBalancer Services, the NetworkPolicy rule, and an nginx hint (it also prints the two node ports that Kubernetes allocated for them; the nginx host must use these. **Block these node ports from outside**, with the firewall or a security group, so that only the nginx host can reach them). Then Ingresses and Services are listed | `no such file`: check the two file paths. The certificate check names the problem: a host not covered by the certificate, a date, or a key that does not belong to it (section 5.6 has the same checks by hand) |
| 8 | `sudo -v` first if you use `sudo kubectl` (the background port-forwards use the saved sudo login and do not ask for a password), then `bash deploy/scripts/configsvc.sh verify` | pods listed, `/health/live` 200, `/health/ready` 200, the UI health page 200, and "API answers 401 without a token". Optional: the same on the public address, and a token test with a client id and secret (only status codes are shown: 200 or 403 = token accepted, 401 = issuer or audience wrong) | 000 on the public address: DNS, the load balancer or the NetworkPolicy: section 6, problems 1 and 2 |

(NAMESPACE means the namespace you chose.) Mode a: step 7 checks the certificate **before** it writes the overlay or makes the Secret (both host names covered by the alternative names, a wildcard counts; not expired, a warning under 14 days; the key belongs to the certificate; a key with a passphrase is refused). It prints no key material. The three `openssl` lines of section 5.6 are the same checks by hand.
Renewal (every 90 days with Let's Encrypt): check the new files the same way, then run `expose` again with the new file paths; it replaces the Secret (with `replace`, never `apply`).

### Step 2.4. Sign in

**Where:** a browser on your PC.

Open `https://config-ui.example.org` (your UI name) in a browser. You should be sent to Keycloak, sign in as a user with the `platform-admin` role, and come back to the Settings page with the environment band at the top.

**If not:** `Invalid parameter: redirect_uri`: section 3 and section 6, problem 8. "No access": the user lacks `platform-admin`. A white page: `kubectl -n NAMESPACE logs deploy/configuration-admin-ui`.

### Step 2.5. Check the sample, if you like

**Where:** a PC that can reach the API address (the sample is a .NET program; the client manual says what it needs).

The client sample reads two keys for a pair. Follow the "quick start" of the [manuals page](README.md) and the [client manual](client-manual.md) (section 19 lists the error words).

**If not:** `401` or `403` from the API: section 6, problem 9. A key that is not found: the pair, the application or the key name is spelled differently (the client manual, section 16, lists the error words).

---

## 3. Keycloak settings for the environment

The full click-by-click procedure is in the [Keycloak guide](keycloak-guide.md). For one environment you need:

| Item | Value | Keycloak guide |
|---|---|---|
| Realm | one per environment, Organizations on, access token lifetime at most 5 minutes | A1 |
| Client scope `configuration-api` | with an **audience mapper** that puts `configuration-api` into `aud` (the API refuses tokens without it) | A3 |
| Client `configuration-api`, role `platform-admin` | the audience client | A4 |
| Admin UI client `configuration-admin-ui` | public client, standard flow, PKCE `S256`. See the three lines below | A6 |
| Registry-sync client `configuration-registry-sync` | confidential, service account on, the five read-only `realm-management` roles, scope `kc-admin-api` as **Default**. Its secret goes into step 4 of the scripts | A7 |
| One consumer client per application and tenant pair | as in the guide | A8 |

The UI client needs the **UI https address** in three places. Without them sign-in stops with `Invalid parameter: redirect_uri`. Example values:

```
Valid redirect URIs:             https://config-ui.example.org/*
Valid post logout redirect URIs: https://config-ui.example.org/*
Web origins:                     https://config-ui.example.org
```
(The `overlay` and `expose` steps print these lines with your host.) If you also use a second UI (for example a trial, section 4), add its address too.

**The issuer must match.** The API compares the `iss` claim of every token with `Authentication__Authority`. Use the address the **browser** uses for Keycloak. The pods must be able to resolve and reach it: a hosts-file entry on your PC does not help pods. A Keycloak with a **private CA** certificate needs a change that is not in the manifests (**Not tested**). A plain `http` Keycloak needs `Authentication__RequireHttpsMetadata=false` (the script adds it for an `http://` address; test only).
**Organization claims stay OFF** (`Authorization__OrganizationClaimsEnabled=false`): the script writes this into the overlay. Do not change it.

---

## 4. Fresh test run (a second install, then clean up)

Use this to try everything again from zero without touching your first install. Example: namespace `configuration-trial`, database `configuration_trial`.

### What is shared, and what is separate

| Thing | Shared or separate | Detail |
|---|---|---|
| Namespace, answers file `deploy/scripts/.answers.configuration-trial.env`, overlay folder `deploy/k8s/overlays/local-configuration-trial/`, Secrets, pods, Services, Ingresses, NetworkPolicy | **separate** | one set per namespace (`-n configuration-trial`) |
| Database | **separate** | the second database name, Example `configuration_trial` |
| The **three role names** | **shared, fixed** | `configuration_owner`, `configuration_api`, `configuration_retention`. `configuration_api` and `configuration_retention` are written into the migrations 002, 003 and 004, so they cannot be renamed. `configuration_owner` is not in the migrations, but the scripts fix it too (the script `database` step creates exactly these three). A hand-made install may use another owner name |
| **Role passwords** | **shared** | a role exists once per PostgreSQL **server**, not per database. It has **one** password |
| Host names | must be **different** | for example `trial-ui.example.org`, or skip `expose` and test through port-forwards (`verify` does that) |
| Node ports (mode c) | must be **different** | the first install holds 8081 and 8082, so use for example 8091 and 8092 |
| Keycloak | shared realm; the UI client needs the trial UI address too (section 3) | or use only the port-forward and skip sign-in |
| Cluster-scoped objects | **only the namespace itself** | the manifests have no ClusterRole, no PersistentVolume and no CRD. The namespace is removed by `teardown`. Files on disk (overlay folder and answers file) stay and are git-ignored |

### The shared roles (read this before you run `database` for the trial)

The `database` step sees that the three roles exist and have passwords, and that the new namespace has no `configuration-db` Secret. It does **not** reset them by default (a reset
would break the first install). It offers three choices (`CS_EXISTING_PW_MODE`):

- **c (default, recommended): copy the passwords** from the first install's Secret. The script lists the namespaces that have one, asks which to use, writes the new Secret with the new database name,
  and tests the three logins. The passwords are not shown. (**Not tested** on a real cluster.)
- **t: type the existing passwords** (hidden). Use it if you know them.
- **r: reset.** The script **always** needs the typed word `reset` and names the other databases that use the roles when it finds some. The first install then fails to connect until its Secret is updated. Not recommended.
- Or use a separate PostgreSQL server for the trial (then nothing is shared).

### Run it

```bash
bash deploy/scripts/configsvc.sh -n configuration-trial --dry-run all     # look first
bash deploy/scripts/configsvc.sh -n configuration-trial all
```
When it asks: database name `configuration_trial`; different host names (or stop after `deploy` and use `verify`); in mode c, different node ports.
The trial uses its own answers file automatically (`.answers.configuration-trial.env`).

### Clean up

```bash
bash deploy/scripts/configsvc.sh -n configuration-trial teardown
```
What it deletes, and what it asks:
1. **The namespace** `configuration-trial` with all its workloads and Secrets. You type the namespace name; the text shows the kube context, so check that it is the cluster you mean.
2. Then "Also drop the database and the three roles?" (default no). If yes:
   - **The database.** You type the database name. There is **no default**. **Type `configuration_trial`, never `configuration`.** Then you confirm with the word `drop-db:configuration_trial` (a separate word, so that a database and a namespace that share a name are never confirmed by one `--confirm`). A database that `configuration_owner` does not own needs a second typed word, `drop-foreign-db`.
   - **The roles** are dropped **only if no other database uses them**, and only after you type `drop-roles`. It checks every other database for ownership, grants (also grants on the database itself) and objects of those roles. Your first database uses them, so the script says "The roles are NOT dropped" and lists it. This is what you want.
3. Not touched: the overlay folder `deploy/k8s/overlays/local-configuration-trial/` and the answers file. Delete them by hand if you like (`rm -r` the folder, `rm` the file).
4. Also remove the trial's Keycloak redirect URIs, DNS records and nginx server blocks by hand.

Teardown does not drop the roles of a database that was not the trial, and it cannot fix a password you reset. **Not tested** on a real cluster.

---

## 5. The manual path (the commands behind the scripts)

For people who want to see what the scripts do. Use the same order. Example values: namespace `configuration`, PostgreSQL in namespace `postgres-ns`, pod `postgres-0`, admin user `pgadmin`. The scripts README has details of how they handle secrets.

### 5.1 Facts and namespace

```bash
kubectl config current-context && kubectl get nodes -o wide     # the right cluster?
kubectl get statefulset -A | grep -i postgres                    # where is PostgreSQL?
kubectl -n postgres-ns get pod postgres-0 -o jsonpath='{.spec.containers[*].env[?(@.name=="POSTGRES_USER")].value}'; echo   # admin user (a name, not a secret)
kubectl create namespace configuration
kubectl label namespace configuration pod-security.kubernetes.io/warn=restricted pod-security.kubernetes.io/audit=restricted
```
**You should see** the cluster you expect, the PostgreSQL pod, its admin user, and `namespace/configuration created`. **If not:** `role "postgres" does not exist` later means you used the wrong admin user: use the one printed here.

### 5.2 Roles by hand (also for a PostgreSQL outside the cluster)

Open psql in the pod: `kubectl exec -it -n postgres-ns postgres-0 -- psql -U pgadmin` (if the login needs a password: `... -- sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" psql -U pgadmin'`). Check `SHOW server_version;` is 15 or newer. Then:

```sql
CREATE ROLE configuration_owner     LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE;
CREATE ROLE configuration_api       LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE;
CREATE ROLE configuration_retention LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE;
\password configuration_owner
\password configuration_api
\password configuration_retention
CREATE DATABASE configuration OWNER configuration_owner;
REVOKE ALL ON DATABASE configuration FROM PUBLIC;
GRANT CONNECT ON DATABASE configuration TO configuration_api, configuration_retention;
\c configuration
CREATE EXTENSION IF NOT EXISTS citext;
\c postgres
SELECT rolname, rolsuper, rolcanlogin, (rolpassword IS NOT NULL) AS has_password FROM pg_authid WHERE rolname LIKE 'configuration%' ORDER BY 1;
```
`\password` asks twice and shows nothing. (A plain `ALTER ROLE ... PASSWORD 'text'` would put the text in your history and maybe in the server log.) Use letters and digits only (12+ characters): `;` `=` `'` `"` and spaces break a connection string.
**You should see** three rows with `rolsuper f`, `rolcanlogin t`, `has_password t`. **If not:** `has_password f` means the role has no password: run `\password` for it (problem 6). The roles must exist **before** the migration runs (migration 002 grants only to roles that exist). A managed PostgreSQL may need `CITEXT` allow-listed first, or an administrator to run `CREATE EXTENSION citext;` once. `deploy/db/create-roles.sql` is the same for a platform team.

### 5.3 Secrets

Two Secrets with fixed names and keys. Make the files in a private folder, create the Secrets, remove the files:

```bash
umask 077
D=$(mktemp -d /dev/shm/cs.XXXXXX 2>/dev/null || mktemp -d)
HOST=postgres.postgres-ns.svc.cluster.local        # Example: SERVICE.NAMESPACE.svc.cluster.local of your PostgreSQL
read -rsp 'Password of configuration_api: ' PW; echo
printf 'Host=%s;Port=5432;Database=configuration;Username=configuration_api;Password=%s' "$HOST" "$PW" > "$D/ConnectionStrings__Configuration"
read -rsp 'Password of configuration_retention: ' PW; echo
printf 'Host=%s;Port=5432;Database=configuration;Username=configuration_retention;Password=%s' "$HOST" "$PW" > "$D/ConnectionStrings__Retention"
read -rsp 'Password of configuration_owner: ' PW; echo
printf 'Host=%s;Port=5432;Database=configuration;Username=configuration_owner;Password=%s' "$HOST" "$PW" > "$D/ConnectionStrings__Migrations"
read -rsp 'Client secret of configuration-registry-sync: ' PW; echo
printf '%s' "$PW" > "$D/KeycloakSync__ClientSecret"; unset PW
kubectl -n configuration create secret generic configuration-db \
  --from-file="$D/ConnectionStrings__Configuration" --from-file="$D/ConnectionStrings__Retention" --from-file="$D/ConnectionStrings__Migrations"
kubectl -n configuration create secret generic configuration-keycloak-sync --from-file="$D/KeycloakSync__ClientSecret"
shred -u "$D"/* 2>/dev/null; rm -rf "$D"; unset D
```
Paste this **one line at a time** (it has hidden prompts). **You should see** `secret/... created` twice. Check without showing values: `kubectl -n configuration get secret configuration-db -o go-template='{{range $k,$v := .data}}{{$k}} {{len $v}}{{"\n"}}{{end}}'`.
To change a Secret later: `kubectl create secret generic ... --dry-run=client -o yaml | kubectl replace -f -`, then `kubectl -n configuration rollout restart deploy/configuration-api`. Use `replace`, never `apply`: `apply` copies the values into an annotation.
(Test the logins as in section 8, "Test a login".)

### 5.4 The overlay

Copy the repository's test overlay to a private, git-ignored folder and fill it in:

```bash
cp -r deploy/k8s/overlays/test deploy/k8s/overlays/local-configuration
```
Open `deploy/k8s/overlays/local-configuration/kustomization.yaml` and replace every placeholder: `namespace:`, the two `newName` (Example `ghcr.io/exampleowner/botto-config-api` and `...-admin-ui`), the two `newTag`, `REPLACE_KEYCLOAK_HOST/realms/REPLACE_REALM` (twice), `REPLACE_API_HOST`, `REPLACE_UI_HOST`, `REPLACE_TLS_SECRET_NAME` and `UI_API_UPSTREAM` (full name, `configuration-api.configuration.svc.cluster.local:80`: nginx ignores the DNS search list). Mode b: remove `/spec/tls` and the `router.entrypoints` annotation (the script uses `web` there). Mode c: delete both Ingresses with `$patch: delete` and add the two LoadBalancer Services and the NetworkPolicy rule (section 6, problem 1). The script `overlay` writes all this for you; read `deploy/k8s/overlays/local-*/kustomization.yaml` after one run to see it.
Check and render:

```bash
grep -n "REPLACE\|example.invalid" deploy/k8s/overlays/local-configuration/kustomization.yaml     # must print nothing
kubectl kustomize deploy/k8s/overlays/local-configuration > /dev/null && echo rendered ok
```
**If not:** `does not exist; cannot merge or replace`: a name in a patch target is misspelled.

### 5.5 Deploy: migrate first, then the rest

```bash
kubectl -n configuration delete job configuration-migrate --ignore-not-found
kubectl apply -k deploy/k8s/overlays/local-configuration -l 'app.kubernetes.io/component notin (api,ui,cron)'
kubectl -n configuration wait --for=condition=complete job/configuration-migrate --timeout=10m
kubectl -n configuration logs job/configuration-migrate
kubectl apply -k deploy/k8s/overlays/local-configuration
kubectl -n configuration rollout status deploy/configuration-api --timeout=5m
kubectl -n configuration rollout status deploy/configuration-admin-ui --timeout=5m
kubectl -n configuration create job --from=cronjob/configuration-registry-sync registry-sync-first
kubectl -n configuration wait --for=condition=complete job/registry-sync-first --timeout=4m
kubectl -n configuration logs job/registry-sync-first
```
The tables must exist before the API starts, so the first apply leaves out the API, UI and CronJobs (labels `api`, `ui`, `cron`).
**You should see:** `Migration job finished: N migration(s) applied.` (a `libgssapi_krb5.so.2` line before it is harmless), the rollouts finished, and `Registry sync finished: ran=True succeeded=True ...`.
**If not:** section 6, problems 7 and 9, and `kubectl -n configuration describe pod NAME` (Events). A finished Job is kept 24 hours; applying later creates it again, which is harmless (`0 migration(s) applied`).

### 5.6 Expose

- **Mode a:** make the TLS Secret from files in a private folder, never print the key:
  ```bash
  openssl x509 -in fullchain.pem -noout -subject -ext subjectAltName -enddate     # both names listed, date in the future
  openssl x509 -in fullchain.pem -noout -pubkey | openssl sha256                  # these two hashes must be equal
  openssl pkey -in privkey.pem -pubout | openssl sha256
  kubectl -n configuration create secret tls configuration-tls --cert=fullchain.pem --key=privkey.pem
  ```
  Renewal: `kubectl -n configuration create secret tls configuration-tls --cert=fullchain.pem --key=privkey.pem --dry-run=client -o yaml | kubectl replace -f -`. Use `replace`, not `apply`, and put `sudo` before **each** `kubectl` if needed. Then remove the key copy (`shred -u privkey.pem`).
- **Mode b and c:** the overlay holds it; section 7 has the nginx side.

### 5.7 Verify

**Where:** the host that has `kubectl` for the cluster. Use two terminals (the port-forward keeps running in the first).

```bash
kubectl -n configuration port-forward deploy/configuration-api 19090:9090 18080:8080      # terminal 1
curl -s -o /dev/null -w "ready: %{http_code}\n" http://127.0.0.1:19090/health/ready       # terminal 2: 200
curl -s -o /dev/null -w "8080 health (404): %{http_code}\n" http://127.0.0.1:18080/health/ready
curl -s -o /dev/null -w "no token (401): %{http_code}\n" http://127.0.0.1:18080/v1/runtime/configuration
```
Health and metrics are only on port 9090, which is in no Service and no Ingress. Keep it so.
**You should see:** `ready: 200`, `8080 health (404): 404` and `no token (401): 401`. **If not:** `unable to listen on port`: the local port is in use, pick other numbers. `ready: 000`: the port-forward is not running (terminal 1 shows the error). `ready: 503`: the API is not ready, read `kubectl -n configuration logs deploy/configuration-api` (usually the database; section 6, problems 6 and 7). Stop the port-forward with Ctrl-C in terminal 1.

---

## 6. Troubleshooting

These are real problems from the first practice deployment.

### Problem 1: nginx says `Connection refused`, clients get 502, but `curl` on the node works (mode c)

**Why:** kube-router (the NetworkPolicy engine of k3s) rejects traffic that comes from **outside** the cluster to the API pods unless a rule names its source. The base rule allows port 8080 only from the ingress controller namespace and the UI pods. The UI has **no** policy, so it worked while the API did not.
**Fix:** a NetworkPolicy ingress rule for the API on 8080 from the load balancer IP and the node IP. The script (mode c) writes it. On the first real deployment this rule was needed: without it the API refused the load balancer. Keep it. It is a second layer (defense in depth) next to `loadBalancerSourceRanges` on the two Services and your firewall; it does not replace them, and the UI has no policy at all. Example rule (the 10.0.0.x values are Examples):

```yaml
- from:
    - ipBlock: {cidr: 10.0.0.9/32}   # the external load balancer
    - ipBlock: {cidr: 10.0.0.5/32}   # this node
  ports:
    - {protocol: TCP, port: 8080}
```
**Diagnose, in this order:**

```bash
# 1. On the node: the API through its node port. 401 is correct (no token). 000 or refused means the Service or ServiceLB is wrong.
curl -sS -o /dev/null -w '%{http_code}\n' http://127.0.0.1:8082/v1/runtime/configuration
# 2. On the load balancer host, to the node: the same URL with the node address.
curl -sS -o /dev/null -w '%{http_code}\n' --max-time 5 http://10.0.0.5:8082/v1/runtime/configuration
# 3. The nginx error log on the load balancer host (the path may differ):
sudo tail -n 30 /var/log/nginx/error.log          # look for: connect() failed (111: Connection refused) while connecting to upstream
# 4. The policies, and the rule list:
kubectl -n configuration get networkpolicy
kubectl -n configuration describe networkpolicy configuration-api
```
Step 1 gives 401 and step 2 gives `Connection refused` or a timeout, **and** the UI port works from step 2: it is the NetworkPolicy. As a quick proof only, delete the policy (`kubectl -n configuration delete networkpolicy configuration-api`), test step 2 again, then re-apply the overlay (`kubectl apply -k deploy/k8s/overlays/local-configuration`) to bring it back. kube-router writes its rules into iptables chains named `KUBE-NWPLCY-...` and `KUBE-POD-FW-...`: `sudo iptables -S | grep KUBE-NWPLCY | head` shows them (a hint, **Not tested**).
If step 2 also fails for the UI port: a firewall between the hosts, or ServiceLB (`kubectl -n kube-system get pods | grep svclb`) is not running.

### Problem 2: 404 `page not found`, or a certificate warning on the front door

`404 page not found` from Traefik: the Ingress host does not match the name you typed (`kubectl -n configuration describe ingress`). A certificate error or "TRAEFIK DEFAULT CERT": the TLS Secret name in the Ingress is wrong or the Secret is missing (mode a). Check the date served: `openssl s_client -connect 10.0.0.5:443 -servername config-ui.example.org </dev/null 2>/dev/null | openssl x509 -noout -enddate`.

### Problem 3: pods `ImagePullBackOff`

`kubectl -n configuration describe pod NAME`, read Events. `unauthorized` or `denied`: the package is private (set it to Public, or use a pull Secret). `manifest unknown`: the tag does not exist. `no such host`: no internet or DNS for `ghcr.io`.
Public images need **no** secret. Test one pull: `kubectl -n configuration run pulltest --rm -i --restart=Never --image=ghcr.io/exampleowner/botto-config-admin-ui:0.3.0 --command -- true` (Example owner and version). An `executable file not found` error still proves the pull worked.

### Problem 4: a `would violate PodSecurity` warning

Harmless. The scripts print a note about it. A short-lived test pod (the Keycloak check, or the pull test) is not as strict as the "restricted" standard, and a pod security label or a cluster default only **warns**; it does not block. The service's own pods are written to meet the standard (non-root, read-only files, no extra rights).

### Problem 5: `role "postgres" does not exist`

The PostgreSQL admin user is not `postgres` (the pod was made with another `POSTGRES_USER`). Read the user name from the pod (a name, not a secret):
`kubectl -n postgres-ns get pod postgres-0 -o jsonpath='{.spec.containers[*].env[?(@.name=="POSTGRES_USER")].value}'`. The scripts do this in `preflight` and ask you to confirm; type the right one if it is wrong. In the manual commands use `psql -U` with that name (the Example is `pgadmin`). PostgreSQL may also be in any namespace: `kubectl get statefulset -A | grep -i postgres`.

### Problem 6: roles have no password (`has_password` is `f`), or `password authentication failed`

`CREATE ROLE` without a password leaves the role without one, so nobody can log in. Check (this shows only `t` or `f`):
`SELECT rolname, (rolpassword IS NOT NULL) AS has_password FROM pg_authid WHERE rolname LIKE 'configuration%';` The `database` step sets passwords, checks `has_password`, and tests a real login per role; run it again and choose to set them.
`password authentication failed` for a role that has one: the Secret holds another password than the role. Run `database` again (it tests the Secret's passwords and offers a reset). A reset changes the **shared** roles: see section 4 before you do it with two databases.
`no pg_hba.conf entry`: the pod network is not allowed in `pg_hba.conf` (ask the database owner).

### Problem 7: the migrate Job failed

`kubectl -n configuration logs job/configuration-migrate`. `Job migrate failed (NpgsqlException)`: connection or password (test the owner login). `permission denied for schema public` or `database`: the owner role does not own the database. `permission denied to create extension`: `citext` was not created by the admin. A message naming keys: a data check of migration 005; fix those keys (names only are shown), delete the Job and run `deploy` again. If the roles did not exist when migration 002 ran, create them and run the grant blocks of `002_grants.sql`, `003_registry_sync_log.sql` and `004_registry_admin.sql` as `configuration_owner`.

### Problem 8: sign-in says `Invalid parameter: redirect_uri`

The UI client in Keycloak does not list the UI https address. Add it to **Valid redirect URIs**, **Valid post logout redirect URIs** and **Web origins** (section 3). A white page or "The application is not set up": `kubectl -n configuration logs deploy/configuration-admin-ui`. A banner about different environment names: `Service__EnvironmentName` and `UI_ENVIRONMENT_NAME` differ.

### Problem 9: Keycloak cannot be reached, or every API call is 401

From inside the cluster: `kubectl -n configuration run kc-check --rm -i --restart=Never --image=curlimages/curl:8.11.1 -- curl -s -o /dev/null -w "%{http_code}\n" https://keycloak.example.org/realms/example/.well-known/openid-configuration` (Example address; the script does this for you). Expect `200`. `000`: curl got no answer, because of DNS or a firewall from the pods (curl's exit code is 6, 7 or 28), or because it does not trust the certificate (a private CA: `curl` stops with exit code 60 and `-w` still prints `000`; the exit code appears as `command terminated with exit code 60`). `404`: wrong base or realm (the `/auth` prefix?). 401 on every call: compare the `iss` of a token with `Authentication__Authority` character by character; check the audience mapper; read `kubectl -n configuration logs deploy/configuration-api`. 403: the user or client has no role or scope, or you expected a pair editor while organization claims are off.

### Problem 10: `<` or `>` in a command did something strange

You typed a placeholder like `<ADMIN_USER>` with its angle brackets. The shell reads `<` as "take input from a file". Replace the **whole word, including the angle brackets**, with a real value (Example: `pgadmin`). The scripts have no placeholders.

### Problem 11: the red run on GitHub after a tag

See [deploy/README.md](../../deploy/README.md), "Tag noise", and [publishing-nuget.md](publishing-nuget.md), section 8. It is cosmetic.

### Problem 12: the change stream is cut every 60 seconds (modes a and b, Traefik v3)

**Not tested.** Recent k3s versions ship Traefik v3. Its entrypoint read timeout (`respondingTimeouts.readTimeout`) defaults to 60 seconds, which may end the long-lived `GET /v1/runtime/changes` stream once a minute (I could only reason about this offline; check it on your cluster with `curl -N` as in section 7). Applications reconnect and still poll every 5 seconds, so nothing breaks; you only see reconnects.
**Optional fix** (changes Traefik for **every** application on this cluster; the scripts never apply it). Write this file on the node, read it, then apply it:

```yaml
apiVersion: helm.cattle.io/v1
kind: HelmChartConfig
metadata:
  name: traefik
  namespace: kube-system
spec:
  valuesContent: |-
    additionalArguments:
      - "--entryPoints.web.transport.respondingTimeouts.readTimeout=3600s"
      - "--entryPoints.websecure.transport.respondingTimeouts.readTimeout=3600s"
```
Use a large finite value such as `3600s`, not `0`: `0` removes the slow-client limit for every application behind this Traefik, so one stalled client could hold a connection open for ever. One hour is longer than any normal stream cycle, and Applications reconnect anyway.
`kubectl apply -f traefik-config.yaml` makes k3s redeploy Traefik (a short break at the front door). To undo it: `kubectl -n kube-system delete helmchartconfig traefik`. Mode a uses `websecure`, mode b uses `web`; the file sets both. If you already have a `HelmChartConfig` named `traefik`, merge the two `additionalArguments` into it instead of replacing it.

### Other quick checks

| What you see | What to do |
|---|---|
| `CreateContainerConfigError` | a Secret or key is missing: `kubectl -n configuration describe pod NAME`; redo `secrets` |
| API pod not ready | `kubectl -n configuration logs deploy/configuration-api`: usually the database; `describe pod` shows the failing probe |
| UI shows "502 The API is not reachable" | `UI_API_UPSTREAM` wrong (use the full `.svc.cluster.local` name), API pods not ready, or the NetworkPolicy blocks the UI |
| Changes reach applications late | a proxy buffers or times out the change stream (section 7; with Traefik v3 see problem 12). Applications still poll every 5 seconds |
| Anything else | `kubectl -n configuration get events --sort-by=.lastTimestamp`; `logs NAME --previous` for a crashed pod |

---

## 7. External nginx load balancer (modes b and c)

For modes b and c, TLS ends on an external nginx (for example with certbot) that forwards plain http. **Not tested** on a real load balancer: this is an Example built from the settings the service needs.
Use **two server blocks**, one for each host name.

What the service needs from any proxy:
- `Host` kept, `X-Forwarded-For`, and `X-Forwarded-Proto https`.
- For the change stream `GET /v1/runtime/changes` (Server-Sent Events): **no response buffering, no cache, HTTP/1.1 with `Connection ""`, a read timeout longer than the heartbeat.**
  The service sends a comment line (`: heartbeat`) every **15 seconds** (`Notifications:HeartbeatSeconds`, default 15, found in `Dispatcher.cs` and `appsettings.json`). The API also sends the header `X-Accel-Buffering: no`, which nginx obeys, but set the options below anyway. The stream also ends by itself when the token expires (at most 5 minutes) and clients reconnect, so correctness never depends on it.
  `proxy_read_timeout 3600s` is a safe value (anything above 15 seconds works; nginx's default of 60 seconds also works but leaves little room).

**Mode c** (two node ports; the 10.0.0.x addresses and ports are Examples):

```nginx
upstream configsvc_ui  { server 10.0.0.5:8081; }
upstream configsvc_api { server 10.0.0.5:8082; }

server {
    listen 443 ssl;
    server_name config-ui.example.org;
    ssl_certificate     /etc/letsencrypt/live/config-ui.example.org/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/config-ui.example.org/privkey.pem;
    location / {
        proxy_pass http://configsvc_ui;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto https;
    }
}

server {
    listen 443 ssl;
    server_name config-api.example.org;
    ssl_certificate     /etc/letsencrypt/live/config-api.example.org/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/config-api.example.org/privkey.pem;
    location / {
        proxy_pass http://configsvc_api;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto https;
    }
    # The change stream (Server-Sent Events)
    location = /v1/runtime/changes {
        proxy_pass http://configsvc_api;
        proxy_http_version 1.1;
        proxy_set_header Connection "";
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto https;
        proxy_buffering off;
        proxy_cache off;
        gzip off;
        proxy_read_timeout 3600s;
    }
}
```
**Mode c warning (Not tested).** The two node ports are plain http on **every** address of the node. Besides `loadBalancerSourceRanges` (written by the script for the load balancer IP/32), allow only the load balancer to reach those ports with a firewall on the node. Each Service also has a **NodePort** (30000-32767, printed by `expose`) that `loadBalancerSourceRanges` does not protect; its traffic is rewritten to the node IP, which the NetworkPolicy rule allows. Block those two ports (or the whole range 30000-32767) from outside the node, or allow only the load balancer IP. Option to try, **Not tested**: `allocateLoadBalancerNodePorts: false` on the two Services (k3s ServiceLB may forward through the NodePort, so it may break them); the script does not set it. The UI has no NetworkPolicy.

**Mode b** is the same, but both `upstream` blocks point to Traefik's plain http port on the node (`server 10.0.0.5:80;`) and `Host $host` must stay, because Traefik routes by host name.
For modes a and b the front door is Traefik: see section 6, problem 12 (its default timeout may cut the stream). Keep a port-80 server that redirects to https if you like. Check the syntax and reload: `sudo nginx -t && sudo systemctl reload nginx`.

**You should see** from any PC: `curl -sS -o /dev/null -w '%{http_code}\n' https://config-api.example.org/v1/runtime/configuration` gives `401`, and the UI address opens the sign-in. Stream test with a token: `curl -N -H "Authorization: Bearer TOKEN" -H "Accept: text/event-stream" https://config-api.example.org/v1/runtime/changes` prints a `revision` event at once, then a heartbeat line about every 15 seconds. (Put a real token in place of the whole word TOKEN; never paste a token into a shared place.)
**If not:** 502 with `Connection refused` in the nginx log: section 6, problem 1. Events arrive late or in bursts: buffering is on somewhere (check `proxy_buffering off` took effect: `sudo nginx -T | grep -n proxy_buffering`).

---

## 8. Backup, restore, upgrade and rollback

The database is the only thing that holds your data. Pods, Secrets and manifests can be rebuilt. Back up the service database and **copy the dumps off the node** (the dump holds all your settings and history: treat it like a secret, never put it in git). The roles are **not** part of a per-database dump: after a rebuild of the PostgreSQL server, create the roles first, with the same names.

Set these once in your shell (Examples; use your own values, and write them without angle brackets):

```bash
PGNS=postgres-ns; PGPOD=postgres-0; PGADMIN=pgadmin; DB=configuration; NS=configuration
```
(Put `sudo` before each `kubectl` if needed.)

### Test a login (no password on a command line)

```bash
kubectl -n "$PGNS" exec -it "$PGPOD" -- psql -h postgres.postgres-ns.svc.cluster.local -U configuration_api -d "$DB" -c 'SELECT current_user'
```
It asks for the password (hidden). Expect `configuration_api`. (Example host: your PostgreSQL service address. The `database` script step does this for all three roles.)

### Make a backup

```bash
umask 077; mkdir -p ~/configuration-backups
kubectl -n "$PGNS" exec "$PGPOD" -- sh -c 'PGPASSWORD="${POSTGRES_PASSWORD:-}" pg_dump -U "$1" -Fc "$2"' sh "$PGADMIN" "$DB" > ~/configuration-backups/"$DB"-$(date +%Y%m%d-%H%M).dump
ls -l ~/configuration-backups
```
**You should see:** a file larger than zero. **If not:** a zero-byte file means the command failed; run it without `> file` to read the error (wrong admin user: section 6, problem 5). Check the dump is readable: `kubectl -n "$PGNS" exec -i "$PGPOD" -- pg_restore -l < FILE | head` (replace the whole word FILE with the dump path); expect `TABLE config ...` and `EXTENSION - citext`. Then copy it off the node (`scp`, or your backup tool).

### Test a restore (once, before you need it)

Restore into a scratch database; the real one is not touched:

```bash
kubectl -n "$PGNS" exec "$PGPOD" -- psql -U "$PGADMIN" -c 'CREATE DATABASE configuration_restore_test'
kubectl -n "$PGNS" exec -i "$PGPOD" -- pg_restore -U "$PGADMIN" -d configuration_restore_test < ~/configuration-backups/YOUR-FILE.dump
kubectl -n "$PGNS" exec "$PGPOD" -- psql -U "$PGADMIN" -d configuration_restore_test -At -c "SELECT count(*) FROM config.key_definition"
kubectl -n "$PGNS" exec "$PGPOD" -- psql -U "$PGADMIN" -c 'DROP DATABASE configuration_restore_test'
```
(Replace the whole word YOUR-FILE.dump.) Compare the count with the live database. **If not:** `role "..." does not exist` during restore: create the roles first.

### A real restore, with rotate-epoch

**Why the epoch step matters.** Every change moves a **revision** (`epoch` plus a number). Applications ignore a revision that is equal to or older than the one they hold **inside the same epoch**. A restore brings back the old numbers **and the old epoch**, so applications would keep serving values that no longer exist, with no error. `rotate-epoch` gives the service a new epoch, and every client reloads. **Run it once after every restore.**

1. Stop the writers:
   ```bash
   kubectl -n "$NS" scale deploy/configuration-api --replicas=0
   kubectl -n "$NS" patch cronjob configuration-registry-sync -p '{"spec":{"suspend":true}}'
   kubectl -n "$NS" patch cronjob configuration-retention -p '{"spec":{"suspend":true}}'
   ```
   Wait until `kubectl -n "$NS" get deploy configuration-api` shows `0/0`. Applications keep their last values while the API is down.
2. Replace the database (the old one is deleted: make a fresh dump first if it is still readable):
   ```bash
   kubectl -n "$PGNS" exec "$PGPOD" -- psql -U "$PGADMIN" -c "DROP DATABASE $DB WITH (FORCE)"
   kubectl -n "$PGNS" exec "$PGPOD" -- psql -U "$PGADMIN" -c "CREATE DATABASE $DB OWNER configuration_owner"
   kubectl -n "$PGNS" exec "$PGPOD" -- psql -U "$PGADMIN" -d "$DB" -c "REVOKE ALL ON DATABASE $DB FROM PUBLIC; GRANT CONNECT ON DATABASE $DB TO configuration_api, configuration_retention"
   kubectl -n "$PGNS" exec -i "$PGPOD" -- pg_restore -U "$PGADMIN" -d "$DB" < ~/configuration-backups/YOUR-FILE.dump
   ```
   The dump holds the table rights, so they come back with it. **If not:** `database is being accessed by other users`: something still holds a connection (check step 1). `role "configuration_owner" does not exist`: create the roles (section 5.2).
3. Start the API: `kubectl -n "$NS" scale deploy/configuration-api --replicas=2` and `kubectl -n "$NS" rollout status deploy/configuration-api --timeout=5m`.
4. **Rotate the epoch** (a one-time Job made from the registry-sync CronJob with another argument; it needs only the API role):
   ```bash
   kubectl -n "$NS" create job --from=cronjob/configuration-registry-sync rotate-epoch-manual --dry-run=client -o yaml \
     | sed 's/^\( *\)- registry-sync$/\1- rotate-epoch/' | kubectl -n "$NS" create -f -
   kubectl -n "$NS" wait --for=condition=complete job/rotate-epoch-manual --timeout=3m
   kubectl -n "$NS" logs job/rotate-epoch-manual
   kubectl -n "$NS" delete job rotate-epoch-manual
   ```
   **You should see:** `Revision epoch rotated; revision number stays N. Clients will refetch their snapshot.` If `sed` changed nothing, the Job would run the sync again: check `kubectl -n "$NS" get job rotate-epoch-manual -o jsonpath='{.spec.template.spec.containers[0].args}'` shows `["--job","rotate-epoch"]` (look before you wait).
5. Start the schedules again (`"suspend":false` in the two `patch` commands of step 1) and check the service (section 5.7).

### Upgrade

1. Back up (above).
2. Run `bash deploy/scripts/configsvc.sh overlay` again and give the new version (the saved answers are the defaults), or edit the two `newTag` lines of your private overlay. Read what will change: `kubectl diff -k deploy/k8s/overlays/local-configuration`.
3. Run `bash deploy/scripts/configsvc.sh deploy`. It migrates **first** (the Job is deleted and made again), then rolls out the API, UI and schedules one pod at a time. Verify with `verify`.
4. A changed ConfigMap value does not restart the API (same name): `kubectl -n "$NS" rollout restart deploy/configuration-api`. The UI ConfigMap has a hash in its name, so the UI restarts by itself.
5. **If the migration fails:** each migration runs in its own transaction, so nothing is half done. The old pods keep running. Read `kubectl -n "$NS" logs job/configuration-migrate`, fix the cause, run `deploy` again (a database lock makes a repeat safe). If you cannot fix it fast, stay on the old version.

**One node:** everything is down if the node reboots, including PostgreSQL. Applications keep their last values and recover. `kubectl drain` can hang on one node because of the PodDisruptionBudget: scale the API and UI to 0 first, drain, work, scale back to 2 (**Not tested**).

### Rollback

- **UI:** `kubectl -n "$NS" rollout undo deploy/configuration-admin-ui`. Always safe (no database).
- **API:** `kubectl -n "$NS" rollout undo deploy/configuration-api` returns to the previous image. This is safe **only if the new tables still work for the old image**. Migrations only go forward; there is no "down". Unless the release notes say the migration is backward compatible, **fix forward** (a new version) or **restore the backup** (above, with rotate-epoch; this loses every change since the backup).
- `rollout undo` does not undo ConfigMaps, Secrets or Jobs. Change the overlay back and run `deploy`.

---

## 9. Before production (items for IT)

These are **notes only**. The scripts and this guide change none of them. They are for IT and the owner to decide.

1. **Make the database disk keep its data (reclaim policy `Delete` to `Retain`).** On k3s `local-path`, deleting the volume claim deletes the data. Check: `kubectl get pv -o custom-columns=NAME:.metadata.name,CLAIM:.spec.claimRef.name,RECLAIM:.spec.persistentVolumeReclaimPolicy`. To change only that volume, replace the whole word `PV_NAME` with the volume name: `kubectl patch pv PV_NAME -p '{"spec":{"persistentVolumeReclaimPolicy":"Retain"}}'`. The data is on one node's disk: **backups copied off the node are required** (section 8). **Not tested.**
2. **PostgreSQL exposure.** If the PostgreSQL Service is of type `LoadBalancer`, its port is open to the whole network (all roles, and the admin role too). The service uses only the in-cluster address, so the target is `ClusterIP`: `kubectl -n postgres-ns patch svc postgres -p '{"spec":{"type":"ClusterIP","loadBalancerSourceRanges":null}}'` (Example names). Before that: find who uses the outside address. `loadBalancerSourceRanges` does **not** protect the NodePort. After a change, test from a PC **outside** the cluster (`nc -vz NODE_IP 5432`). A Helm, Flux or Argo CD owner may undo a patch: change it where it is managed. All **Not tested**. Whatever you do: strong passwords, `scram-sha-256`, never use the admin login for an application.
3. **Passwords and the dev secrets.** The dev passwords and client secrets are placeholders for a PC: **never reuse them** in test or production. Rotate the dev realm secrets before production ([deploy/README.md](../../deploy/README.md), "Before production"). Production secrets come from the approved secret store, new for the production realm. If a script-generated database password must be known to a person, reset it with `database` (it changes the shared roles: section 4).
4. **Organization claims stay OFF** (`Authorization__OrganizationClaimsEnabled=false`) in test and production, until the evidence in `docs/keycloak/README.md` exists and the owner confirms.
5. Also: HSTS at the front door, TLS renewal in time (Let's Encrypt: 90 days), no test-only password-grant client (`configuration-verify`) in production, monitoring of port 9090 (not built yet), and Kubernetes Secret encryption at rest (`--secrets-encryption` on k3s).

---

## 10. What was checked, and the "Not tested" list

**Checked (on a PC, no cluster):**
- `kubectl kustomize` renders the overlays `dev`, `test` and `prod`, and the three exposure modes of the scripts.
- The script tests (`bash deploy/scripts/tests/run-tests.sh`): fake `kubectl`, `curl` and `openssl`; secrets never appear in arguments, output, the overlay or the answers file.
- The role, grant and migration queries were run on a local dev database.

**Real first deployment (single node k3s, Traefik, `local-path`):** it found the problems of section 6 (admin user, passwords, the staged apply, TLS at an external nginx, the NetworkPolicy rule, the Keycloak redirect URIs, the red GitHub run, Postman). The scripts and this text were written after it. The scripts themselves have not run on a cluster yet.

**Not tested:**
- The scripts on a real cluster (the first real run is the first real test), including `expose` modes a and b, `teardown`, and the fresh test run of section 4 (including the Secret copy in option c).
- The nginx examples of section 7, including the stream through the load balancer and Traefik.
- The iptables hint and the policy delete test (section 6, problem 1).
- Mode c as a whole: `loadBalancerSourceRanges` through ServiceLB, the firewall advice and the optional `enablelb` node label (sections 1 and 7).
- The optional Traefik `HelmChartConfig` and its effect on the change stream (section 6, problem 12).
- A second PostgreSQL namespace layout other than the one used in the practice run, and a managed PostgreSQL.
- `pg_dump`, `pg_restore`, the restore test, the real restore and the `rotate-epoch` Job built with `sed` (section 8).
- `kubectl apply -k ... -l 'selector'` on every kubectl version (it worked in the practice run; older versions are untested), and the `kubectl drain` workarounds on one node.
- Private images, a private registry, images imported by hand, a Keycloak with a private CA, and plain http Keycloak.
- Everything in section 9.
- Connection strings with `SSL Mode=Require` and PostgreSQL TLS (the default `Prefer` applies).
