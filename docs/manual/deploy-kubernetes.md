# Configuration Service: deploy to the on-premise TEST cluster (Kubernetes)

For: the owner, or whoever runs the test server.

Other manuals: [start page](README.md) | [service manual](service-manual.md) | [Keycloak guide](keycloak-guide.md) |
[admin UI manual](admin-ui-manual.md) | [client manual](client-manual.md) | [deploy/README.md](../../deploy/README.md)

This guide takes you from nothing to a working Configuration Service on your **test** Kubernetes cluster. Do one step at a time. Each step
says **where** to run it, **what to run**, **what you should see**, and **what to do if you do not**. Do not skip ahead: later steps
need the results of earlier steps.

**Status labels.** Facts marked **From the owner's cluster output** were pasted by the owner from `kubectl` on the real test cluster (section 3 shows
the commands that confirm each one). Everything else is **Not tested** on a real cluster. The manifests were
rendered with `sudo kubectl kustomize` (see section 19), and the database queries were run against the local dev database. The rest is
written from the repository and from the documentation of Kubernetes, k3s, Traefik and PostgreSQL. Expect to meet small differences, and
read the "If not" line of the step when you do.

## Contents

0. [How to read this guide](#0-how-to-read-this-guide)
1. [Before you start: tools and the right cluster](#1-before-you-start-tools-and-the-right-cluster)
2. [Collect the facts](#2-collect-the-facts)
3. [Confirm the cluster facts (k3s, Traefik, storage, network rules)](#3-confirm-the-cluster-facts-k3s-traefik-storage-network-rules)
4. [How the images reach the cluster](#4-how-the-images-reach-the-cluster)
5. [Create the namespace](#5-create-the-namespace)
6. [Keycloak side (do this early)](#6-keycloak-side-do-this-early)
7. [PostgreSQL: database, roles, extension](#7-postgresql-database-roles-extension)
8. [Kubernetes Secrets](#8-kubernetes-secrets)
9. [Choose how people reach the service (Ingress, Traefik, TLS, DNS)](#9-choose-how-people-reach-the-service-ingress-traefik-tls-dns)
10. [Fill in the test overlay and render it](#10-fill-in-the-test-overlay-and-render-it)
11. [Deploy: migrate first, then the API and the UI](#11-deploy-migrate-first-then-the-api-and-the-ui)
12. [Verify everything](#12-verify-everything)
13. [What is inside the manifests: probes, resources, network rules](#13-what-is-inside-the-manifests-probes-resources-network-rules)
14. [Backup, storage and restore](#14-backup-storage-and-restore)
15. [Upgrade and rollback](#15-upgrade-and-rollback)
16. [Security notes](#16-security-notes)
17. [Production later: what changes](#17-production-later-what-changes)
18. [Problems and fixes](#18-problems-and-fixes)
19. [What was checked, and the "Not tested" list](#19-what-was-checked-and-the-not-tested-list)
20. [Open questions for the owner](#20-open-questions-for-the-owner)

---

## 0. How to read this guide

**Words.**
- **Cluster**: the group of servers that runs Kubernetes. **Node**: one server of it. **Pod**: one running copy of a container.
- **Namespace**: a folder inside the cluster. The service gets its own: `configuration-test` (agreed by the owner). The existing PostgreSQL lives in a different one: `databases`.
- **Secret**: Kubernetes' place for passwords. **ConfigMap**: its place for normal (non-secret) settings.
- **Job**: runs once and ends. **CronJob**: a Job on a schedule. **Deployment**: keeps pods running.
- **Ingress**: the front door. It takes web traffic from your network and sends it to the right service. On k3s the front door is **Traefik**.
- **kubectl**: the command-line tool for Kubernetes.

**Where to run, and `sudo`.** This guide is written for **one place**: the test node itself, over SSH (**From the owner's cluster output**: the owner runs
`kubectl` with `sudo` on the node, which is a k3s server). So **every `kubectl` command in this guide starts with `sudo`**. Nothing else is needed. Almost all commands run here.
Run them from the **repository folder** (a copy of this repository on the node) unless the step says otherwise.

Things that go wrong with `sudo` (read once):
- **Pipes.** `sudo` applies only to the command right after it. Put `sudo` before **each** `kubectl` in a pipe: `sudo kubectl ... | sudo kubectl apply -f -`. This guide already does.
  Run `sudo -v` first, so that two `sudo` commands in one pipe do not both ask for the password at the same time.
- **Redirects.** `> file` and `< file` are done by **your** shell, not by root. That is fine for reading and writing files in your own folders (the commands do this). Do not redirect into a folder that only root may write.
- **Files you made.** `sudo kubectl` runs as root, and root can read your files (the secret files in step 8, the TLS files in steps 9.1 to 9.4, the `/dev/shm` folder in option (b) of section 4). You do not need to change owners.
- **Terminal commands.** `sudo kubectl exec -it ...` works (it has a terminal). If `sudo` asks for your password in the middle of a command that reads a file from `<`, run `sudo -v` first: it asks once and remembers it for a few minutes.
- **A short alias** is fine for typing, for example `alias k='sudo kubectl'`. The guide does not use it, so that every command can be copied as it is.
- **Does `sudo kubectl` find the cluster?** On a k3s server the `kubectl` command is part of k3s and reads `/etc/rancher/k3s/k3s.yaml`, which only root may read. That is why `sudo` is needed.
  If `sudo kubectl get nodes` says `localhost:8080 was refused`, your `kubectl` is a separate program: use `sudo KUBECONFIG=/etc/rancher/k3s/k3s.yaml kubectl ...` (**Not tested**).

**The other way: `kubectl` on your own PC, without `sudo`.** Copy `/etc/rancher/k3s/k3s.yaml` from the node to your PC. Do not `sudo cat` it and paste it. On the node make a private copy that you own, send it, and destroy it:

```bash
sudo install -m 600 -o "$USER" /etc/rancher/k3s/k3s.yaml /dev/shm/k3s.yaml   # in memory, so it never reaches the disk
# on your PC: scp <USER>@172.18.158.21:/dev/shm/k3s.yaml <path in your user profile>
shred -u /dev/shm/k3s.yaml  # on the node, after the copy arrived
```
If not: if `/dev/shm` does not exist on the node, use `~/k3s.yaml` in all three lines instead.
On Windows, keep the file in your user profile only, never in a synced folder (OneDrive), and never commit it. In the copy replace `https://127.0.0.1:6443` with `https://172.18.158.21:6443` (the node's address, **from the owner's cluster output**). Then set the path of the copy: in bash `export KUBECONFIG=<path of the copy>`, in PowerShell `$env:KUBECONFIG = '<path of the copy>'` (this lasts for that window only). Then use plain `kubectl` (leave `sudo` out of every command).
**That file is full cluster-admin access: keep it private, never commit it, and never copy it into a chat or a ticket.**
It holds a cluster-admin client certificate, and such a certificate cannot simply be revoked. For day-to-day work, a later step should be a namespace-limited identity (a ServiceAccount with a Role only in `configuration-test`). (**Not tested.** The k3s API certificate lists the node's IP, so TLS should match; if `kubectl` complains
about the certificate name, tell the cluster admin.) Commands that read files in this repository need the repository on that PC.

**PowerShell** is used only for the two check scripts in section 12 (`verify-tokens.ps1` and the sample). They run on your Windows PC.

**Placeholders.** Words in angle brackets are for you to replace. Do not type the brackets.

| Placeholder | Meaning |
|---|---|
| `<DOMAIN>` | your real domain. **Not given yet** (decided: two names). Replace it when the names arrive |
| `config-ui.<DOMAIN>` | the name people type for the admin UI (decided; the real domain comes later) |
| `config-api.<DOMAIN>` | the name applications use for the API (decided; the real domain comes later) |
| `<TLS_SECRET_NAME>` | the name of the Kubernetes Secret that holds the certificate, for example `configuration-tls` (step 9.2) |
| `<KEYCLOAK_HOST>` | the host name of Keycloak only, **without** `https://` and without a path, for example `keycloak.test.local` |
| `<KEYCLOAK_BASE>` | `https://<KEYCLOAK_HOST>`, plus the path prefix `/auth` if your Keycloak has one (without `/realms/...`), for example `https://keycloak.test.local` |
| `<REALM>` | the realm name for test |
| `<GITHUB_OWNER>` | the GitHub user or organization (lower case) whose `ghcr.io/<GITHUB_OWNER>/...` namespace holds the images. **Not hard-coded anywhere**: you set it (section 4) |
| `<VERSION>` | the image version, for example `0.3.0` (the release tag `v0.3.0` without the `v`) |

The PostgreSQL namespace is **`databases`** and the database address is `postgres.databases.svc.cluster.local:5432` (**From the owner's cluster output**; step 3.5 confirms it).

**Rules that keep you safe.**
- Never type a password or secret on a command line. This guide uses prompts that do not show what you type.
- Never put a secret in a file inside the repository, and never commit one.
- Keep the namespace name `configuration-test` unless you have a reason. If you change it, change it in the overlay too (section 10).

---

## 1. Before you start: tools and the right cluster

### Step 1.1. Check your tools

**Where:** the node (or your PC).

```bash
sudo kubectl version --client
openssl version
git --version
```

**You should see:** a `Client Version`, an OpenSSL version (1.1.1 or newer), and a git version. The built-in kustomize (a tool that
builds the final files from the base and the overlay) comes with `kubectl` 1.14 and newer. **From the owner's cluster output:** client and server are `v1.37.2+k3s1`, with kustomize `v5.8.1` inside `kubectl`.

**If not:** install the missing tool with your normal software process, then try again. The commands in this guide were checked with
`kubectl` 1.36 (kustomize 5.8.1). Older versions down to about 1.27 should work (**Not tested**).

### Step 1.2. Make sure you are on the TEST cluster

This step protects production. A wrong target is how people change the wrong cluster.

**Where:** the node.

```bash
hostname
sudo kubectl get nodes -o wide
sudo kubectl cluster-info
```

**You should see:** the host name `blik-kubernetes-node` (**From the owner's cluster output**), one node of the same name `Ready`, and a `cluster-info` that points to this server.

**If not:** if you are on another machine, stop and fix this first. If you use `kubectl` on your PC with a copied `k3s.yaml` (section 0), run `kubectl config current-context` and `kubectl cluster-info` (plain `kubectl`, no `sudo`, on the PC): the address must be `https://172.18.158.21:6443`.
If the current context says `docker-desktop`, you are talking to Docker Desktop on your PC, **not** your test server.

To be extra safe, name the namespace with `-n` in every command (this guide does that), and look at the node name before each big step (steps 11 and 14).

---

## 2. Collect the facts

Write these down (a text note on your PC is fine, **not** secrets). You need them in later steps.

| Fact | Where to find it | Example |
|---|---|---|
| PostgreSQL namespace and address | **From the owner's cluster output:** namespace `databases`, address `postgres.databases.svc.cluster.local:5432`. Step 3.5 confirms it | `databases` |
| PostgreSQL version | step 7.1 (must be **15 or newer**) | 16.x |
| The node address | **From the owner's cluster output:** `172.18.158.21`. Step 3.1 confirms it | `172.18.158.21` |
| `<KEYCLOAK_HOST>` and `<REALM>` | your Keycloak administrator. The realm for this service is proposed as `configuration-test` (not confirmed) | `keycloak.test.local` (host only), `configuration-test` |
| `<KEYCLOAK_BASE>` | `https://<KEYCLOAK_HOST>`, and `/auth` after it if your Keycloak has that prefix | `https://keycloak.test.local` |
| The Keycloak issuer | `<KEYCLOAK_BASE>/realms/<REALM>` | `https://keycloak.test.local/realms/configuration-test` |
| `config-ui.<DOMAIN>`, `config-api.<DOMAIN>` | **decided by the owner:** two names, both to `172.18.158.21`. The real domain comes later (section 9) | |
| `<GITHUB_OWNER>` | the GitHub account or organization that published the images (section 4) | your account or your company's organization, lower case |
| `<VERSION>` | the release you want (section 4) | `0.3.0` |

Test the issuer from your PC browser: open `<KEYCLOAK_BASE>/realms/<REALM>/.well-known/openid-configuration`. You should see
JSON with an `issuer` field. **The `issuer` text in that JSON is the exact value you must use** for `Authentication__Authority`. If it
differs from what you expected (for example it has `/auth`, or a different host name), use the one in the JSON.

---

## 3. Confirm the cluster facts (k3s, Traefik, storage, network rules)

The owner pasted the facts below from `kubectl`. Each step here has a command that shows them again. Run them: the answer on your screen is the truth, and if it differs, use
what you see and tell the person who maintains this guide.

| Fact (**From the owner's cluster output**) | Confirmed in |
|---|---|
| k3s, client and server `v1.37.2+k3s1`, kustomize 5.8.1 in `kubectl` | 3.1 |
| One node `blik-kubernetes-node`, role control-plane, Ubuntu 26.04 LTS, amd64, containerd `2.3.7-k3s1`, internal IP `172.18.158.21` | 3.1 |
| Ingress class `traefik` (default), running in `kube-system` | 3.2 |
| The `postgres` Service is a LoadBalancer on the same node IP: k3s's built-in ServiceLB (svclb), not MetalLB | 3.2 and 3.5 |
| Storage class `local-path` (default, reclaim policy Delete, WaitForFirstConsumer) | 3.4 |
| Namespaces `databases` (postgres-0, Services `postgres` and `postgres-headless`), `infra`, `default`, `kube-system`, `azure-arc`, `azure-arc-release`, `arc-workload-identity` | 3.5 |
| Azure Arc is installed | 3.6 |

### Step 3.1. The cluster and the node

**Where:** the node.

```bash
sudo kubectl get nodes -o wide
sudo kubectl version
```

**You should see:** one node `blik-kubernetes-node`, `Ready`, ROLES `control-plane` (and maybe `master`), `VERSION` `v1.37.2+k3s1`, `INTERNAL-IP` `172.18.158.21`, OS `Ubuntu 26.04 LTS`,
`CONTAINER-RUNTIME` `containerd://2.3.7-k3s1`. `Client Version` and `Server Version` are both `v1.37.2+k3s1`.

**One node means no real high availability** (see section 15, "One node"). Several of the notes below depend on this.

**If not:** with more than one node, option (c) in section 4 must be done on every node, and the storage note in 3.4 changes (the data sits on one particular node). If the version has no `k3s`, the cluster is another kind and
several commands (the NetworkPolicy check, the image import) differ.

### Step 3.2. Traefik, the Services and the node address

```bash
sudo kubectl -n kube-system get pods,svc | grep -i -E 'traefik|svclb'
sudo kubectl get ingressclass
sudo kubectl get svc -A | grep LoadBalancer
```

**You should see:** a `traefik` pod `Running` in `kube-system`, a Service `traefik` of type `LoadBalancer` with `EXTERNAL-IP` `172.18.158.21` and ports `80` and `443`, `svclb-...` pods for it (these are k3s's built-in
load balancer, ServiceLB), an ingress class `traefik` marked default, and the `postgres` Service in `databases` also `LoadBalancer` with the **same** address `172.18.158.21` (port `5432`).
**`config-ui.<DOMAIN>` and `config-api.<DOMAIN>` must resolve to `172.18.158.21`** (section 9).

**If not:** if Traefik is missing (k3s `--disable traefik`), another ingress controller is used: take its class name for section 10 and its namespace for the network rule patch. If there is no ingress controller at all, read section 9, option D.
If you see `MetalLB` pods instead of `svclb`, the load balancer is MetalLB and the notes in section 16 change a little.

### Step 3.3. Does the cluster enforce NetworkPolicy?

A **NetworkPolicy** is a rule about which pods may talk to which pods. If the cluster does not enforce them, the rules in the manifests
do nothing (no harm, but no protection either). k3s enforces them with its built-in controller (kube-router), unless it was started
with `--disable-network-policy`.

**Where:** the node.

```bash
sudo cat /etc/rancher/k3s/config.yaml 2>/dev/null
ls /etc/rancher/k3s/config.yaml.d 2>/dev/null
sudo systemctl cat k3s | grep -i -E 'disable-network-policy|flannel|cni'
```

**You should see:** nothing about `disable-network-policy`. (**Not tested**: the exact output differs between installs. If k3s was started with another CNI, such as Calico or Cilium, that CNI enforces the rules.)

**A real test (optional, 3 minutes):**

```bash
sudo kubectl create namespace np-test
sudo kubectl -n np-test run web --image=nginx:stable-alpine --port=80
sudo kubectl -n np-test expose pod web --port=80
sudo kubectl -n np-test wait --for=condition=Ready pod/web --timeout=120s
sudo kubectl -n np-test run probe --rm -i --restart=Never --image=busybox:stable -- wget -q -O- -T 3 http://web | head -3
```
You should see the nginx welcome page text. Now block everything and try again:

```bash
sudo kubectl -n np-test apply -f - <<'EOF'
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata: {name: deny-all}
spec: {podSelector: {}, policyTypes: [Ingress]}
EOF
sudo kubectl -n np-test run probe2 --rm -i --restart=Never --image=busybox:stable -- wget -q -O- -T 3 http://web
```
**You should see:** `wget: download timed out`. That proves rules are enforced. If you still see the nginx page, rules are **not**
enforced on this cluster. Clean up in both cases: `sudo kubectl delete namespace np-test`.

**If not:** if the config shows `disable-network-policy`, or the second `wget` still shows the page, the rules are not enforced. The manifests still work, but the
protection is missing: tell the cluster admin before real use. If `Forbidden` appears on `create namespace`, your account may not create namespaces: skip this test. If the nginx pod never
becomes ready, the cluster cannot pull the image: use any small web image and any image with `wget` that you already have.

**Is the rule for Traefik right on k3s?** Yes. On k3s, Traefik runs in the namespace `kube-system`, and the test overlay already changes the API's policy from `ingress-nginx` to `kube-system`
(section 13). **Not tested** on the real cluster; step 12.3 proves it.

### Step 3.4. Storage: where the PostgreSQL data lives

PostgreSQL stores its data on a volume. On this cluster the storage class is `local-path` (**From the owner's cluster output**), which means **a folder on the node's own disk**
(by default `/var/lib/rancher/k3s/storage`). Its reclaim policy is `Delete`: **if the volume claim is deleted, the data is deleted with it.**

```bash
sudo kubectl get storageclass
sudo kubectl -n databases get pvc
sudo kubectl get pv
sudo kubectl get pv -o custom-columns=NAME:.metadata.name,CLAIM:.spec.claimRef.name,RECLAIM:.spec.persistentVolumeReclaimPolicy,PATH:.spec.hostPath.path
```

**You should see:** `local-path (default)` with `RECLAIMPOLICY Delete` and `VOLUMEBINDINGMODE WaitForFirstConsumer`; a claim for the PostgreSQL pod (for example `data-postgres-0`, the name may differ) in `Bound`; and a volume with
`Delete` and a path under `/var/lib/rancher/k3s/storage/`. Write down the volume name.

What this means for you:
- The data is only on this one node's disk. If the disk dies, the data is gone. **Backups (section 14) are therefore not optional**, and the dumps must be stored **off the node**.
- On newer local-path provisioners the folder may be in `.spec.local.path` instead of `.spec.hostPath.path`: if the `PATH` column is empty, use `sudo kubectl get pv <PV_NAME> -o yaml | grep -i path`.
- Deleting the claim, or the PostgreSQL StatefulSet's claim, deletes the data. A safer setting is to switch **that volume** to `Retain`, so deleting the claim keeps the folder. **Before production** (not a step now): the owner will talk to IT later (open question 3, section 20). The command (changes only that volume, not the data):

  ```bash
  sudo kubectl patch pv <PV_NAME> -p '{"spec":{"persistentVolumeReclaimPolicy":"Retain"}}'
  sudo kubectl get pv <PV_NAME>
  ```
  `RECLAIM POLICY` must now say `Retain`. This guide does **not** run it now. (**Not tested.**) With `Retain`, a released volume stays in state `Released` with its data until an admin cleans it up by hand.

**If not:** another storage class, or a claim that is not `Bound`: PostgreSQL is not running on `local-path`; read its StatefulSet (`sudo kubectl -n databases get statefulset postgres -o yaml | grep -A8 volumeClaimTemplates`) and adjust the notes.

### Step 3.5. The PostgreSQL namespace and its Services

```bash
sudo kubectl get namespaces
sudo kubectl -n databases get svc,statefulset,pvc
```

**You should see:** the namespaces `databases`, `infra`, `default`, `kube-system`, `azure-arc`, `azure-arc-release` and `arc-workload-identity`. In `databases`: the StatefulSet `postgres` (`1/1`, pod `postgres-0`), the Services `postgres`
(type `LoadBalancer`, `EXTERNAL-IP 172.18.158.21`, port `5432`) and `postgres-headless` (`ClusterIP None`), and the claim from 3.4.
So **the address the service uses is `postgres.databases.svc.cluster.local:5432`**. It is the same Service name from every namespace, and it stays inside the cluster.

**If not:** another namespace or Service name: use what you see, and replace `databases` and `postgres` in step 7 and 8 and in sections 13, 14 and 16.

### Step 3.6. Azure Arc

Azure Arc is installed on this cluster (**From the owner's cluster output**: the namespaces `azure-arc`, `azure-arc-release`, `arc-workload-identity`). **Nothing in this guide changes it.** The service does not use it.
If Arc, or another component, scrapes metrics from our pods: port 9090 of the API is open only to a namespace named `monitoring` (section 13), so such a scraper would be blocked. That is intended. Ask before changing it.

**If not:** if the namespaces are missing, Arc is not installed; nothing in this guide depends on it, so go on. If Arc pods run in other namespaces, leave them as they are.

---

## 4. How the images reach the cluster

The service has two images, both built from this repository by the release workflow:

| Image | Name on GitHub's registry |
|---|---|
| API (and the jobs) | `ghcr.io/<GITHUB_OWNER>/botto-config-api` |
| Admin UI | `ghcr.io/<GITHUB_OWNER>/botto-config-admin-ui` |

The workflow `.github/workflows/release-images.yml` builds them when a version tag such as `v0.3.0` is pushed. Each image gets
two tags: `0.3.0` and `sha-<12 characters of the commit>`. There is **no** `latest` tag, on purpose.

**Always use a fixed version tag (or a digest), never a moving name.** "Digest" is the exact fingerprint of an image
(`sha256:...`). A version tag is simple and good enough for test. A digest is stronger because nobody can change what it points to.

**Choose one option. The owner's decision: (a), GitHub Container Registry (ghcr.io) with public images.** The others stay here as alternatives.

| | Option | Good | Bad |
|---|---|---|---|
| (a) | **GHCR, public images (the owner's decision)** | No registry to run. No secret in the cluster. Works for any GitHub account or organization. Same images as production later. | The cluster needs internet access to `ghcr.io`. The packages must be set to **Public** once on GitHub. The images exist only after a release tag was pushed. |
| (a2) | GHCR, private images (a private fork, or a company that keeps them private) | Same as (a), and nobody outside can pull. | One pull secret in the cluster (made from a GitHub token that expires). |
| (b) | A private registry on your network, with an `imagePullSecret` | Works without internet on the cluster. You control access. | You must run and maintain a registry. One more secret. |
| (c) | No registry: `docker save`, then import on every node | Works with no network at all, and with images built on your PC today. | Manual. Every node needs the import. Every upgrade repeats it. Easy to forget a node. |

### Option (a): GHCR with public images (chosen)

**The names are not fixed to one person.** The repository's workflows build the name from the account that owns the repository (`github.repository_owner`, in lower case) and the registry from the
repository variable `IMAGE_REGISTRY` (default `ghcr.io`). So the same files work for:
- **the owner's personal account:** `ghcr.io/<owner's login>/botto-config-api`;
- **the company:** `ghcr.io/<company organization>/botto-config-api`, after the company copies the repository into its own organization (below);
- any other GitHub server or registry (set `IMAGE_REGISTRY`, see [deploy/README.md](../../deploy/README.md)).

**Publish: what a fork or a copy under another account or organization does** (once, on GitHub; the cluster does none of this):
1. Have the repository under **your** account or organization, and let the "Release images" workflow run there on a tag. It pushes to **`ghcr.io/<that account>/...`** by itself with the built-in `GITHUB_TOKEN` (no secret to create).
   (A real GitHub fork skips the release unless the variable `ALLOW_FORK_RELEASE` is `true`; a private copy needs nothing. The `images` environment and the tag rules in [deploy/README.md](../../deploy/README.md) apply too.)
2. The first push creates the two packages as **private**. On GitHub open each package (your profile or organization, then **Packages**), **Package settings**, **Change visibility**, **Public**. (Skip this if you want to keep them private: use option (a2).)
3. Link each package to the repository: the workflow already sets the label `org.opencontainers.image.source` to the repository address, so GitHub normally links them. If a package shows no repository, open
   its page and use "Connect repository" (or "Link to repository"). Linking lets the repository's access rules apply to the package and shows the source.
   For an organization, an organization owner may also need to allow public packages first (organization settings, Packages). (**Not tested**: the workflow has not run on GitHub.)

**Where to put `<GITHUB_OWNER>`:** the test overlay has two clear placeholders, `ghcr.io/<GITHUB_OWNER>/botto-config-api` and `...-admin-ui`, each with a `newTag` of `<VERSION>`. You fill them in step 10.1. The NuGet package
metadata does contain the owner's GitHub account name (`rotem-dev`); that is intended, and it is not a personal name. The manifests and workflows name no account.

**The cluster pulls public images with no secret.** Check it, from the node:

```bash
sudo kubectl run pulltest --rm -i --restart=Never --image=ghcr.io/<GITHUB_OWNER>/botto-config-admin-ui:<VERSION> --command -- true
```
**You should see:** the pod runs and ends (the command `true` may not exist in the image; an error from the container start, such as
`executable file not found`, still proves the **pull** worked). `ErrImagePull` or `ImagePullBackOff` means the pull failed: run
`sudo kubectl describe pod pulltest` and read the Events. Delete it afterwards: `sudo kubectl delete pod pulltest --ignore-not-found`.
(This runs in the `default` namespace. If you want to avoid that, add `-n configuration-test` after section 5.)

**If it fails:** `unauthorized` or `403` or `denied`: the package is still private (option (a2)) or the name is wrong. `manifest unknown`: the tag does not exist (check the tag on the package page). `no such host` or timeout: the cluster has no internet or no DNS
for `ghcr.io`: use option (b) or (c).

### Option (a2): GHCR with private images (a private fork)

The cluster needs a pull secret for `ghcr.io`.
1. On GitHub make a **classic personal access token** with only the scope **`read:packages`** (GHCR does not accept fine-grained tokens for pulling). Give it an expiry and store it in your password manager. For a company, use a service account's token, not a person's.
   The token is typed at a hidden prompt below; never put it on a command line.
2. Make the secret exactly as in option (b), step 2, with `<REGISTRY_HOST>` = `ghcr.io`, user = the GitHub login that owns the token, password = the token.
3. Attach it to the two service accounts as in option (b), step 3. Everything else (names, tags, the overlay) is the same as option (a).

When the token expires, pulls fail with `unauthorized` on **new** pods only: make a new token and remake the secret (delete and create it again). (**Not tested.**)

### Option (b): a private registry on your network

1. Get the images into your registry (a machine that can pull from GHCR or build locally: `docker pull`, `docker tag`, `docker push`).
   Use the same version tags.
2. Create the pull secret. **Where:** the node (section 5 must be done first). The password is typed at a hidden prompt:

   The password is never put on a command line (a command line is visible to other users of the machine). It goes into a small
   `.dockerconfigjson` file that only you can read. The file is made in a folder on `/dev/shm` (memory, not disk) where that exists. It is owned by you; `sudo kubectl` runs as root and can read it (section 0):

   ```bash
   OLD_UMASK=$(umask); umask 077
   DCJ=$(mktemp -d /dev/shm/regcfg.XXXXXX 2>/dev/null || mktemp -d)
   read -rp 'Registry user: ' REGUSER
   read -rsp 'Registry password: ' REGPW; echo
   AUTH=$(printf '%s:%s' "$REGUSER" "$REGPW" | base64 | tr -d '\n')
   printf '{"auths":{"<REGISTRY_HOST>":{"auth":"%s"}}}' "$AUTH" > "$DCJ/.dockerconfigjson"
   unset REGUSER REGPW AUTH
   sudo kubectl -n configuration-test create secret generic registry-pull \
     --type=kubernetes.io/dockerconfigjson --from-file=.dockerconfigjson="$DCJ/.dockerconfigjson"
   shred -u "$DCJ/.dockerconfigjson"; rmdir "$DCJ"; umask "$OLD_UMASK"
   ```
   **You should see:** `secret/registry-pull created`. (`shred` is best effort on journaling file systems and SSDs; that is why the file is kept on `/dev/shm`.)
3. Tell the service accounts to use it. The API, the jobs and the UI use the service accounts `configuration-api` and `configuration-admin-ui`. After the first apply (section 11), run:

   ```bash
   sudo kubectl -n configuration-test patch serviceaccount configuration-api -p '{"imagePullSecrets":[{"name":"registry-pull"}]}'
   sudo kubectl -n configuration-test patch serviceaccount configuration-admin-ui -p '{"imagePullSecrets":[{"name":"registry-pull"}]}'
   ```
   (Better: add `imagePullSecrets` to the overlay with a patch, so that it stays after every apply. **Not tested.**)
4. In the overlay (section 10) set `newName` to `<REGISTRY_HOST>/<path>/botto-config-api` and the same for the UI.

**If not:** `unauthorized` or `ImagePullBackOff` on a pod: the user or password is wrong, `<REGISTRY_HOST>` in the file does not equal the host in the image name, or step 3 was not done
(`sudo kubectl -n configuration-test describe pod <name>` shows the Events). Delete the Secret (`sudo kubectl -n configuration-test delete secret registry-pull`) and make it again. If `/dev/shm` does not exist, `mktemp -d` uses the normal temp folder.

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
(`sudo kubectl -n configuration-test get pod -o wide` shows the node). `k3s: command not found` on a node: it is not k3s; import with that runtime's own tool (for example `ctr -n k8s.io images import`). `docker build` fails: read the first error line, and check you are in the repository folder.

---

## 5. Create the namespace

**Where:** the node.

```bash
sudo kubectl create namespace configuration-test
sudo kubectl label namespace configuration-test pod-security.kubernetes.io/warn=restricted
sudo kubectl get namespace configuration-test --show-labels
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
| Admin UI client `configuration-admin-ui` | public client, standard flow, PKCE `S256`. **Valid redirect URIs:** `https://config-ui.<DOMAIN>/*`. **Valid post logout redirect URIs:** `https://config-ui.<DOMAIN>/*`. **Web origins:** `https://config-ui.<DOMAIN>`. No wildcard host | A6 |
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

**Where:** the node.

```bash
sudo kubectl exec -it postgres-0 -n databases -- psql -U postgres
```

**You should see:** the prompt `postgres=#`. If the pod has several containers kubectl says which one it picked; that is fine.

**If not:** `password authentication failed` means the local login needs the admin password. In the pod the admin password is usually in the
environment variable `POSTGRES_PASSWORD`; do not print it. Use `sudo kubectl exec -it postgres-0 -n databases -- sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" psql -U postgres'`.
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

**Where:** the node. This goes through the cluster name that the API will use, so it also proves the name and the password rules. Each command asks for the role's
password (not shown).

```bash
sudo kubectl exec -it postgres-0 -n databases -- psql -h postgres.databases.svc.cluster.local -U configuration_api -d configuration -c 'SELECT current_user'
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

The database host is the cluster DNS name `postgres.databases.svc.cluster.local` (the `postgres` Service). This works from any namespace. The
`postgres` Service is type LoadBalancer, but inside the cluster you use its normal cluster address, so the API **never** goes out to the outside address.

### Step 8.1. Write the secret files (tight permissions, outside the repository)

**Where:** the node. `read -rsp` asks for a value and shows nothing; `printf` writes it into a file. The value is never printed and not saved in the history.

```bash
OLD_UMASK=$(umask); umask 077
# A private folder in memory (/dev/shm: never reaches the disk). If there is no /dev/shm, a private temp folder on disk is used instead.
SECDIR=$(mktemp -d /dev/shm/configuration-test-secrets.XXXXXX 2>/dev/null || mktemp -d)
cd "$SECDIR"
HOST=postgres.databases.svc.cluster.local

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

**Where:** the same shell, same folder (`$SECDIR`).

```bash
sudo kubectl -n configuration-test create secret generic configuration-db \
  --from-file=ConnectionStrings__Configuration \
  --from-file=ConnectionStrings__Retention \
  --from-file=ConnectionStrings__Migrations

sudo kubectl -n configuration-test create secret generic configuration-keycloak-sync \
  --from-file=KeycloakSync__ClientSecret
```
(`--from-file=<name>` uses the file name as the key. The file names above are the exact keys.)

**You should see:** `secret/configuration-db created` and `secret/configuration-keycloak-sync created`.

**If not:** `AlreadyExists`: delete it (`sudo kubectl -n configuration-test delete secret <name>`) and run the command again. `No such file or directory`: you are not in the secrets folder (`cd "$SECDIR"`)
or step 8.1 did not finish. `namespaces "configuration-test" not found`: section 5. `Forbidden`: your account may not create Secrets here; ask the cluster admin.

### Step 8.3. Check them without showing them, then delete the files

```bash
sudo kubectl -n configuration-test get secret configuration-db configuration-keycloak-sync \
  -o go-template='{{range .items}}{{.metadata.name}}{{"\n"}}{{range $k,$v := .data}}  {{$k}}  ({{len $v}} bytes, base64){{"\n"}}{{end}}{{end}}'
```
**You should see:** the key names with sizes, no values. (Do **not** use `-o yaml` or `-o json` on a secret: they print the values.)

**If not:** `NotFound`: step 8.2 did not create that Secret. A missing key name or a size of 0: delete the Secret, make the file again (step 8.1) and redo 8.2. Do not delete the files before this check passes.

Now remove the files and go back to the repository folder:

```bash
cd ~ && shred -u "${SECDIR:?}"/* 2>/dev/null; rm -rf "${SECDIR:?}"; unset SECDIR
```
Find leftovers of earlier tries (for example after a window was closed in the middle of step 8): `ls -d /dev/shm/configuration-test-* /dev/shm/regcfg.* /dev/shm/k3s.yaml 2>/dev/null` (the `regcfg.*` folder is from option (b) of section 4 and holds registry credentials). Remove each folder you find with `shred -u <folder>/* 2>/dev/null; rm -rf <folder>`. For the single file `k3s.yaml` use `shred -u /dev/shm/k3s.yaml`. If `/dev/shm` did not exist, step 8.1 used a folder named `/tmp/tmp.XXXXXX` instead: check `ls -d /tmp/tmp.*` and look inside before you remove anything.
Keep the passwords only in your password manager.

`shred` is best effort. On journaling file systems (ext4, XFS and others) and on SSDs it cannot promise that old copies are gone. Step 8.1 already makes the secret files in a memory
folder (`/dev/shm`) where that exists, so they never reach the disk; only if there is no `/dev/shm` do they go to a temp folder on disk. If `shred` is not found, `rm -rf` is the fallback.

**Good to know.** A Kubernetes Secret is only base64, not encryption. People who may read Secrets in this namespace can read the passwords.
Give that right to as few people as possible. k3s can encrypt Secrets on disk (`--secrets-encryption` on the server; **Not tested**, ask the cluster admin).

**To change a password later:** change it in PostgreSQL (`\password <role>`), build the file again, then
`sudo kubectl -n configuration-test create secret generic configuration-db ... --dry-run=client -o yaml | sudo kubectl -n configuration-test replace -f -` (**Not tested**; use `replace`, not `apply`, because `apply` would store a copy of the passwords in a `last-applied-configuration` annotation), then
`sudo kubectl -n configuration-test rollout restart deploy/configuration-api`. Secrets read as environment variables are only read at pod start.

---

## 9. Choose how people reach the service (Ingress, Traefik, TLS, DNS)

**Decided by the owner:** two host names, one for the UI and one for the API, both pointing to the node address `172.18.158.21`. The real names are **not given yet**. This guide writes them as `config-ui.<DOMAIN>` and `config-api.<DOMAIN>` (replace `<DOMAIN>` with your real domain when the names arrive). The certificate is the owner's **existing Let's Encrypt certificate** (steps 9.1 to 9.4).

The admin UI must be reached through HTTPS in real use. Reason: the sign-in uses PKCE (a secure code
exchange) in the browser, and browsers give the needed crypto functions only to HTTPS pages (and to `localhost`). Over plain `http://config-ui.<DOMAIN>` sign-in is
expected to fail with a message about missing crypto support. **Not tested.** The sign-in cookie and the Keycloak settings also assume HTTPS.

**How Traefik is set up on k3s.** Traefik listens on the node address `172.18.158.21` (**From the owner's cluster output**) on two entry points: **`web`** (port 80, plain HTTP) and **`websecure`** (port 443, HTTPS).
The test overlay puts the annotation `traefik.ingress.kubernetes.io/router.entrypoints: websecure` on both Ingresses, so they are served **only** on HTTPS and tokens never travel over plain HTTP. (This is the k3s default setup; **Not tested**. Step 3.2 shows the ports.)

Two names are used:
- `config-ui.<DOMAIN>`: people open this in the browser. The UI proxies `/v1/admin/` to the API, so the browser stays on this one address (same origin, no CORS).
- `config-api.<DOMAIN>`: applications (the .NET client) call this. It publishes only `/v1`. Health and metrics (port 9090) are **never** published.

### DNS: the names must reach the node

Both names must resolve to **`172.18.158.21`**. Two ways:
- **Internal DNS:** ask IT for two `A` records (`config-ui.<DOMAIN>` and `config-api.<DOMAIN>`, both to `172.18.158.21`). Best: it works for every PC and every application.
- **A hosts file on each PC** (quick test only). Linux and macOS: `/etc/hosts`. Windows: `C:\Windows\System32\drivers\etc\hosts` (edit as administrator). Add one line: `172.18.158.21  config-ui.<DOMAIN>  config-api.<DOMAIN>`.

The **cluster** must also resolve `<KEYCLOAK_HOST>` (the API calls Keycloak from inside the cluster, step 12.2). A hosts-file entry on your PC does **not** help the pods.

Check from your PC: `ping config-ui.<DOMAIN>` (or `nslookup config-ui.<DOMAIN>`) shows `172.18.158.21`. **If not:** the record or the hosts line is wrong, or the PC uses another DNS server first.

### The certificate: your existing Let's Encrypt certificate (the default)

A Let's Encrypt certificate comes as a folder with these files. We use two of them:

| File | What it is | Secret? |
|---|---|---|
| `fullchain.pem` | your certificate **plus** the chain of the issuer. Use this one (not `cert.pem`), so clients get the full chain | No (public) |
| `privkey.pem` | the private key | **Yes. Never print it, never put it in git, never paste it in a chat** |

How many certificates do you have?
- **One wildcard certificate `*.<DOMAIN>`:** it covers both names (`config-ui.<DOMAIN>` and `config-api.<DOMAIN>`). One Secret, used by both Ingresses. A wildcard does **not** cover `<DOMAIN>` itself or names two levels deep.
- **One certificate with both names (SAN, "subject alternative name"):** same: one Secret for both Ingresses.
- **One certificate per name:** two Secrets (one per Ingress). Then you need two secret names; see step 9.3.

### Step 9.1. Check the certificate (this prints no key)

**Where:** the node (or any PC with `openssl`), in the folder that holds the two files. Do **not** copy the files anywhere else yet.

```bash
openssl x509 -in fullchain.pem -noout -subject -ext subjectAltName -enddate
# the key must match the certificate: compare two hashes (only the hashes are printed, never the key)
openssl x509 -in fullchain.pem -noout -pubkey | openssl sha256
openssl pkey -in privkey.pem -pubout | openssl sha256
```
(In the certbot folders `/etc/letsencrypt/live/<name>/` the key can be read only by root. There, put `sudo` in front of the `openssl pkey` line; it still prints only the hash.)
**You should see:** (1) the subject, a list that contains `config-ui.<DOMAIN>` and `config-api.<DOMAIN>` (or `*.<DOMAIN>`), and a `notAfter=` date that is still in the future (Let's Encrypt: 90 days from issue). (2) Two lines `SHA2-256(stdin)= ...` (the text before the hash may differ with your OpenSSL version) with the **same** hash.

**If not:** a name is missing in the list: this certificate does not cover it; get a certificate that does, or use two certificates. The hashes differ: the key does not belong to this certificate (look for the right pair in the Let's Encrypt `live/<name>/` folder). The date has passed: renew first. **Not tested** on the real files.

### Step 9.2. Create the TLS Secret

**Where:** the node. Choose a name for the Secret and use it everywhere; this guide uses `configuration-tls` as the example for `<TLS_SECRET_NAME>`.

Where to keep the files: they hold the private key. Make a private folder in memory (`/dev/shm`, it never reaches the disk), copy the two files in with permissions `600`, create the Secret, then remove the files. Run `sudo -v` first, so that `sudo` does not ask for a password in the middle.

```bash
sudo -v
OLD_UMASK=$(umask); umask 077
TLSDIR=$(mktemp -d /dev/shm/configuration-test-tls.XXXXXX 2>/dev/null || mktemp -d)
umask "$OLD_UMASK"
# copy the two files into "$TLSDIR": scp from your PC, or from the certbot folder (root-only) with
#   sudo install -m 600 -o "$USER" /etc/letsencrypt/live/<name>/fullchain.pem /etc/letsencrypt/live/<name>/privkey.pem "$TLSDIR"/
chmod 600 "$TLSDIR"/fullchain.pem "$TLSDIR"/privkey.pem
cd "$TLSDIR"
sudo kubectl -n configuration-test create secret tls <TLS_SECRET_NAME> --cert=fullchain.pem --key=privkey.pem
cd ~ && shred -u "${TLSDIR:?}"/privkey.pem; rm -rf "${TLSDIR:?}"; unset TLSDIR
```
**You should see:** `secret/<TLS_SECRET_NAME> created`. Check, without showing the key: `sudo kubectl -n configuration-test get secret <TLS_SECRET_NAME>` shows type `kubernetes.io/tls` and `DATA 2`.

**If not:** `already exists`: replace it with the renewal command in step 9.4. `tls: failed to find any PEM data`: the file is the wrong one or empty. `private key does not match the public key`: redo step 9.1. (Leftover folders of earlier tries: `ls -d /dev/shm/configuration-test-*`; remove them as in step 8.) `shred` is best effort on journaling disks and SSDs; that is why the folder is in memory. If a copy of the key is on your PC, protect or remove it too. **Not tested.**

Do **not** use `-o yaml` or `describe` on this Secret in a shared screen: `-o yaml` prints the key.

### Step 9.3. Point both Ingresses at the Secret

**Where:** the overlay file, in step 10.1. In the repository, the two Ingresses name **two different secrets** (`configuration-api-tls` and `configuration-admin-ui-tls`). The test overlay replaces both with one value, `REPLACE_TLS_SECRET_NAME`. In step 10.1 you set it to your `<TLS_SECRET_NAME>`.

- **Wildcard or SAN certificate (one Secret):** nothing more to do. Both Ingresses use the one Secret.
- **One certificate per name (two Secrets):** make two Secrets in step 9.2 (for example `configuration-ui-tls` and `configuration-api-tls`), and in the overlay give each Ingress its own value (the API patch gets the API secret name, the UI patch gets the UI secret name). Renew both in step 9.4.

**You should see** (after step 10.2, the render): `secretName: <TLS_SECRET_NAME>` under `tls:` of both Ingresses. **If not:** the Ingress still names `configuration-api-tls` or `configuration-admin-ui-tls`: the overlay patch was lost.

### Step 9.4. Renewal (every 90 days)

Let's Encrypt certificates last **90 days**. Renew the files the way you got them (for example `certbot renew`, or your IT's tool). Then put the new files into the Secret. **Set a calendar reminder about 2 weeks before the expiry date** (the date from step 9.1), so a failed renewal is found while there is time.

**Where:** the node. Run the check of step 9.1 on the new files first. The whole block makes a new private folder (step 9.2 removed the old one), updates the Secret and removes the files again:

```bash
sudo -v
OLD_UMASK=$(umask); umask 077
TLSDIR=$(mktemp -d /dev/shm/configuration-test-tls.XXXXXX 2>/dev/null || mktemp -d)
umask "$OLD_UMASK"
# copy the NEW files into "$TLSDIR" exactly as in step 9.2 (scp, or sudo install -m 600 -o "$USER" ...), then:
chmod 600 "$TLSDIR"/fullchain.pem "$TLSDIR"/privkey.pem
cd "$TLSDIR"
sudo kubectl -n configuration-test create secret tls <TLS_SECRET_NAME> --cert=fullchain.pem --key=privkey.pem --dry-run=client -o yaml | sudo kubectl replace -f -
cd ~ && shred -u "${TLSDIR:?}"/privkey.pem; rm -rf "${TLSDIR:?}"; unset TLSDIR
```
(The `-o yaml` goes straight into the pipe and is not shown on the screen. Do not remove the pipe. Use `replace`, not `apply`: `apply` would store a copy of the whole Secret, key included, in an annotation `kubectl.kubernetes.io/last-applied-configuration` that many tools show.) If you use two Secrets, run the `create ... | replace` line once per Secret.

**You should see:** `secret/<TLS_SECRET_NAME> replaced`. If not: `not found`: the Secret does not exist yet, so create it with step 9.2. Traefik picks up the changed Secret by itself, with no restart (**Not tested**). Check the date the front door serves now:

```bash
openssl s_client -connect 172.18.158.21:443 -servername config-ui.<DOMAIN> </dev/null 2>/dev/null | openssl x509 -noout -enddate
```
**You should see:** `notAfter=` with the new date. **If not:** it still shows the old date: wait a minute and repeat; check the Secret name in the Ingress (step 9.3); as a last step restart Traefik: `sudo kubectl -n kube-system rollout restart deploy/traefik` (this briefly interrupts all sites on this Traefik; **Not tested**). If it shows "TRAEFIK DEFAULT CERT", the Secret name is wrong or the Secret is missing. Also check the API name with `-servername config-api.<DOMAIN>`.

**Alternative: cert-manager.** cert-manager is a cluster add-on that gets and renews Let's Encrypt certificates by itself, so there is no manual renewal. It needs to be installed in the cluster (check: `sudo kubectl get crd | grep cert-manager`; nothing printed means it is not installed), and it needs a way to prove the domain: **DNS-01** (it writes a DNS record, needs access to your DNS) or **HTTP-01** (Let's Encrypt must reach your node from the internet on port 80, which an on-premise test network often cannot). It is **not** in the manifests. **Not tested.** Consider it when you move toward production.

**The API also validates Keycloak tokens over HTTPS** (a different certificate, the one of Keycloak). If Keycloak uses a public Let's Encrypt certificate, the API image already trusts it, and **no extra CA is needed** (section 6). A private CA would need a change that is not in the manifests.

**Fallback only: a self-signed certificate.** If you have no Let's Encrypt files yet, you can make a self-signed one with `openssl req -x509 -newkey rsa:2048 -nodes -days 365 -keyout privkey.pem -out fullchain.pem -subj "/CN=config-ui.<DOMAIN>" -addext "subjectAltName=DNS:config-ui.<DOMAIN>,DNS:config-api.<DOMAIN>"`, and then continue at step 9.2. Every browser and every application PC must trust it by hand, and the .NET client refuses it unless the PC trusts it. Use it for a quick look only. **Not tested.**

**Other things Traefik may do.** If an Ingress has **no** TLS Secret, or the named Secret is missing, Traefik serves its own self-signed "TRAEFIK DEFAULT CERT". It does not match your names, so a wrong Secret name looks like a certificate warning, not like an error. Test with `curl -k` only. Plain HTTP (option D) and a LoadBalancer Service for the API (option E) are described next; they are not the default.

### Option D (plain HTTP) and E (LoadBalancer): patches

Only if you chose them. Add to the `patches:` list in the overlay (section 10). Both snippets were rendered successfully with `sudo kubectl kustomize`.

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
therefore uses port 8081; call the API as `http://172.18.158.21:8081/v1/...`. Pick another free port if 8081 is taken (the PostgreSQL Service already holds 5432 on the same address). Note that the UI proxy (`UI_API_UPSTREAM`) uses the **cluster** address on port 80 (`configuration-api.<namespace>.svc.cluster.local:80`); with this patch change it to `:8081`.

Then skip steps 9.1 to 9.4 (no TLS secret) and use `http://` instead of `https://` in this guide (and in Keycloak). **Not tested.**
Option E also needs its own NetworkPolicy rule for the traffic from outside (section 13). **If you get a timeout, check the NetworkPolicy (section 13).**

---

## 10. Fill in the test overlay and render it

An **overlay** is a small folder that changes the base manifests for one environment. The test overlay is already in the repository:
`deploy/k8s/overlays/test/kustomization.yaml`. It sets the namespace, the image tags, the host names, the settings, the Traefik class, and it
removes the two External Secrets (you made the Secrets by hand). The image names in it are **placeholders** (`ghcr.io/<GITHUB_OWNER>/botto-config-api` and `...-admin-ui`, tag `<VERSION>`): the repository names no person or company.

### Step 10.1. Edit the overlay

**Where:** the node, in the repository folder. Open `deploy/k8s/overlays/test/kustomization.yaml` in an editor and replace every `REPLACE_...`:

| Replace | With |
|---|---|
| `<VERSION>` (twice, the `newTag` lines) | the release version from section 4, for example `0.3.0`. Or use `digest: sha256:...` instead of `newTag` |
| `<GITHUB_OWNER>` (twice, the `newName` lines) | the GitHub user or organization (lower case) that published the images, section 4. Example result: `ghcr.io/acme-corp/botto-config-api` |
| `REPLACE_KEYCLOAK_HOST/realms/REPLACE_REALM` (twice) | the exact issuer from section 2, **after** the `https://` that is already there: `<KEYCLOAK_HOST>`, then the `/auth` prefix if you have one, then `/realms/<REALM>`. Example: `keycloak.test.local/realms/configuration-test` (or `keycloak.test.local/auth/realms/configuration-test`) |
| `REPLACE_API_HOST` (twice) | `config-api.<DOMAIN>`, with your real domain in place of `<DOMAIN>`, for example `config-api.example.org` (the real names come later) |
| `REPLACE_UI_HOST` (twice) | `config-ui.<DOMAIN>`, for example `config-ui.example.org` |
| `REPLACE_TLS_SECRET_NAME` (twice) | `<TLS_SECRET_NAME>`, the name you used in step 9.2, for example `configuration-tls`. With two Secrets (one certificate per name), give each Ingress its own name (step 9.3) |
| `newName` for another registry | only if you do **not** use GHCR (section 4, options b and c) |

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

**Fill in the two images.** `kubectl` has **no** `edit` command, so `sudo kubectl kustomize edit set image` does not exist. You have these ways, with the same result:

- **By hand:** open the file in an editor (`nano deploy/k8s/overlays/test/kustomization.yaml`) and change the two `newName` and the two `newTag` lines in the `images:` list.
- **One command per image** (`sed` edits the file in place; it does not touch the cluster). Replace `acme-corp` with your `<GITHUB_OWNER>` and `0.3.0` with your `<VERSION>`:

  ```bash
  sed -i -e 's|ghcr.io/<GITHUB_OWNER>/botto-config-api|ghcr.io/acme-corp/botto-config-api|' -e '/botto-config-api/{n;s|<VERSION>|0.3.0|}' deploy/k8s/overlays/test/kustomization.yaml
  sed -i -e 's|ghcr.io/<GITHUB_OWNER>/botto-config-admin-ui|ghcr.io/acme-corp/botto-config-admin-ui|' -e '/botto-config-admin-ui/{n;s|<VERSION>|0.3.0|}' deploy/k8s/overlays/test/kustomization.yaml
  ```
  (The second part of each command changes the `newTag` line that comes right after the `newName` line.)
- If the separate `kustomize` program is installed (it is **not** part of `kubectl`; this guide does not install it), the same is
  `cd deploy/k8s/overlays/test && kustomize edit set image configuration-api=ghcr.io/acme-corp/botto-config-api:0.3.0 configuration-admin-ui=ghcr.io/acme-corp/botto-config-admin-ui:0.3.0`. **Not tested.** It may reformat the file.

Your filled-in file holds your own account name. Keep it out of the repository's history if you do not want that: after the rollout run `git checkout deploy/k8s/overlays/test/kustomization.yaml`
only if you keep your own copy elsewhere (for example in a private deployment repository).

**You should see no leftover placeholders:**

```bash
grep -n "REPLACE\|example.invalid\|<[A-Z_][A-Z_]*>" deploy/k8s/overlays/test/kustomization.yaml
```
This must print nothing. (The pattern also finds `<GITHUB_OWNER>` and `<VERSION>`.)

**If not:** each line shown is a value you did not replace: open the file at that line number and replace it with the value from the table. `example.invalid` or `REPLACE_..._HOST` left over means
a host name is missing. `<GITHUB_OWNER>` or `<VERSION>` left over means an image name or tag is missing.

### Step 10.2. Render and read it

```bash
sudo kubectl kustomize deploy/k8s/overlays/test > /tmp/test-rendered.yaml
echo "exit code: $?"
grep -c '^kind:' /tmp/test-rendered.yaml
grep -n 'image:' /tmp/test-rendered.yaml
grep -n 'ExternalSecret\|REPLACE\|example.invalid\|<[A-Z_][A-Z_]*>' /tmp/test-rendered.yaml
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

**Before you start, once more:** `sudo kubectl config current-context` and `sudo kubectl cluster-info` show your **test** cluster (step 1.2).

### Step 11.1. Apply the first part (everything except the API, UI and schedules)

The manifests carry a label `app.kubernetes.io/component` on the Deployments (`api`, `ui`) and the CronJobs (`cron`). The `-l` selector below
applies everything **except** those. The ServiceAccount, ConfigMaps, Services, Ingresses, NetworkPolicy and the migrate Job are in.

**Where:** the node, repository folder.

```bash
sudo kubectl -n configuration-test delete job configuration-migrate --ignore-not-found
sudo kubectl apply -k deploy/k8s/overlays/test -l 'app.kubernetes.io/component notin (api,ui,cron)'
```
**You should see:** lines `...created` for serviceaccount, configmaps, services, ingresses, networkpolicy, poddisruptionbudget and
`job.batch/configuration-migrate created`. No Deployment, no CronJob.

**If not:** if kubectl refuses `-l` together with `-k`: this part is **Not tested**. The fallback is to apply everything with
`sudo kubectl apply -k deploy/k8s/overlays/test` in one go and then watch the migrate Job. API pods then start before the tables exist, are "not ready" for a short time, and
become ready by themselves after the migrate Job has finished. (Not tested; the API was not tried with an empty database.)
`unable to recognize ... ExternalSecret` means the overlay still has the External Secret: check that the two `$patch: delete` blocks are in the overlay.
`namespaces "configuration-test" not found`: do section 5.

### Step 11.2. Watch the migration

```bash
sudo kubectl -n configuration-test get pods -w
```
Stop watching with Ctrl+C when the pod `configuration-migrate-xxxxx` shows `Completed`. Then:

```bash
sudo kubectl -n configuration-test wait --for=condition=complete job/configuration-migrate --timeout=10m
sudo kubectl -n configuration-test logs job/configuration-migrate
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
sudo kubectl apply -k deploy/k8s/overlays/test
sudo kubectl -n configuration-test rollout status deploy/configuration-api --timeout=5m
sudo kubectl -n configuration-test rollout status deploy/configuration-admin-ui --timeout=5m
sudo kubectl -n configuration-test get pods,svc,ingress,cronjob
```
**You should see:** the Job is `unchanged` (it ran already), then `deployment "configuration-api" successfully rolled out` and the same for the UI.
Pods: 2 of `configuration-api-...` `1/1 Running`, 2 of `configuration-admin-ui-...` `1/1 Running`. Both ingresses list your hosts and the Traefik address. Two CronJobs.

(The Job is kept for 24 hours after it ends. If you run this command later, the finished Job is gone, and this command creates it again. It then runs migrate once more, which is
harmless: it finds nothing to do.)

**If not:** `ImagePullBackOff` or `ErrImagePull`: section 4. `CreateContainerConfigError`: a Secret or key is missing (`sudo kubectl -n configuration-test describe pod <name>`,
see Events): redo section 8. Pods `Running` but `0/1` for long: the readiness check fails. Read the log: `sudo kubectl -n configuration-test logs deploy/configuration-api`.
Probable causes are a wrong connection string (log says the database could not be reached) or a wrong host name (`Name or service not known`).

### Step 11.4. Run the registry sync once, by hand

The CronJob runs every 5 minutes. To not wait, and to see the result:

```bash
sudo kubectl -n configuration-test create job --from=cronjob/configuration-registry-sync registry-sync-first
sudo kubectl -n configuration-test wait --for=condition=complete job/registry-sync-first --timeout=4m
sudo kubectl -n configuration-test logs job/registry-sync-first
```
**You should see:** `Registry sync finished: ran=True succeeded=True tenants=<n> applications=<n> serviceAccounts=<n> ...` with the counts of your realm.

**If not:** `succeeded=False` with an error type. `HttpRequestException`: the pod cannot reach Keycloak (DNS, firewall, or a private-CA certificate: section 6).
`401` or `unauthorized_client`: wrong client secret, or the sync client lacks the scope `kc-admin-api` (Keycloak guide A7 and section 8). `mass_deactivation_blocked` or
`empty_source`: the safety guard stopped it; read the log text before you ever use `--force`. Delete the test Job after: `sudo kubectl -n configuration-test delete job registry-sync-first`.
The scheduled sync does the same later. The retention job runs daily at 02:17 UTC; to try it once: `sudo kubectl -n configuration-test create job --from=cronjob/configuration-retention retention-first`
and read its log (`Retention job finished: ran=True deleted=0 ...`).

---

## 12. Verify everything

### Step 12.1. Health, through a port-forward

A **port-forward** opens a temporary tunnel from the node (where you run the command) to a pod. It needs no ingress. The ports below are 19090 and 18080, so they do not clash with a
local development stack (which uses 8080, 9090 and 4200).

**Where:** the node. Terminal 1:

```bash
sudo kubectl -n configuration-test port-forward deploy/configuration-api 19090:9090 18080:8080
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

**If not:** `ready` 503: the log says why (`sudo kubectl -n configuration-test logs deploy/configuration-api`): usually the database.

### Step 12.2. Check that the API can reach Keycloak

```bash
sudo kubectl -n configuration-test run kc-check --rm -i --restart=Never --image=curlimages/curl:8.11.1 -- \
  curl -s -o /dev/null -w "keycloak: %{http_code}\n" <KEYCLOAK_BASE>/realms/<REALM>/.well-known/openid-configuration
```
**You should see:** `keycloak: 200`. (This uses a small public image; if your cluster cannot pull it, use any image that has `curl`.) The pod runs inside the
namespace, so the NetworkPolicy of the API (which only limits traffic **to** the API) does not matter here. If you get a certificate error (`60`), your Keycloak uses a private CA: section 6.

**If not:** `keycloak: 000` or a timeout: the pod cannot reach Keycloak (DNS, firewall or a wrong `<KEYCLOAK_BASE>`). `404`: the base or the realm name is wrong (check the `/auth` prefix and `<REALM>`). `401`, `403` or `5xx`: Keycloak or a proxy in front of it
refuses; check it from the node with `curl` and from the Keycloak side. If the pod stays `Pending` or `ImagePullBackOff`, the cluster cannot pull the image: use any image that has `curl`.

### Step 12.3. Through the front door (Ingress)

Make sure `config-ui.<DOMAIN>` and `config-api.<DOMAIN>` resolve to `172.18.158.21`, the node address that Traefik uses (DNS or hosts file, section 9). Then, from your PC:

```bash
curl -k -s -o /dev/null -w "ui: %{http_code}\n"            https://config-ui.<DOMAIN>/ui-health
curl -k -s -o /dev/null -w "ui config: %{http_code}\n"     https://config-ui.<DOMAIN>/config.json
curl -k -s -o /dev/null -w "api no token (401): %{http_code}\n" https://config-api.<DOMAIN>/v1/runtime/configuration
curl -k -s -o /dev/null -w "api health on front door (404): %{http_code}\n" https://config-api.<DOMAIN>/health/ready
```
(`-k` skips the certificate check. With the Let's Encrypt certificate you do **not** need it: remove `-k`, and a certificate error then means the name or the Secret is wrong, step 9.3. Keep `-k` only for the self-signed fallback.)

**You should see:** `200`, `200`, `401` (no token, which proves the API answers and checks tokens), and `404` (health is not published). The first one
passes through the UI's nginx. `curl -k https://config-ui.<DOMAIN>/config.json` shows five public values (`environmentName`, `environmentKind`, `keycloakUrl`, `realm`,
`clientId`) and no secret.

**If not:** `Could not resolve host`: DNS. `404 page not found` from Traefik: the Ingress host does not match the name you used (`sudo kubectl -n configuration-test describe ingress`).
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

**If not:** a FAIL line names the check that failed. `invalid_client` or `401` when asking for a token: the client secret or the client name is wrong. `invalid_grant`: the test user or its password is wrong in the test realm.
A missing claim or role: the realm setup is not the one in the Keycloak guide, so redo that part. A SKIP is not a pass. Fix the reason, then run the script again.

### Step 12.5. Sign in to the admin UI

**Where:** your browser (on a PC that resolves `config-ui.<DOMAIN>`).

1. Open `https://config-ui.<DOMAIN>`. With the Let's Encrypt certificate the browser shows no warning. If it does, check the names and the Secret (steps 9.1 to 9.3); do not click through it.
2. The page says "Signing you in..." and moves to Keycloak. Sign in as a user with the `platform-admin` role.
3. You come back to the **Settings** page. The band at the top says **test**.

**If not:** Keycloak says "Invalid redirect URI": step 6, the UI client's redirect URIs. A white page or "The application is not set up": `config.json` is bad
(`sudo kubectl -n configuration-test logs deploy/configuration-admin-ui` shows the start error of the container). "No access": the user lacks the `platform-admin` role. A banner
that says the environment names differ: `Service__EnvironmentName` and `UI_ENVIRONMENT_NAME` differ. Sign-in loops or "crypto" errors: the page is not HTTPS (section 9).
After sign-in the UI says "Service unavailable": the UI cannot reach the API: see step 12.3. The usage of the UI is in the [admin UI manual](admin-ui-manual.md).

### Step 12.6. Run the sample application against the test API

The sample reads two keys `Sample.Greeting` and `Sample.MaxItems` as the pair `billing/acme`. Create these keys and values in the UI first (see the "quick start" of the [manuals page](README.md), steps 4 and 5), and make sure
the registry knows the pair (step 11.4).

**Where:** PowerShell, repository folder, on your PC.

```powershell
$env:ConfigurationService__ApiBaseUrl = 'https://config-api.<DOMAIN>'
$env:ConfigurationService__Authority  = '<KEYCLOAK_BASE>/realms/<REALM>'
$s = Read-Host 'client secret of billing-acme' -AsSecureString
$env:ConfigurationService__ClientSecret = [System.Net.NetworkCredential]::new('', $s).Password
dotnet run --project samples/ConfigurationService.Client.Sample
```
**You should see:** `Loaded <n> settings at revision <epoch>.<number>` and `Sample options: Greeting = ..., MaxItems = ...`. Change the value in the UI: the sample prints the new one within seconds.
Stop it with Ctrl+C, then `Remove-Item Env:ConfigurationService__ClientSecret`.

**If not:** read the word in brackets in the sample's message (see the [client manual](client-manual.md), section 16): `(Network)` or a TLS error: the PC does not trust the certificate of `config-api.<DOMAIN>`
(with the Let's Encrypt certificate this should not happen: check steps 9.1 to 9.3; only the self-signed fallback needs the certificate imported into the Windows "Trusted Root Certification Authorities"); `(TokenRefused)`: wrong client or secret; `(AccessDenied)`: the registry does not know the pair.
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
| Observability | pod annotations for Prometheus (`/metrics` on 9090); logs to the container output | logs to the container output (access log without query strings) | logs of each Job pod (`sudo kubectl logs job/<name>`) |

A **request** is what the scheduler reserves for the pod. A **limit** is the most it may use. Small test values are used. If a pod shows `OOMKilled`, it hit its memory limit: raise it in an overlay patch.

**NetworkPolicy** (`configuration-api`). It limits who may reach the **API pods**: port 8080 only from the ingress controller's namespace (the test overlay changes
this to `kube-system`, where **k3s runs Traefik**, so the rule is right for k3s) and from the UI pods; port 9090 only from a namespace named `monitoring`. The base file said `ingress-nginx`, which is wrong on k3s: with that
value Traefik could not reach the API and every request would time out. This was changed (the test overlay patch; see the summary of changes). Egress (traffic out of the pods) is not limited.
There is no policy on the UI pods, so Traefik may reach them. Whether the rules are **enforced** depends on k3s's built-in controller (kube-router): check it in step 3.3.
The rule for port 8080 allows **the whole namespace `kube-system`**, not only Traefik. That is kept on purpose (simple and it works). **Hardening option:** add a `podSelector` with the label `app.kubernetes.io/name: traefik` next to the namespace selector, in the same `from` entry, so that only the Traefik pods may reach the API.
First check the real label: `sudo kubectl -n kube-system get pods --show-labels | grep -i traefik`. (**Not tested.**) If you use option E (section 9), the API Service is reached from outside the cluster, so that path needs **its own rule** (for example an `ipBlock` for the client addresses on port 8080).

- **Azure Arc and other scrapers.** Port 9090 (health and metrics) is open only to a namespace named `monitoring`, which does not exist on this cluster. If Azure Arc or another component should scrape our metrics, it would be blocked. That is intended; ask before you change it.
- **Request size.** The base Ingress has the annotation `nginx.ingress.kubernetes.io/proxy-body-size: 1m`. **Traefik ignores it**, so on k3s it limits nothing. The API sets no body limit of its own (no `MaxRequestBodySize`, `KestrelServerLimits` or `RequestSizeLimit` in `src`), so the Kestrel default applies: **30,000,000 bytes (about 28.6 MB)**.
  Optional hardening (**Not tested**): a Traefik Middleware that caps the request body at 1 MiB. Check the CRD first: `sudo kubectl get crd | grep middlewares` (Traefik 3 on k3s uses the group `traefik.io`; if you only see `traefik.containo.us`, use that group in `apiVersion`).
  ```yaml
  apiVersion: traefik.io/v1alpha1
  kind: Middleware
  metadata: {name: body-limit, namespace: configuration-test}
  spec:
    buffering:
      maxRequestBodyBytes: 1048576
  ```
  Then add this annotation to the API Ingress: `traefik.ingress.kubernetes.io/router.middlewares: configuration-test-body-limit@kubernetescrd` (the form is `<namespace>-<name>@kubernetescrd`). Test with a body bigger than 1 MiB (expect `413`).
  **Warning:** the `buffering` middleware also buffers responses. It is therefore EXPECTED to break the change stream (SSE, `/v1/runtime/changes`): events would not reach the client at once, or the stream would hang. Do not put it on the API Ingress as it is. Two safer ways: (1) rely on the Kestrel limit of 30,000,000 bytes and add nothing; (2) put the middleware only on a separate Ingress for the write paths (the paths that take a request body), and leave the change stream path on the Ingress without it. Whichever you choose, test a body over the limit (expect `413`) and the change stream. (**Not tested.**)
- Kubelet probes come from the node itself. k3s's controller lets node traffic through, so port 9090 probes should work although the namespace `monitoring` does not exist. **Not tested.**
  If pods never become ready while the log looks healthy, test with the policy removed (`sudo kubectl -n configuration-test delete networkpolicy configuration-api`) to find out, then ask for help.
- To check what applies: `sudo kubectl -n configuration-test get networkpolicy` and `sudo kubectl -n configuration-test describe networkpolicy configuration-api`.
- Does the `databases` namespace have its own policy that blocks other namespaces? Check: `sudo kubectl get networkpolicy -n databases`. If it lists a policy, it must allow port 5432 from `configuration-test`.

---

## 14. Backup, storage and restore

The database is the only thing that holds your data. Pods, Secrets and manifests can be rebuilt. Back up the `configuration` database.

**Why backups matter more here.** PostgreSQL's data is on the one node's disk (`local-path`, reclaim policy `Delete`, step 3.4). A dead disk, a deleted claim or a reinstalled node loses it. So: make dumps,
**copy them off the node** (another server, a backup share, object storage; the dump holds all your settings, so protect it like a secret), and test a restore (step 14.2). `Retain` on the PostgreSQL volume (step 3.4) is advice for **before production**, after the talk with IT (open question 3).

**Where:** the node. The dump file contains **all settings and the history**. Treat it like a secret: store it with tight permissions, never in git.

### Step 14.1. Make a backup

```bash
OLD_UMASK=$(umask); umask 077
mkdir -p ~/configuration-backups
sudo kubectl exec -n databases postgres-0 -- pg_dump -U postgres -Fc configuration > ~/configuration-backups/configuration-$(date +%Y%m%d-%H%M).dump
umask "$OLD_UMASK"
ls -l ~/configuration-backups
```
`-Fc` is the "custom" format: compressed and good for `pg_restore`. **You should see:** a file with size above zero (a few tens of kB for a small database).
There is no `-t` flag, so the binary data is not changed on the way.

**If not:** `password authentication failed` or a prompt that cannot be answered: use
`sudo kubectl exec -n databases postgres-0 -- sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" pg_dump -U postgres -Fc configuration' > <file>`. A file of zero bytes means the command failed: run it again without `> file` to read the error.

Check that the file is readable (lists its contents, changes nothing):

```bash
sudo kubectl exec -i -n databases postgres-0 -- pg_restore -l < ~/configuration-backups/<file>.dump | head -20
```
**You should see:** lines with `TABLE config ...` and `EXTENSION - citext`.

Schedule this (a CronJob, or your normal backup system) and **copy the files off the node** (for example `scp ~/configuration-backups/<file>.dump <backup-server>:`, or your backup tool). A dump kept only on the node dies with the node. How to schedule it is **not decided and not in these manifests**. The roles are **not**
in a per-database dump. After a rebuild of the PostgreSQL server you must create the roles first (step 7.2 and 7.3), with the same names.

### Step 14.2. A restore test (do this once, now, before you need it)

This restores into a **scratch database** next to the real one. It changes nothing in `configuration`.

```bash
sudo kubectl exec -n databases postgres-0 -- psql -U postgres -c 'CREATE DATABASE configuration_restore_test'
sudo kubectl exec -i -n databases postgres-0 -- pg_restore -U postgres -d configuration_restore_test < ~/configuration-backups/<file>.dump
```
**You should see:** `CREATE DATABASE`, and `pg_restore` ending without errors. A few notices about the extension or about roles are possible; read them. (**Not tested.**) Now compare counts:

```bash
for d in configuration configuration_restore_test; do
  echo "== $d"
  sudo kubectl exec -n databases postgres-0 -- psql -U postgres -d $d -At -c \
   "SELECT 'key_definition', count(*) FROM config.key_definition UNION ALL SELECT 'scoped_value', count(*) FROM config.scoped_value UNION ALL SELECT 'change_set', count(*) FROM config.change_set"
done
```
**You should see:** the same numbers for both (if people changed settings between the dump and now, the live numbers are higher).
Clean up: `sudo kubectl exec -n databases postgres-0 -- psql -U postgres -c 'DROP DATABASE configuration_restore_test'`.

**If not:** `database "configuration_restore_test" already exists`: an earlier test was not cleaned up; drop it with the clean-up command above and start again. `role "..." does not exist` in `pg_restore`: create the roles first (step 7.2).
`No such file or directory`: the dump path is wrong (`ls ~/configuration-backups`). Counts that differ much, or a restore that stops with errors: do not trust that dump; make a new one (step 14.1).

### Step 14.3. A real restore (after data loss), with the rotate-epoch step

**Why the epoch step matters.** Every change moves a **revision** (`epoch` plus a number). Applications remember the last revision they saw, and **ignore**
a revision that is equal to or older than the one they hold **inside the same epoch**. A restore brings back the old numbers *and the old epoch*. Without a new epoch, an
application that had seen revision 120 would ignore the restored revisions 101 to 120 and keep serving values that no longer exist, with no error. `rotate-epoch` gives the
service a new epoch, so every client sees "a new generation" and reloads everything. **Run it once after every restore.**

1. Stop the writers. **Where:** the node.

   ```bash
   sudo kubectl -n configuration-test scale deploy/configuration-api --replicas=0
   sudo kubectl -n configuration-test patch cronjob configuration-registry-sync -p '{"spec":{"suspend":true}}'
   sudo kubectl -n configuration-test patch cronjob configuration-retention -p '{"spec":{"suspend":true}}'
   ```
   Applications keep their last values while the API is down (the client keeps serving the last snapshot).

   **If not:** `NotFound` for the Deployment or a CronJob: the name or the namespace is wrong (`sudo kubectl -n configuration-test get deploy,cronjob`). `Forbidden`: your account may not scale or patch here. Do not go on to step 2 until the API shows `0/0` replicas
   (`sudo kubectl -n configuration-test get deploy configuration-api`), or `DROP DATABASE` will fail or lose writes.
2. Replace the database (the old one is deleted: be sure the dump is the one you want, and make a fresh dump first if the old data is still readable):

   ```bash
   sudo kubectl exec -n databases postgres-0 -- psql -U postgres -c 'DROP DATABASE configuration WITH (FORCE)'
   sudo kubectl exec -n databases postgres-0 -- psql -U postgres -c 'CREATE DATABASE configuration OWNER configuration_owner'
   sudo kubectl exec -n databases postgres-0 -- psql -U postgres -d configuration -c 'REVOKE ALL ON DATABASE configuration FROM PUBLIC; GRANT CONNECT ON DATABASE configuration TO configuration_api, configuration_retention'
   sudo kubectl exec -i -n databases postgres-0 -- pg_restore -U postgres -d configuration < ~/configuration-backups/<file>.dump
   ```
   The dump has the table rights, so they come back with it. The roles must exist (step 7). **Not tested.**

   **If not:** `database "configuration" is being accessed by other users`: something still holds a connection (the API pods, a job or an admin tool): check step 1, then `sudo kubectl exec -n databases postgres-0 -- psql -U postgres -c "SELECT pid, usename, application_name FROM pg_stat_activity WHERE datname='configuration'"`.
   `role "configuration_owner" does not exist`: step 7.2. `No such file or directory` for the dump: check the path. Errors from `pg_restore`: read them; if the restore is incomplete, repeat this step (the `DROP DATABASE` line makes it start clean).
3. Start the API and wait until it is ready:

   ```bash
   sudo kubectl -n configuration-test scale deploy/configuration-api --replicas=2
   sudo kubectl -n configuration-test rollout status deploy/configuration-api --timeout=5m
   ```

   **If not:** the rollout does not finish: read why (`sudo kubectl -n configuration-test logs deploy/configuration-api`, and `describe pod`). Usually the database (step 2 did not finish, or a password differs), a missing Secret, or an image pull problem (section 4).
4. **Rotate the epoch**, as a one-time Job made from the registry-sync CronJob with another argument. It needs only the API database role:

   ```bash
   sudo kubectl -n configuration-test create job --from=cronjob/configuration-registry-sync rotate-epoch-manual --dry-run=client -o yaml \
     | sed 's/^\( *\)- registry-sync$/\1- rotate-epoch/' | sudo kubectl -n configuration-test create -f -
   sudo kubectl -n configuration-test wait --for=condition=complete job/rotate-epoch-manual --timeout=3m
   sudo kubectl -n configuration-test logs job/rotate-epoch-manual
   ```
   **You should see:** `Revision epoch rotated; revision number stays <n>. Clients will refetch their snapshot.` **Not tested** on a cluster. If `sed` changed nothing, the job would run the
   sync again and not rotate: check with `sudo kubectl -n configuration-test get job rotate-epoch-manual -o jsonpath='{.spec.template.spec.containers[0].args}'`, which must show `["--job","rotate-epoch"]`.
   Then delete the Job: `sudo kubectl -n configuration-test delete job rotate-epoch-manual`.
5. Start the schedules again and check the service:

   ```bash
   sudo kubectl -n configuration-test patch cronjob configuration-registry-sync -p '{"spec":{"suspend":false}}'
   sudo kubectl -n configuration-test patch cronjob configuration-retention -p '{"spec":{"suspend":false}}'
   ```
   Then repeat step 12.1 and the sample (12.6): its `revision` shows a **new epoch** and it reloads.

   **If not:** `NotFound`: the CronJob name is wrong (`sudo kubectl -n configuration-test get cronjob`). After the patch the `SUSPEND` column must say `False` for both. If the sample still shows the old epoch, step 4 did not run or `sed` changed nothing: check the Job arguments as described in step 4.

---

## 15. Upgrade and rollback

### Upgrade to a new version

1. Make a backup (14.1).
2. Edit the two tags in `deploy/k8s/overlays/test/kustomization.yaml` (`newTag`) to the new `<VERSION>` (for option c, import the new images on every node first). Render: `sudo kubectl kustomize deploy/k8s/overlays/test > /dev/null && echo ok`. Read what will change: `sudo kubectl diff -k deploy/k8s/overlays/test` (this reads the cluster; changes nothing).
3. Run the migration **first**, with the new image (same as steps 11.1 and 11.2):

   ```bash
   sudo kubectl -n configuration-test delete job configuration-migrate --ignore-not-found
   sudo kubectl apply -k deploy/k8s/overlays/test -l 'app.kubernetes.io/component notin (api,ui,cron)'
   sudo kubectl -n configuration-test wait --for=condition=complete job/configuration-migrate --timeout=10m
   sudo kubectl -n configuration-test logs job/configuration-migrate
   ```
   (A finished Job cannot be changed, so it is deleted first.)
4. Then roll out the API, UI and schedules (step 11.3): `sudo kubectl apply -k deploy/k8s/overlays/test`, then `rollout status` of both Deployments. Pods are replaced one at a time and never
   fewer than all stay available.
5. Verify (section 12.1 at least).

If you only changed a ConfigMap value (for example the issuer): the API ConfigMap keeps its name, so pods do **not** restart by themselves. Restart them: `sudo kubectl -n configuration-test rollout restart deploy/configuration-api` (and the same for the cron schedules, which pick up
the value at their next run). The UI ConfigMap has a hash in its name, so the UI restarts by itself.

### If the migration fails

Each migration runs in its own database transaction. A failed one leaves **nothing** half done, and the ones before it stay. The old API pods keep running on the old tables because you have not done step 4.
1. Read the log: `sudo kubectl -n configuration-test logs job/configuration-migrate`. A line `Job migrate failed ...` shows the cause. A failed **data check** names the keys you must fix (never values).
2. Fix the cause (database reachable? role rights? the data check?). Then delete the Job and run step 3 again. The runner holds a database lock, so a repeat is safe.
3. If you cannot fix it quickly, stay on the old version: do not do step 4. Restore the backup only if the database was damaged (it should not be).

### One node: what it means for upgrades and reboots

This cluster has **one node** (**From the owner's cluster output**), so there is no real high availability. Replicas (2 API pods, 2 UI pods) are still useful: a rolling update replaces pods one at a time, and the PodDisruptionBudget (`minAvailable: 1`) stops a voluntary eviction from removing both API pods at once.
But if the node reboots or is down, **everything is down**, including PostgreSQL. Applications keep their last values (the client keeps serving its last snapshot) and recover when the node is back. Plan reboots for a quiet time.

**`sudo kubectl drain` can hang on one node.** `sudo kubectl drain blik-kubernetes-node --ignore-daemonsets --delete-emptydir-data` tries to evict the API pods. With only one node they have nowhere to go and the budget (`minAvailable: 1`) can make the drain wait forever
(it prints `Cannot evict pod as it would violate the pod's disruption budget`). Ways out (**Not tested**), in the order I recommend:
1. Do not drain, and just run `sudo reboot`. This is the simplest way, but it is not clean. Stopping the k3s service does **not** stop the pods (the containers keep running), so do not rely on that. On a reboot the pods may be killed without their normal shutdown wait,
   because graceful node shutdown is off by default in the kubelet (the node agent). PostgreSQL recovers from its write-ahead log (WAL) after such a kill, but the stop is not clean.
2. **Recommended before a planned reboot:** scale down first so nothing blocks and everything stops in order: `sudo kubectl -n configuration-test scale deploy/configuration-api --replicas=0` (and the UI the same way), drain, do the work, then scale back to 2 (and `rollout status`).
   Stop the PostgreSQL pod the same way if you can (it is another team's StatefulSet: ask first).
3. Or delete the budget for the maintenance and apply the overlay again afterwards: `sudo kubectl -n configuration-test delete pdb configuration-api`, then `sudo kubectl apply -k deploy/k8s/overlays/test`.
After the node is back: `sudo kubectl uncordon blik-kubernetes-node` (only if you drained), and check section 12.1.

Optional, for a safer plain reboot: turn on graceful node shutdown in the kubelet with the k3s settings `kubelet-arg: ["shutdown-grace-period=90s", "shutdown-grace-period-critical-pods=30s"]` in `/etc/rancher/k3s/config.yaml`, then restart k3s. (**Not tested.**)

### Roll back

- **UI:** `sudo kubectl -n configuration-test rollout undo deploy/configuration-admin-ui`. Always safe: it has no database.
- **API:** `sudo kubectl -n configuration-test rollout undo deploy/configuration-api` goes back to the previous image. **This is only safe if the new database tables still work for the old
  image.** Migrations only go forward, and there is no "down" migration. If the new version's migration changed or removed something the old image needs, the old image breaks. Rule: rolling back one version is safe only if the release notes say the migration is
  backward compatible (expand, then contract). Otherwise you have two ways: **fix forward** (a new version with the fix, my recommendation), or **restore the backup from step 1** (section 14.3, including rotate-epoch), which loses every change made since the backup.
- `sudo kubectl rollout undo` does not undo the ConfigMap, the Secrets or the Job. Edit the overlay back and apply again.

---

## 16. Security notes

**1. The PostgreSQL Service is a LoadBalancer.** On your cluster the `postgres` Service in `databases` is of type `LoadBalancer`, with the node address (**From the owner's cluster output**). So the database port is reachable at **`172.18.158.21:5432`** from the
network **outside** the cluster, not only from pods. Why this matters: anyone on that network can try to guess passwords of **every** role in the server (the admin `postgres` role included), and
all databases on it are exposed to those guesses, not only `configuration`. The `configuration` service does not need this: it uses the cluster name `postgres.databases.svc.cluster.local`, which stays
inside the cluster. **The API must always use that in-cluster address, never `172.18.158.21:5432`.** This guide changes nothing here. **The owner keeps the Service as it is for now (a LoadBalancer). IT will handle it later. Do not change it now.** Everything below is a **later security task (before production, for IT)**; it is kept here so that the explanation is not lost. Nothing in this deploy flow depends on the outside address: the API and the jobs use only `postgres.databases.svc.cluster.local:5432`. Recommended goal for later: `ClusterIP` (item 5). Items 2 to 4 are only partial steps. Order (**open question 4**):
   1. **First find out who uses the outside address** (other applications, admin tools such as a desktop database client, backups, other namespaces). Look at the PostgreSQL log, `sudo kubectl -n databases logs postgres-0 | grep -i connection`, or ask your colleagues. The `grep connection` only finds something if PostgreSQL has `log_connections` turned on; if it is off, the log shows nothing and that proves nothing. (**Not tested.**)
   2. **Limit the allowed source addresses on the Service itself** with `spec.loadBalancerSourceRanges`. k3s's built-in load balancer (ServiceLB) honours it, and use inside the cluster through the ClusterIP address is not affected. Put in the address of every admin PC or server that needs the outside port (the example shows one):
      ```bash
      sudo kubectl -n databases patch svc postgres -p '{"spec":{"loadBalancerSourceRanges":["<ADMIN_IP>/32"]}}'
      sudo kubectl -n databases get svc postgres -o jsonpath='{.spec.loadBalancerSourceRanges}{"\n"}'
      ```
      Rollback: `sudo kubectl -n databases patch svc postgres --type=json -p '[{"op":"remove","path":"/spec/loadBalancerSourceRanges"}]'`. (**Not tested.**)
      **Important: the source ranges protect only `<node IP>:5432`.** A LoadBalancer Service also opens a **NodePort** (a port from 30000 to 32767) on the node, and the source ranges do **not** protect it. Show it:
      ```bash
      sudo kubectl -n databases get svc postgres
      ```
      In the PORT(S) column you see `5432:3xxxx/TCP`: the number after the colon is the NodePort. So **the source ranges alone do NOT close the NodePort.** The real fixes are `ClusterIP` (item 5) or a network firewall outside the node. Another option is `allocateLoadBalancerNodePorts: false` on the Service (and removing `spec.ports[0].nodePort`). It only works if ServiceLB does not use the NodePort, and nobody has checked that on this cluster (**Not tested**). First check `sudo kubectl -n databases get svc postgres -o jsonpath='{.spec.externalTrafficPolicy}{"\n"}'`: if it says `Local`, do **not** use this option, because ServiceLB then forwards through the NodePort and the outside port would stop working.
      **Tools on the node itself** that use `172.18.158.21:5432` probably come from the node's own address. If you need them, add that address to the list too (**Not tested**).
      **Why not a plain firewall on the node?** Plain `ufw` INPUT rules probably do **not** stop this traffic: ServiceLB uses a host port, and that traffic is rewritten (DNAT) and passes the FORWARD chain, not INPUT. Turning on `ufw` on a k3s node can also break pod and service traffic.
      Do not turn it on here without a tested plan. A network firewall **outside** the node (the company firewall or a switch rule) is also fine, and it needs no change on the node.
      **If the Service is managed by Helm or an operator**, the patch may be reverted at the next sync. Check first: `sudo kubectl -n databases get svc postgres -o jsonpath='{.metadata.labels}{"\n"}{.metadata.annotations}{"\n"}'`. Signs that something else owns it: a label `app.kubernetes.io/managed-by` (for example `Helm`); a Helm annotation (`meta.helm.sh/release-name`); a Flux label (`kustomize.toolkit.fluxcd.io/name` or `helm.toolkit.fluxcd.io/name`; Azure Arc GitOps uses Flux); an Argo CD annotation (`argocd.argoproj.io/tracking-id`). If you see one, change the setting in the chart values, the Git repository or the operator's resource instead, and tell its owner. Flux and Argo CD may revert the patch at their next sync. Helm reverts it only at the next `helm upgrade`. (**Not tested.**)
   3. **Test it from a PC outside the cluster after any change** (the source ranges, a NetworkPolicy, or the Service type). This is not optional, because the in-cluster tests do not prove the outside path:
      ```bash
      # from an allowed PC (its address is in the list):  expect a connection
      nc -vz 172.18.158.21 5432
      # from a PC whose address is NOT in the list:        expect a timeout or "refused", never "succeeded"
      nc -vz -w 5 172.18.158.21 5432
      # the same PC, the NodePort from the PORT(S) column (for example 31234):
      #   expect a connection while only the source ranges are set (they do not cover it); after ClusterIP or an outside firewall: timeout or "refused"
      nc -vz -w 5 172.18.158.21 <NODEPORT>
      ```
      (On Windows PowerShell: `Test-NetConnection 172.18.158.21 -Port 5432`, `TcpTestSucceeded` must be `True` from the allowed PC and `False` from another. Repeat it with `-Port <NODEPORT>`.)
      If not: if a PC that is NOT in the list still connects to 5432, the source ranges are not applied: check the patch output above and that no tool reverted it. If the NodePort still connects after `ClusterIP`, run `sudo kubectl -n databases get svc postgres` again: PORT(S) must read `5432/TCP` with no `:3xxxx`; if not, remove the `nodePort` value by hand or ask the platform team. If the NodePort already times out before any change, a firewall outside the node may already block it; write that down, it is fine.
      Also check that the service still works: the migration Job and the API pod reach `postgres.databases.svc.cluster.local:5432` as before (section 12.1, `ready: 200`). (**Not tested.**)
   4. **A NetworkPolicy in `databases`** that allows 5432 only from the namespaces that need it (`configuration-test` and the others you find). It is good for pod-to-pod traffic. **Check** that it works for outside traffic: ServiceLB forwards the traffic on the node
      with `iptables`, and kube-router's NetworkPolicy may not filter that traffic reliably. Use the test in item 3: if the outside PC can still connect, the policy does not protect the outside path. (**Not tested.**)
   5. **Final step: change the Service to `ClusterIP`** when you are ready and nobody outside needs it: `sudo kubectl -n databases patch svc postgres -p '{"spec":{"type":"ClusterIP","loadBalancerSourceRanges":null}}'`. This removes the outside port and the NodePort, so it is the strongest fix, and also the one that breaks outside users. The `null` removes `loadBalancerSourceRanges` in the same patch (a ClusterIP Service does not accept it). The NodePort values should be dropped by Kubernetes by itself when the type changes to `ClusterIP`; this is expected for current versions but was not run, so check with `sudo kubectl -n databases get svc postgres` (PORT(S) must read `5432/TCP`, with no `:3xxxx`). Rollback:
      patch it back to `LoadBalancer`. Run the test of item 3 after it, including the NodePort: every outside PC must fail. (**Not tested.**)
   Whatever you do: strong passwords, `scram-sha-256` only, TLS if you can, and never use the `postgres` admin login for an application.

**2. Never reuse the dev secrets.** The dev passwords, the dev client secrets and the dev test-user passwords are placeholders for a PC. They must not appear in test or
production. Production secrets are made new for the production realm ([deploy/README.md](../../deploy/README.md), "Before production"). The test secrets in this guide are new ones too.

**3. TLS.** Use HTTPS for the UI and the API (section 9), with the Let's Encrypt certificate. Without it, tokens, settings and the sign-in code travel in the clear. Keep `privkey.pem` private (permissions 600, never printed, never in git), and renew before the 90 days end (step 9.4). A self-signed certificate trains people to click through warnings.
Add HSTS (a header that tells browsers to always use HTTPS) at the ingress for production (**Not tested**; the UI container does not send it on purpose).

**4. Least privilege for the roles.** Three different logins, so a bug or leak in one part gives only that part's rights. The API cannot change or delete history. The retention job can only delete old history. Only
the migrate Job gets the owner login, and only while it runs; the API pods never get it (check: `sudo kubectl -n configuration-test get deploy configuration-api -o yaml` shows only `ConnectionStrings__Configuration`).
The service accounts of the pods have no Kubernetes API token (`automountServiceAccountToken: false`).

**5. Organization claims stay OFF** in test (and production). See section 10.

**6. Secrets and who can read them.** Keep the Keycloak sync secret read-only in Keycloak (the five `realm-management` view roles, no more). Rotate it if it was ever shown. Limit who may `sudo kubectl get secret` in the namespace. Do not run `sudo kubectl get secret -o yaml` on a shared screen.

**7. Metrics and health are internal.** They answer only on port 9090, which is in no Service and no Ingress. Keep it so.

---

## 17. Production later: what changes

Production follows the same pattern. Create a new overlay `deploy/k8s/overlays/prod` from `overlays/test` (the prod overlay today has the old placeholders and does not include the UI yet). What changes:

| Topic | Test | Production |
|---|---|---|
| Namespace, hosts, realm | `configuration-test`, test hosts, test realm | its own namespace, hosts and realm. Nothing shared |
| Secrets | by hand (`sudo kubectl create secret`) | from Key Vault or your approved secret store (the base `externalsecret.yaml` is written for it), and generated new. **Never** copied from test or dev |
| Database | a role set in the shared test PostgreSQL | its own database (best: its own server), backups scheduled and tested, the service **not** exposed with a LoadBalancer |
| Images | version tag | digest (`sha256:...`) |
| TLS | Let's Encrypt certificate in a Secret, renewed by hand every 90 days | Let's Encrypt or an internal CA, ideally with cert-manager for automatic renewal, HSTS |
| Replicas | API 2, UI 2 | API 3 (as the prod overlay), UI 2 or more, pod anti-affinity by node, PDB for the UI |
| Keycloak | test realm, `configuration-verify` allowed for a check | no `configuration-verify`, no test users with passwords, exact HTTPS redirect URIs ([Keycloak guide](keycloak-guide.md), section 3) |
| Organization claims | OFF | OFF until the evidence in `docs/keycloak/README.md` and the owner's confirmation |
| Monitoring | none | Prometheus scrape of 9090, alerts. **Not built yet** (`deploy/README.md`) |
| NetworkPolicy | ingress only | add rules for the monitoring namespace and limit traffic out of the pods |

---

## 18. Problems and fixes

| What you see | Likely cause and what to do |
|---|---|
| The migrate Job failed | `sudo kubectl -n configuration-test logs job/configuration-migrate`. `Job migrate failed (NpgsqlException)` or `PostgresException`: connection or rights. Test with step 7.6 using the **owner** role. `permission denied for schema public` or `database`: the owner role does not own the database: check step 7.5 (owner column). `permission denied to create extension`: step 7.4 was skipped. Then delete the Job and apply again (section 15) |
| `Job migrate failed ...` names keys | A migration data check. Fix those keys' data (names only are shown) and run again |
| Pod `CreateContainerConfigError` | A Secret or a key is missing. `sudo kubectl -n configuration-test describe pod <pod>`. Redo section 8 |
| Pod `ImagePullBackOff` | Section 4 |
| API pod not ready | `sudo kubectl -n configuration-test logs deploy/configuration-api`. Database not reachable, or the readiness check; `sudo kubectl -n configuration-test describe pod <pod>` shows the failing probe |
| Every API call gives 401 | The issuer or audience is wrong, or the API cannot fetch the keys (DNS, firewall, private CA). Compare `iss` of a token with `Authentication__Authority` character by character. Check the API log |
| Every API call gives 403 | The user or client has no role or scope (Keycloak guide, section 8), or you expected a pair editor while organization claims are off |
| Browser timeout at the front door | NetworkPolicy blocks the ingress controller (the namespace in the policy), or DNS points to the wrong address |
| UI shows "502 The API is not reachable" | `UI_API_UPSTREAM` wrong, API pods not ready, or the NetworkPolicy blocks the UI. Test: `sudo kubectl -n configuration-test logs deploy/configuration-admin-ui` |
| Changes arrive in applications late | The ingress buffers or times out the change stream. Applications still get changes by polling every 5 s. See [deploy/README.md](../../deploy/README.md), "Ingress and SSE". Traefik does not buffer streaming responses by default. **Not tested** |

Useful commands: `sudo kubectl -n configuration-test get events --sort-by=.lastTimestamp`, `sudo kubectl -n configuration-test describe <kind> <name>`, `sudo kubectl -n configuration-test logs <pod> --previous` (the log of the last crashed run).

---

## 19. What was checked, and the "Not tested" list

**Checked (by the platform engineer, on a PC, no cluster):**
- `kubectl kustomize deploy/k8s/overlays/dev`, `.../test` and `.../prod` render with exit code 0 (kubectl v1.36.1, kustomize v5.8.1, on the PC, no sudo). The test render has 15 objects, no ExternalSecret, no leftover placeholder other than the intended placeholders of the overlay.
- The two optional patches of section 9 (remove `tls`, Service `LoadBalancer`) were rendered.
- The role, grant, citext and migration-table queries of sections 7 and 11 were run (read only) on the local dev database (PostgreSQL 16) that was set up the same way, and gave the results shown.
- `kubectl apply --dry-run=client` does **not** work offline: it must ask the cluster which resource kinds exist. It was tried against an address with nothing behind it, and failed with `unable to recognize ... connection refused`. So no client dry run was done.

**Not tested:**
- Everything on a real cluster: apply, the migrate Job, the API, UI and CronJobs running, probes, resource limits, the pod security warnings.
- `sudo kubectl apply -k ... -l '<selector>'` (the staged apply in 11.1 and section 15).
- That the API and UI images exist in a registry (no release tag has been pushed yet), and image pulls from GHCR, a private registry, or `k3s ctr images import`. The `sed` commands that fill in the overlay (step 10.1) were run on a scratch copy only.
- The cluster facts of section 3 were pasted by the owner (marked **From the owner's cluster output**); the commands of steps 3.1 to 3.6 that show them again were not run by the author. Not tested: whether NetworkPolicy is enforced on this cluster, that kubelet probes pass through the policy on port 9090, and that the NetworkPolicy blocks (or does not block) outside traffic to the ServiceLB address of PostgreSQL.
- Storage: the `Retain` patch of the PostgreSQL volume (3.4), a restore after the node's disk is lost, and the `sudo kubectl drain` workarounds on one node (section 15).
- Sharing GHCR packages: setting them to public, linking them to a repository, and the private pull secret (option (a2)) were written from GitHub's documentation and not run.
- Remote `kubectl` from a PC with a copy of `k3s.yaml` (section 0).
- (Later security task for IT, not part of the deploy.) `loadBalancerSourceRanges`, the NodePort check, `allocateLoadBalancerNodePorts: false` and the `ClusterIP` patch on the `postgres` Service, and the outside test (section 16), graceful node shutdown settings (section 15), the Traefik pod-label hardening of the NetworkPolicy and the option E rule (section 13), and the Traefik body-limit Middleware (section 13).
- Traefik with the service: the Ingress objects, TLS, and the long-lived change stream (SSE) through Traefik.
- The Let's Encrypt steps 9.1 to 9.4 (the `openssl` checks, the TLS Secret, the renewal command, Traefik picking up the new Secret, the served-date check), cert-manager, the self-signed fallback, plain HTTP (D), LoadBalancer Service (E). Whether browsers allow the admin UI sign-in over plain HTTP (expected not to).
- A Keycloak with a private CA certificate. (The needed change in the pod is not in the manifests.)
- PostgreSQL steps on **your** server: version, `pg_hba.conf` rules, `\password`, the `postgres` Service name and port, a possible NetworkPolicy in `databases`, a `postgres` login that needs a password.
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
5. `overlays/test`: the image names are now the placeholders `ghcr.io/<GITHUB_OWNER>/botto-config-api` and `...-admin-ui` with the tag `<VERSION>` (the person's name was removed). The placeholder check in step 10.1 finds them.

---

## 20. Open questions for the owner

The owner has answered the questions in the first list. The second list is what is still open. None blocks reading this guide.

**Decided by the owner (no longer open):**
- **Host names:** two names, one for the UI (`config-ui.<DOMAIN>`) and one for the API (`config-api.<DOMAIN>`), both to `172.18.158.21`. The real names will come later.
- **Certificate:** the owner's existing Let's Encrypt certificate (section 9, steps 9.1 to 9.4).
- **Namespace:** `configuration-test`.
- **PostgreSQL Service:** stays a LoadBalancer for now. IT will handle it later.
- **Registry:** GitHub Container Registry, public images (section 4).

**Still open:**

1. **The real domain (`<DOMAIN>`).** You give it later. What happens then: IT creates the two DNS records to `172.18.158.21`, and you fill the names into the overlay (step 10.1) and Keycloak (section 6). Nothing else is needed from you before that.
2. **Which Let's Encrypt files do you have?** Needed for: step 9.1. Choices: (a) one wildcard `*.<DOMAIN>` or one certificate with both names (one Secret); (b) one certificate per name (two Secrets). **I recommend (a)**, it is simpler to renew. Check with the `openssl` command in step 9.1. Also tell me who renews it and how (for example `certbot` on which server), so the renewal step 9.4 can name it.
3. **Make the PostgreSQL volume `Retain`? (before production, with IT).** Today the reclaim policy is `Delete`: deleting the claim deletes the data. **I recommend `Retain` (step 3.4), together with off-node backups.** You will talk to IT later; nothing is done now.
4. **Close the outside PostgreSQL port (before production, for IT).** Today `postgres` listens on `172.18.158.21:5432` for the whole network. This guide does not change it. **I recommend `ClusterIP` once IT knows who uses the outside address** (step 16, item 1). IT decides.
5. **Where do the off-node backups go?** Choices: another server by `scp`, a backup share, object storage. I recommend whatever your company already uses for backups; tell me which and I will write the exact command. Needed for: step 14.1.
