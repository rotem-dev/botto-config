# deploy/scripts: guided deployment to Kubernetes (k3s)

`configsvc.sh` walks through a deployment of the Configuration Service step by step. It replaces the copy-and-paste
steps of the manual path in `docs/manual/deploy-kubernetes.md` (that guide also has the Keycloak settings, a "Fresh test run" with a second namespace and database, troubleshooting and the nginx example). It asks questions, runs `kubectl`, and never prints a password.

**Not tested on a real cluster.** It was tested only with fake `kubectl`, `curl` and `openssl` programs (see "Tests"). The
first real run is the first real test. Use `--dry-run` first.

## Run it on the node

```bash
cd ConfigurationService            # the repository, on the node or on any host that has kubectl
bash deploy/scripts/configsvc.sh --dry-run all     # look first: prints what would change, changes nothing
bash deploy/scripts/configsvc.sh all               # then do it, with a question before each step
```

Needs `bash` 4 or newer, `curl`, `base64`, `awk`, `sed`, `grep`, and `kubectl`. `python3` is used to make a SCRAM
hash of each database password (see "Setting passwords"); without it the script falls back to a second method.

**kubectl.** If plain `kubectl` cannot reach the cluster, the script proposes `sudo kubectl` (the k3s default). Choose with
`KUBECTL="sudo kubectl"` or `--kubectl "sudo kubectl"`. The choice is saved in the answers file.

## The steps, in order

| Subcommand | What it does |
|---|---|
| `preflight` | Checks the tools. Shows the context, nodes, k3s version, Traefik and storage class. You type `yes` to confirm the cluster. Finds PostgreSQL (StatefulSets with `postgres` in the name; the pod's `POSTGRES_USER`, read by name only) and asks you to confirm namespace, pod, service, port and admin user. |
| `namespace` | Creates the namespace (default `configuration`) with the labels `pod-security.kubernetes.io/warn=restricted` and `audit=restricted` (warn and audit only, like the manual path; `enforce` is not set because it was not tried on a real cluster). |
| `database` | Creates the roles `configuration_owner`, `configuration_api`, `configuration_retention`, the database (owner `configuration_owner`), closes it to PUBLIC, grants CONNECT, creates `citext`. Sets the passwords: `g` random (kept only in the Secret) or `t` typed (hidden, twice). Checks `has_password` (prints `t` or `f` only) and tests a real login per role through `<service>.<namespace>.svc.cluster.local`. Stores `configuration-db`. Run again later: it tests the logins with the Secret's passwords and offers a reset (default no). If the roles already have passwords but this namespace has no Secret (a second database on the same server), see "Shared roles" below. |
| `secrets` | Creates or replaces `configuration-db` (three connection strings) and `configuration-keycloak-sync` (the registry-sync client secret, hidden). |
| `overlay` | Asks for Keycloak, images, hosts and the exposure mode. Writes the private overlay `deploy/k8s/overlays/local-<namespace>/`, renders it and shows kinds, names, images and hosts. Offers a Keycloak check from inside the cluster. Prints the Keycloak client settings. |
| `deploy` | Shows the summary and asks. Deletes the old migrate Job, applies part 1 (`-l 'app.kubernetes.io/component notin (api,ui,cron)'`), waits for the migrate Job and shows its logs, applies the rest, waits for the rollouts, starts the first registry sync and shows its logs. |
| `expose` | Mode `a`: Traefik Ingress with a TLS secret made from your certificate and key files. Mode `b`: Traefik Ingress, plain http, behind a load balancer that ends TLS. Mode `c`: two `LoadBalancer` Services (k3s ServiceLB) and a NetworkPolicy rule for the load balancer IP/32 and the node IP/32; prints an nginx upstream hint. Asks the ingress class (default `traefik`). |
| `verify` | Health checks through port-forwards, "API answers 401 without a token", optional public check, Keycloak check, optional token test. Prints only status codes. |
| `teardown` | Deletes the namespace (type its name). Optionally drops the database and the roles (type the database name for each step). The roles are dropped only if no other database uses them. |
| `all` | Runs `preflight` to `verify` in order and asks before each step. |

Every subcommand has `--help`: `bash deploy/scripts/configsvc.sh database --help`.

Options: `--dry-run`, `--yes`, `-n NAMESPACE`, `--answers FILE`, `--kubectl "CMD"`, `--confirm NAME` (repeatable).

## Answers file, and repeat runs

After each step the non-secret answers are saved to `deploy/scripts/.answers.<namespace>.env` (git-ignored).
Format: one `KEY=VALUE` per line, no quotes, `#` comments. Next run, the saved values are the defaults.
An environment variable with the same name wins over the file. The keys: `KUBECTL`, `CS_NAMESPACE`, `CS_PG_NS`,
`CS_PG_POD`, `CS_PG_CONTAINER`, `CS_PG_SVC`, `CS_PG_PORT`, `CS_PG_ADMIN`, `CS_DB_NAME`, `CS_DB_PW_MODE`, `CS_KC_URL`,
`CS_KC_REALM`, `CS_UI_CLIENT_ID`, `CS_API_AUDIENCE`, `CS_SYNC_CLIENT_ID`, `CS_IMAGE_OWNER`, `CS_IMAGE_VERSION`,
`CS_ENV_NAME`, `CS_ENV_KIND`, `CS_API_REPLICAS`, `CS_UI_HOST`, `CS_API_HOST`, `CS_EXPOSE_MODE`, `CS_INGRESS_CLASS`,
`CS_INGRESS_NS`, `CS_TLS_SECRET`, `CS_TLS_CERT`, `CS_TLS_KEY` (file paths only), `CS_LB_IP`, `CS_NODE_IP`, `CS_UI_PORT`, `CS_API_PORT`.
**No secret is ever saved.**

`--yes` means "do not ask for non-secret values": the script uses the environment, the answers file or the defaults, and stops
with a clear message if a value is missing. Secrets are still read from the terminal (or from stdin). Other switches (all optional):
`CS_RESET_PASSWORDS=y|n`, `CS_REPLACE_DB_SECRET=y|n`, `CS_REPLACE_SYNC_SECRET=y|n`, `CS_DROP_DB=y|n`, `CS_VERIFY_TOKEN=y|n`,
`CS_VERIFY_PUBLIC=y|n`, `CS_TOKEN_CLIENT_ID`, `CS_MIGRATE_TIMEOUT` (seconds), `CS_ROLLOUT_TIMEOUT`, `CS_TMPBASE` (folder for the private temp folder).
There is no answer for `--yes` on a deletion: pass `--confirm <name>` for each name that may be deleted.

The image owner has no default. The version defaults to the highest `x.y.z` tag found at `ghcr.io` with the anonymous token
flow (no login); if that fails you are asked.

## How secrets are handled

- Typed with `read -rs` (nothing shown), one line per prompt. A multi-line paste cannot spill into the next prompt.
- Written only to files (mode 600) in a private folder (mode 700) in `/dev/shm`, or in `$TMPDIR` when there is no `/dev/shm`
  (a warning says so). A trap shreds and removes the folder on exit, Ctrl-C and `kill`.
- Never in a command line, never echoed, no `set -x`.
- Secrets go into the cluster with `kubectl create secret ... --dry-run=client -o yaml | kubectl replace -f -` (or a plain
  `create` the first time). Never `apply`, which would copy the value into an annotation.
- The token test gives the client secret to `curl` with `--data-urlencode client_secret@FILE`, and the token as `-H @FILE`.

## Setting passwords (design choice)

The preferred way: the script computes a **SCRAM-SHA-256 verifier** (PBKDF2, 4096 rounds) with `python3`, reading the password
from stdin, and sends `ALTER ROLE "r" PASSWORD 'SCRAM-SHA-256$...'` on the stdin of `psql` inside the postgres pod. The server never sees
the clear password, so no log (`log_statement`, `pg_stat_statements`) can hold it. (`openssl kdf` would put the password on a
command line, so it is not used.)

Fallback without python: the clear password is sent on stdin as a psql variable (`\set pw '...'` then `ALTER ROLE "r" PASSWORD :'pw'`),
after `SET log_statement = 'none'`, `log_min_error_statement = 'panic'`, `log_min_duration_statement = -1` and `\set VERBOSITY terse` for that session.
Those `SET` lines need a superuser admin. Some risk remains (extensions that record statements). Install python3 to avoid it.

Login tests run `psql` inside the postgres pod against `<service>.<namespace>.svc.cluster.local`. The password goes in on stdin
(`IFS= read -r PGPASSWORD; export PGPASSWORD`), so it is not in any argument list. The admin password (if the pod has
`POSTGRES_PASSWORD`) is used from inside the pod and never leaves it.

## Shared roles: a second database on the same server

The three roles exist once per PostgreSQL server and have one password. If they already have passwords and this namespace has no
Secret `configuration-db`, the `database` step does **not** reset by default. It offers:

- `c` (default): copy the passwords from another namespace's `configuration-db` Secret. It lists the namespaces that have one (names only), asks which
  to use (`CS_COPY_FROM_NS`), keeps only the password parts in the private folder, writes the new Secret with the new `Database=` name, and tests the three logins.
  Nothing is printed.
- `t`: type the existing passwords (hidden).
- `r`: reset. It names the other databases that use the roles (found with a query) and needs the typed word `reset` (`--confirm reset` when non-interactive).

Choose with `CS_EXISTING_PW_MODE=c|t|r`. After a Secret is replaced, the script offers `kubectl rollout restart deployment/configuration-api`
(default yes if the deployment exists; `CS_RESTART_AFTER_SECRET=y|n`). The CronJobs read the Secret when each run starts, so they pick it up on their next run.

For expose mode `a` the certificate is checked first, with `openssl` and without printing the key: both hosts are covered by the subject alternative names
(wildcards count), the certificate is not expired (a warning under 14 days), and the public key hashes of certificate and key match. Any failure stops before the Secret is made.

`teardown` has no default database name: you type it, and if it differs from the saved answer you must confirm the difference.

## What the database step creates, and what the migrations do

Created by `database` (before migrating): the three roles, the database, `REVOKE ... FROM PUBLIC`, `GRANT CONNECT` to the two runtime roles,
and `CREATE EXTENSION citext` (done as the admin, so the owner needs no superuser right). The migrations (run by the migrate Job as
`configuration_owner`) create the schema `config`, the tables, and the table grants (002, 003, 004) for roles that already exist.

## Dry run

`--dry-run` prints every state-changing command as `[dry-run] ...` (secrets, if any, as `***`) and changes nothing: no cluster change, no
overlay file, no answers file, no password prompt. **Read-only discovery still runs**: `kubectl get`, `SELECT` queries in the postgres pod,
the GHCR tag lookup. Typed-name confirmations are not asked (they are printed).

## Exposure notes

- Mode `c` and a NetworkPolicy: kube-router rejects traffic from outside the cluster unless a rule names its source. That is why the
  generated rule allows the load balancer IP and the node IP on port 8080. The UI has no policy.
- Keycloak: the UI client needs `Valid redirect URIs https://<ui-host>/*`, post logout `https://<ui-host>/*`, Web origins `https://<ui-host>`
  (printed with your host). Without them sign-in fails with `Invalid parameter: redirect_uri`.

## Tests

```bash
bash deploy/scripts/tests/run-tests.sh
```

No cluster, network or Docker needed. Fake `kubectl`, `curl` and `openssl` (in `tests/stubs`) keep a small fake cluster and log every
argument and every stdin. Every secret in the tests starts with `SENTINEL`. After each run the tests search the argument log, stdout, stderr,
the overlay, the answers file and the temp folders: a sentinel may appear **only** in the "expected" records (stdin of psql, kubectl replace and the
login test; files read by `create secret --from-file` and `curl @file`; the fake cluster state). They also check that no temp folder is left,
also after a failure and after `kill`. `kubectl kustomize` is run for real (Docker Desktop's kubectl, or any `kubectl` on PATH) for the three
exposure modes; the test is skipped with a message if there is none. Runs with Git Bash on Windows (no `/dev/shm`: the fallback folder is used) and on Linux.
`shellcheck` was not available when this was written: the scripts were reviewed by hand instead.
`CS_TEST_KEEP=1` keeps the test folder; `CS_TEST_VERBOSE=1` shows output of failed checks.

## Limits

- PostgreSQL must run in the same cluster, as a pod you can `exec` into with `psql` (the image's admin user, local socket or `POSTGRES_PASSWORD`).
  Managed or outside PostgreSQL: create the roles by hand (`deploy/db/create-roles.sql`) and use `secrets`.
- One kubectl context at a time; there is no rollback command. Backup, restore, upgrade and rollback are in `docs/manual/deploy-kubernetes.md`, section 8.
- A second database on the same PostgreSQL server shares the three roles, and the `database` step then wants to reset their passwords, which breaks the first install. Read "Fresh test run" (section 4 of that guide) first.
- TLS to PostgreSQL (`SSL Mode`) is not set; Npgsql's default (`Prefer`) applies.
