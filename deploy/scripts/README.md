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

Needs `bash` 4 or newer, `curl`, `base64`, `awk`, `sed`, `grep`, and `kubectl`. `python3` (Python 3 that accepts `-I`; Python 2 is not used) makes a SCRAM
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
| `expose` | Mode `a`: Traefik Ingress with a TLS secret made from your certificate and key files. Mode `b`: Traefik Ingress, plain http, behind a load balancer that ends TLS. Mode `c`: two `LoadBalancer` Services (k3s ServiceLB) limited to the load balancer with `loadBalancerSourceRanges: ["<load balancer IP>/32"]`, and a NetworkPolicy rule for the load balancer IP/32 and the node IP/32 (a second layer); prints an nginx upstream hint and the two node ports that Kubernetes allocates. Read "Exposure notes" first: your two ports and those node ports are plain http on every node address (**Not tested**). Asks the ingress class (default `traefik`). For mode `a` the certificate is checked first, and the overlay is written only after the check passes. |
| `verify` | Health checks through port-forwards, "API answers 401 without a token", optional public check, Keycloak check, optional token test. Prints only status codes. |
| `teardown` | Deletes the namespace (type its name; the text shows the kube context). Optionally drops the database (type `drop-db:<database name>`; a database that `configuration_owner` does not own also needs the word `drop-foreign-db`) and the roles (type `drop-roles`). The roles are dropped, all three in one transaction, only if no other database uses them. |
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
with a clear message if a value is missing. Secrets are still read from the terminal (see "How secrets are handled"). Other switches (all optional):
`CS_RESET_PASSWORDS=y|n`, `CS_REPLACE_DB_SECRET=y|n`, `CS_REPLACE_SYNC_SECRET=y|n`, `CS_DROP_DB=y|n`, `CS_VERIFY_TOKEN=y|n`,
`CS_VERIFY_PUBLIC=y|n`, `CS_TOKEN_CLIENT_ID`, `CS_TOKEN_OVER_HTTP=y|n` (the token test refuses an `http://` Keycloak unless this is `y`),
`CS_MIGRATE_TIMEOUT` and `CS_ROLLOUT_TIMEOUT` (whole seconds, 1 or more, digits only; 0 is refused), `CS_FORWARD_MAX` (seconds, 1 or more, default 600), `CS_POLL_INTERVAL` (whole seconds, 1 or more), `CS_TMPBASE` (folder for the private temp folder),
`CS_SECRETS_FROM_STDIN=1` (see below). Values that come only from the environment are checked before use: `CS_INGRESS_NS` and `CS_PG_CONTAINER`
must be Kubernetes names, the timeouts and the poll interval must be digits only, with no leading zero (`300s` is accepted for the two timeouts). `CS_TTY` and `CS_SHM_DIR` are test hooks: they are honoured only with `CS_TEST_MODE=1` (`CS_TTY` also when it is a real terminal device).
There is no answer for `--yes` on a deletion: pass `--confirm <word>` for each word that may be used. Each destructive step has its own word
(the namespace name, `drop-db:<database name>`, `drop-foreign-db`, `drop-roles`, `reset`), so one `--confirm` cannot cover several actions. The namespace and the database may both be called `configuration`; that is why the database word has the prefix `drop-db:`.

The image owner has no default. The version defaults to the highest `x.y.z` tag found at `ghcr.io` with the anonymous token
flow (no login); if that fails you are asked.

## How secrets are handled

- Typed with `read -rs` (nothing shown), one line per prompt, on the **terminal**. If stdin is not a terminal, the script reads
  `/dev/tty` instead, or stops with a clear message when there is none. It takes secrets from stdin only when you set `CS_SECRETS_FROM_STDIN=1`
  (the tests do). Then give them as `< file`, with the file in a private folder (mode 600), one secret per line in the order asked. **Never** use
  `echo` or `printf` to feed a secret into a pipe: it shows in the shell history and the process list. Each secret is read as one line; the
  script does not protect against a multi-line paste, so paste one value at a time.
- Written only to files (mode 600) in a private folder (mode 700). The folder is in `/dev/shm` (memory) when that works. If there is no
  `/dev/shm`, or a file cannot be made there, it is made in `$TMPDIR` (or `/tmp`) and the script says so: that is a disk, not memory. A trap shreds and
  removes the folder on exit, Ctrl-C, `kill` (TERM) and hangup (HUP). **`kill -9` cannot be trapped**: after it the folder stays (mode 700) and you must remove it by hand
  (`rm -rf /dev/shm/configsvc.*`, or the same pattern in `$TMPDIR`). The same trap stops the `verify` port-forwards. A plain `kubectl` runs in its own process group (`setsid`, when it exists) and the whole group is stopped.
  With `sudo kubectl` the script does not use `setsid`, because `setsid` removes the terminal that `sudo` needs for its saved login. Instead the forward runs as `sudo -n` (it never asks for a password; input is `/dev/null`) in its own process group, started with job control (`set -m`) inside the same session. It also runs under `timeout` (`CS_FORWARD_MAX` seconds, default 600, 1 or more), placed inside sudo (`sudo -n timeout ... kubectl`), so a forward that is left behind ends by itself. The script first checks `sudo -n -l timeout`. If your sudo rule allows only `kubectl`, or `KUBECTL` has sudo options (for example `sudo -E kubectl`), the forward runs without `timeout`, the script prints one line saying the time limit is off, and the exit cleanup still stops it. On exit the script sends TERM to the whole group (some `sudo` versions, for example 1.9.9 on Ubuntu 22.04, ignore a TERM that comes only from the group of their parent), waits 2 seconds, then sends KILL. A `sudo` path such as `/usr/bin/sudo` counts as `sudo`.
  As a last check, if a forward port still accepts connections, the script prints a warning with the command to stop it: `sudo pkill -f '[p]ort-forward .* <port>:'` (it never runs `pkill` by itself; the pattern may also match forwards of other users, so check first with `pgrep -af '[p]ort-forward .* <port>:'`). After `kill -9` the port-forwards may also be left running. Find them with `pgrep -af 'port-forward'` and stop them with `kill <pid>` (`sudo kill <pid>` for a forward that runs as root), or wait for `CS_FORWARD_MAX`.
  With `sudo kubectl`, run `sudo -v` first: `verify` stops with a message if `sudo -n kubectl version --client` fails, because a background port-forward cannot ask for a password (a sudo rule that allows only `kubectl` is enough). **Not tested on a real sudo**: the tests use a fake `sudo` that does not `exec` (it stays as the parent, like a real one) and check that no process survives.
- Never in a command line, never echoed, no `set -x` (`set +x` is the first line of every script, so an inherited trace setting is switched off).
- Secrets go into the cluster with `kubectl create secret ... --dry-run=client -o yaml | kubectl replace -f -` (or a plain
  `create` the first time). Never `apply`, which would copy the value into an annotation.
- The token test gives the client secret to `curl` with `--data-urlencode client_secret@FILE`, and the token as `-H @FILE`. It refuses an `http://`
  Keycloak address unless you confirm (the secret would cross the network without encryption).
- Typed database passwords (the `t` choices and `secrets`) must follow the rules of a connection string: 12 to 128 characters, none of `; = ' "` backslash or space. Anything else is refused with a message.

## Setting passwords (design choice)

The preferred way: the script computes a **SCRAM-SHA-256 verifier** (PBKDF2, 4096 rounds) with `python3`, reading the password
from stdin, and sends `ALTER ROLE "r" PASSWORD 'SCRAM-SHA-256$...'` on the stdin of `psql` inside the postgres pod. The server never sees
the clear password. The verifier is **not** the password, but if it were written to a log it could be cracked offline. That is why the session first turns logging off
(`SET log_statement = 'none'`, `log_min_error_statement = 'panic'`, `log_min_duration_statement = -1`, and `pg_stat_statements.track_utility = off` when that module is loaded). (`openssl kdf` would put the password on a
command line, so it is not used.)

Fallback without python: the clear password is sent on stdin as a psql variable (`\set pw '...'` then `ALTER ROLE "r" PASSWORD :'pw'`),
after the same logging-off lines and `\set VERBOSITY terse`. Those `SET` lines need a superuser admin: if one fails, `psql` stops (`ON_ERROR_STOP`) before the password line is read.
**Remaining exposure of the fallback:** the clear password is visible in `pg_stat_activity` while the statement runs, and an auditing extension such as `pgaudit` may record it
despite the `SET` lines. Install `python3` to avoid this. The tests check that the logging-off lines come first, also for an admin that is not a superuser.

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
- `r`: reset. It **always** needs the typed word `reset` (`--confirm reset` when non-interactive), whether or not a query finds other databases that use the roles, and even if that query fails. It names the other databases when it finds some.

Choose with `CS_EXISTING_PW_MODE=c|t|r`. After a Secret is replaced, the script offers `kubectl rollout restart deployment/configuration-api`
(default yes if the deployment exists; `CS_RESTART_AFTER_SECRET=y|n`). The CronJobs read the Secret when each run starts, so they pick it up on their next run.

For expose mode `a` the certificate is checked first, with `openssl` and without printing the key: both hosts are covered by the subject alternative names
(wildcards count; the subject CN alone is not enough), the certificate is not expired (a warning under 14 days), and the public key hashes of certificate and key match. A key with a passphrase
is refused (no prompt). Any failure stops before the overlay is written and before the Secret is made.

`teardown` has no default database name: you type it (then you confirm with `drop-db:<name>`; it is checked on every path, also with `--yes`), and if it differs from the saved answer you must confirm the difference.
Before `DROP DATABASE` it reads the database owner: if it is not `configuration_owner`, it needs the extra word `drop-foreign-db`. The roles need their own word `drop-roles`.

## What the database step creates, and what the migrations do

Created by `database` (before migrating): the three roles, the database, `REVOKE ... FROM PUBLIC`, `GRANT CONNECT` to the two runtime roles,
and `CREATE EXTENSION citext` (done as the admin, so the owner needs no superuser right). The migrations (run by the migrate Job as
`configuration_owner`) create the schema `config`, the tables, and the table grants (002, 003, 004) for roles that already exist.

## Dry run

`--dry-run` prints every state-changing command as `[dry-run] ...` (secrets, if any, as `***`) and changes nothing: no cluster change, no
overlay file, no answers file, no password prompt. **Read-only discovery still runs**: `kubectl get`, `SELECT` queries in the postgres pod,
the GHCR tag lookup. Typed-name confirmations are not asked (they are printed). The `database` step says which password branch a real run would take.
On a clean namespace the `overlay` step prints the file it would write, and `deploy` warns that a real run needs it (`--dry-run all` ends with exit code 0).

## Exposure notes

- **Mode `c` is Not tested, and its two ports are plain http on every address of the node.** ServiceLB opens them on the node, not only for the load balancer.
  **Each LoadBalancer Service also gets a NodePort (range 30000-32767) on every node address.** `loadBalancerSourceRanges` does not protect it, and its traffic is
  rewritten to the node IP, which the NetworkPolicy rule allows. `expose` prints the two allocated node ports.
  Protect them in layers: (1) the Services carry `loadBalancerSourceRanges: ["<load balancer IP>/32"]`; (2) put a **firewall** in front of the node that blocks your two ports
  **and** the two allocated node ports (or the whole range 30000-32767) from everyone but the load balancer; (3) the API has a NetworkPolicy rule (below). **The UI has no NetworkPolicy**, so for the UI layers 1 and 2 are all there is.
  Optional: label the nodes that should open the ports with `kubectl label node NODE_NAME svccontroller.k3s.cattle.io/enablelb=true` (replace the whole word NODE_NAME); once any node has this label, ServiceLB
  runs only on labelled nodes.
  Option to try, **Not tested**: `allocateLoadBalancerNodePorts: false` on the two Services. It may break the ports, because k3s ServiceLB may forward through the NodePort. The scripts do not set it.
- Mode `c` and the NetworkPolicy rule: kube-router rejects traffic from outside the cluster unless a rule names its source. On the first real run the API refused
  the load balancer until this rule existed, so the generated rule (the load balancer IP/32 and the node IP/32 on port 8080) stays. It is a second layer (defense in depth)
  next to `loadBalancerSourceRanges`, not a replacement for the firewall.
- Modes `a` and `b` and Traefik v3: recent k3s versions ship Traefik v3, whose entrypoint read timeout defaults to 60 seconds. That may cut the change stream every minute.
  Applications poll, so nothing breaks. An optional `HelmChartConfig` that sets a large finite timeout (3600s) is in the guide (`docs/manual/deploy-kubernetes.md`, section 6, problem 12). **Not tested**; the scripts never apply it.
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
- A second database on the same PostgreSQL server shares the three roles. The `database` step then offers to copy the passwords (default), type them, or reset them (typed word `reset`; a reset breaks the first install until its Secret is updated). Read "Fresh test run" (section 4 of that guide) first.
- The Keycloak check pod uses the image `curlimages/curl:8.11.1` by tag only. A digest was not pinned because it cannot be checked offline.
- TLS to PostgreSQL (`SSL Mode`) is not set; Npgsql's default (`Prefer`) applies.
