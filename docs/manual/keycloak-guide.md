# Configuration Service: Keycloak guide

For: Keycloak administrators who are not experts in this code base.

Other manuals: [start page](README.md) | [service manual](service-manual.md) | [admin UI manual](admin-ui-manual.md) |
[client manual](client-manual.md)

## Contents

1. [What you will set up, and why](#1-what-you-will-set-up-and-why)
2. [The names used in this guide](#2-the-names-used-in-this-guide)
3. [What is for dev only, and what must differ in test and production](#3-what-is-for-dev-only-and-what-must-differ-in-test-and-production)
4. [Part A: configure an existing realm](#4-part-a-configure-an-existing-realm)
5. [Part B: create a new realm from scratch](#5-part-b-create-a-new-realm-from-scratch)
6. [Token lifetimes that matter](#6-token-lifetimes-that-matter)
7. [How to check the result: verify-tokens.ps1](#7-how-to-check-the-result-verify-tokensps1)
8. [Common mistakes seen so far](#8-common-mistakes-seen-so-far)
9. [Known limits](#9-known-limits)
10. [What was checked and what was not](#10-what-was-checked-and-what-was-not)

Words with a special meaning are explained the first time they appear.

Keycloak version: **26.8.2**. The service has been tried only on this version. Other versions may name menus differently or behave differently.

Placeholders used here: `<keycloak-host>` is the address of your Keycloak. `<realm>` is the realm name. `<acme-org-id>` is the id of an
organization. `<secret>` is a secret that Keycloak made for you. This guide never contains a real secret, token, password or host.

---

## 1. What you will set up, and why

Configuration Service does not store passwords or users. It asks Keycloak (your sign-in system) who is calling. Each call carries an
**access token**. A token is a short text that Keycloak signs. It says who the caller is, which clients and roles the caller has, and how
long it is valid. The service checks the signature, the issuer (which realm made it), the audience (who the token is meant for) and the
scope. It then reads the roles.

Four kinds of caller exist ([service manual](service-manual.md), section 3):

| Caller | Signs in as | Gets its rights from |
|---|---|---|
| Administrator | A person, in the admin UI | The client role `platform-admin` on the client `configuration-api` |
| Pair editor | A person, in the admin UI | The client role `configuration-editor`, given through a group inside a Keycloak organization. **Needs the dev-only switch; see section 3.** |
| Shared editor | A person, in the admin UI | A role that an administrator names in a shared grant (the example is `shared-editors` / `global-config-editor`) |
| Consumer | An application (a service account) | Its client id. One client per pair of application and tenant |

What you create in Keycloak:

- A realm with **Organizations** turned on. One organization is one tenant (a customer or a unit of your company).
- Clients: the API audience, the admin UI, the registry sync, the logical application, and one consumer client per pair.
- Roles, client scopes, and users for testing.

The service reads tenants and applications from Keycloak with the **registry sync**. This is a small job that signs in as the registry-sync
client and lists clients and organizations through the Keycloak Admin REST API (the programming interface of Keycloak itself). It needs the
attributes and roles described below.

---

## 2. The names used in this guide

These names are the defaults. They are settings of the service, not fixed in code, so a different name is possible if the
service is set to match ([service manual](service-manual.md), section 4.1). **Whether these names are final for test and production is
not confirmed** (see "Q11" below).

| Name | What it is | Where it lives |
|---|---|---|
| `configuration-api` | The **audience client**. A token for the service must name it in `aud`. It also holds the role `platform-admin`. It is also the name of a **client scope** that adds the audience and the scope value. | Client, role holder, client scope |
| `platform-admin` | Client role on `configuration-api`. Administrators only. | Role |
| `billing` | A **logical application** client. It stands for the program `billing`. It carries the attribute `configuration.application = true` and the role `configuration-editor`. | Client |
| `configuration-editor` | Client role on `billing`. The pair editor right. Given through a group inside an organization. | Role |
| `configuration-admin-ui` | The admin UI. A **public client** (it has no secret; the browser signs in with PKCE). | Client |
| `configuration-registry-sync` | The client that the registry sync job uses. A service account. | Client |
| `billing-acme` | A **consumer client**: the service account of the pair billing/acme. | Client |
| `configuration-verify` | **Test only.** Lets the check script ask for tokens with a user name and password. | Client |
| `shared-editors` with role `global-config-editor` | An example of a role that a shared grant can name. | Client, role |
| `organization` | The built-in client scope that puts the organization claim into tokens. | Client scope |
| `roles` | The built-in client scope that puts `realm_access` and `resource_access` into tokens. | Client scope |
| `kc-admin-api` | The built-in client scope that Keycloak 26.8 needs on any client that calls the Admin REST API. | Client scope |
| `acme`, `beta` | Example organizations (tenants), by **alias** (the short name). | Organization |
| `admin-user`, `editor-acme`, `editor-both`, `shared-user` | Test users for dev. | User |

**Realm names.** There are two realms in the project documents. `configuration-dev` is the realm of local development. It is the default of
`scripts/run-local-checks.ps1`, of `web/admin-ui/public/config.example.json` and of `DEV_KEYCLOAK_AUTHORITY` in the local `.env`.
`configuration-test` is the name written in `docs/keycloak/realm-fixture.json` and in the older step list of `docs/keycloak/README.md`.
It is also the default of `verify-tokens.ps1 -Realm`. The fixture is a file of example settings and its name stays `configuration-test` on purpose. If you follow this guide for dev, **use `configuration-dev` wherever the fixture says
`configuration-test`**. The name of the production realm is not decided (not confirmed).

**Q11.** "Q11" is an open owner question in `docs/decisions/ADR-0002-identity-and-authorization.md` (an ADR is an "architecture decision record", a short note of what was decided and why; they are in [docs/decisions](../decisions)): the owner must confirm the role and
scope names (`platform-admin`, `configuration-editor`, `configuration-api`) against real tokens of the test realm. It stays open.
Until it is closed, treat these names as **not confirmed for test and production**. (The admin UI documents also have a "Q11"; that one is
about registry screens and is closed. It is a different question.)

---

## 3. What is for dev only, and what must differ in test and production

| Item | Dev (`configuration-dev`) | Test and production |
|---|---|---|
| Client `configuration-verify` (password login for the check script) | Allowed | **Never create it in production.** In test only for the check, then remove it if you can (not confirmed what the owner wants). |
| Test users with passwords (`admin-user`, `editor-acme`, ...) | Allowed. Keep the passwords out of the repository. | Real people through your normal identity process. The role assignment follows the owner's access process (not confirmed). |
| Redirect URI `http://localhost:4200/*` (HTTP, wildcard) | Allowed | Exact HTTPS addresses of the admin UI of that environment. No wildcard host. |
| Switch "organization claims" (pair editors get rights from the organization in the token) | **ON only for a run, OFF at the end.** Approved for dev only on 2026-12-03. | **OFF.** Pair editors get no access while it is off. This is by design. Turning it on needs real-token evidence and the owner's answer to Q11. Not confirmed. |
| Access token lifetime | 5 minutes | 5 minutes maximum (owner decision Q12) |
| Client secrets | Kept in the local, git-ignored file `.env.secrets.ps1` | Kept in Azure Key Vault or the approved secret store. Never in the repository. Rotate the dev secrets before production. |
| Realm name | `configuration-dev` | `configuration-test`: proposed, not confirmed. Production name: not decided. |
| Role and scope names | Defaults above | Not confirmed (Q11) |
| Fixture ids `1111...` and `2222...`, domains `acme.example`, `beta.example` | Fake placeholders | Use the real organization ids of that realm |
| Role `platform-admin` given directly to a user for convenience | Allowed | Per the owner's access process. Never to a group inside an organization. |
| The example role `shared-editors` / `global-config-editor` | Example only | Real shared roles are chosen by the owner |

Never put `platform-admin` on a group inside an organization. The service ignores an administrator role that it finds only inside
organization data. It is a deliberate safety rule.

---

## 4. Part A: configure an existing realm

Use this when the realm already exists and has users. You add what Configuration Service needs. You change nothing that is already there.

**Who:** a Keycloak administrator of the realm. **Where:** the Keycloak admin console, at `https://<keycloak-host>/admin/` (the exact path
may contain a context path such as `/auth`), with the realm chosen in the realm list at the top left.

All menu and field names below follow the Keycloak 26 admin console. **Not tested:** the Keycloak admin console was not opened for this guide, so
wording that is not already in the repository documents may differ a little on your server. If a label differs, look for the one
with the same meaning.

### A1. Turn on Organizations and set the token lifetime

1. **Realm settings**, tab **General**: switch **Organizations** On. Save.
2. **Realm settings**, tab **Tokens**: set **Access Token Lifespan** to 5 minutes. Save. (You can also set it per client; see section 6.)

### A2. Create the organizations (one per tenant)

1. Menu **Organizations**, button **Create organization**.
2. Fill in **Name** (for example `Acme`) and **Alias** (for example `acme`). The alias is the short name that appears in tokens.
   **Domains** may stay empty or hold a placeholder domain. Save.
3. Do the same for each tenant (for example `Beta`, alias `beta`).
4. **Write down the id of each organization.** It is a GUID (a long id such as `<acme-org-id>`). Where to find it: open the organization;
   the id is in the address bar of the browser (`.../organizations/<acme-org-id>/settings`). Keycloak makes this id itself. You cannot
   choose it, and an import file cannot set it (see section 8).

### A3. Create the client scope `configuration-api`

This scope adds the audience and the scope value to tokens.

1. Menu **Client scopes**, button **Create client scope**.
2. **Name**: `configuration-api`. **Type**: None. **Protocol**: OpenID Connect. **Include in token scope**: On. Save.
3. Open the new scope, tab **Mappers**, **Configure a new mapper**, choose **Audience**.
4. **Name**: `configuration-api-audience`. **Included Client Audience**: `configuration-api` (the client must exist; see A4. If the list does
   not offer it yet, create the client first). **Add to access token**: On. **Add to ID token**: Off. Save.

### A4. Create the client `configuration-api` (the audience) and its role

1. Menu **Clients**, button **Create client**.
2. Step "General settings": **Client type** `OpenID Connect`, **Client ID** `configuration-api`, **Name** `Configuration API (audience)`. Next.
3. Step "Capability config": **Client authentication** On. Turn **Standard flow**, **Direct access grants** and **Service accounts roles** Off. Next, then Save.
   Nobody signs in with this client. It only names the audience and holds a role. The fixture marks it "bearer-only". The Keycloak 26
   console no longer offers "bearer-only" as a choice, so this guide uses a client with no flows. (**Not tested** in this guide.)
4. Open the client, tab **Roles**, **Create role**: **Role name** `platform-admin`. Description: "Platform administrator". Save.

### A5. Create the logical application client and its role

1. **Clients**, **Create client**: Client ID `billing`, Name `Billing (logical application)`. Same capability settings as A4 (no flows).
2. Tab **Attributes** or **Advanced** (the console shows custom attributes on one of them; **not tested** which on 26.8.2): add the attribute
   `configuration.application` with the value `true`. The registry sync lists only clients that carry this marker. Save.
3. Tab **Roles**, **Create role**: `configuration-editor`. Save.

Repeat A5 for every logical application. The attribute name and value must be exactly as written.

### A6. Create the admin UI client `configuration-admin-ui`

The admin UI is a web page, so it cannot keep a secret. It is a **public client** and uses **PKCE** (a code exchange that is safe without
a secret; the method is `S256`).

1. **Clients**, **Create client**. Step "General settings": Client ID `configuration-admin-ui`, Name `Admin UI`. Next.
2. Step "Capability config": **Client authentication** Off. **Standard flow** On. **Direct access grants** Off. **Implicit flow** Off.
   **Service accounts roles** Off. If you see **PKCE Method** on this step, choose `S256`. Next.
3. Step "Login settings", for dev:

   | Field | Dev value | Test and production |
   |---|---|---|
   | Valid redirect URIs | `http://localhost:4200/*` | The exact HTTPS address of the admin UI, for example `https://<admin-ui-host>/*` (or the exact page). Not confirmed which path pattern the owner wants. |
   | Valid post logout redirect URIs | `http://localhost:4200/*` | The same exact HTTPS address |
   | Web origins | `http://localhost:4200` | `https://<admin-ui-host>` |

   Save. If the wizard does not show some of these fields, set them in the client **Settings** tab, sections **Access settings** and **Logout settings**.
4. Tab **Advanced**, section **Advanced settings**: **Proof Key for Code Exchange Code Challenge Method** `S256`. **Access Token Lifespan** 5 minutes. Save.
   (**Not tested:** the exact position of these two fields on 26.8.2.)
5. Tab **Client scopes**, **Add client scope**: add `configuration-api` as **Default**. Add `organization` as **Optional**.
   Check that the scope `roles` is in the list as **Default** (see section 8, "the missing roles scope"). Do not remove the built-in scopes.

The admin UI port is fixed to 4200 in dev. The redirect URI must match it.

### A7. Create the registry-sync client `configuration-registry-sync`

This client is for the registry sync job only. It must be read-only.

1. **Clients**, **Create client**: Client ID `configuration-registry-sync`, Name `Registry sync (read-only service account)`.
2. Capability config: **Client authentication** On. **Standard flow** Off. **Direct access grants** Off. **Service accounts roles** On. Save.
3. Tab **Credentials**: the client secret appears (**Client Secret**). Copy it into your secret store. The sync job reads it as
   `KeycloakSync__ClientSecret`. Never paste it into a document or a chat. To make a new one, use **Regenerate**.
4. Tab **Service accounts roles**, button **Assign role**. In the dialog choose the filter **Filter by clients** and pick these
   roles of the client `realm-management`:
   `view-clients`, `view-realm`, `query-clients`, `view-organizations`, `query-organizations`. Assign.
   They give read access only. `view-organizations` and `query-organizations` exist on Keycloak 26 (the exact role list on your server: **not tested**).
5. Tab **Client scopes**, **Add client scope**: choose **`kc-admin-api`**, and add it as **Default**. **This step is required on Keycloak 26.8.**
   Without it, every call to the Admin REST API returns `401`, even when the roles are right (section 8).
6. Request a fresh token after this change. Old tokens keep the old scopes.

### A8. Create one consumer client per pair

Do this for every pair of application and tenant. Example: application `billing`, tenant `acme`, client `billing-acme`.

1. **Clients**, **Create client**: Client ID `billing-acme`, Name `Billing / Acme consumer`.
2. Capability config: **Client authentication** On. **Standard flow** Off. **Service accounts roles** On. Save.
3. Only for a client that was made by an **import**: open the **Settings** tab, turn **Service accounts roles** Off, Save, then On, Save (see section 8, mistake 3, "the service account toggle"). For a client made by hand, as in step 2, switching **Service accounts roles** On once is enough. Skip this step.
4. Add two attributes (tab **Attributes** or **Advanced**; **not tested** which one on 26.8.2):

   | Attribute | Value |
   |---|---|
   | `configuration.application-client-id` | `billing` (the client id of the logical application) |
   | `configuration.organization-id` | `<acme-org-id>`, the **real** id of the organization from step A2 |

5. Tab **Client scopes**: `configuration-api` must be **Default**. Keep the built-in default scopes (`roles`, `profile`, `basic`, ...).
6. Tab **Credentials**: copy the client secret to your secret store. The application receives it as `ConfigurationService__ClientSecret`.
7. Give the consumer only this. Do not give it roles from `realm-management` or `platform-admin`.

The registry sync reads these two attributes. If the organization id is wrong, the application can reach the service but gets "access denied".

### A9. Roles and groups for people

1. **Administrators:** Menu **Users**, open the user, tab **Role mapping**, button **Assign role**, filter **Filter by clients**, choose
   `configuration-api platform-admin`, Assign. Do this on the **user**. Never on a group in an organization.
2. **Pair editors** (needs the dev switch; see section 3): Menu **Organizations**, open `acme`, tab **Groups** (organization groups exist on 26.8;
   **not tested** on your server). Create the group `billing-editors`. Open the group, tab **Role mapping**, **Assign role**, filter by clients,
   choose `billing configuration-editor`. Then tab **Members**: add the editors who may edit the pair values of `acme`.
   Add each editor to the organization first (organization tab **Members**).
3. **Shared editors:** give the role directly to the user (**Users**, user, **Role mapping**). Which role counts is decided by an administrator in
   the admin UI, in a shared grant (type, client id, role name). The example is client `shared-editors`, role `global-config-editor`. Create that client
   (no flows) and role first if you want to try it.

### A10. Put the organization claim into tokens

Only needed for pair editors.

1. Menu **Client scopes**, open `organization`, tab **Mappers**.
2. Keep the mapper **Organization Membership** (claim name `organization`). Its option **Add organization id** must be On, and **Add to access token** On.
3. Add the mapper **Organization Group Membership** (**Configure a new mapper**, choose it). Turn On **Add to access token** and **Add group role mappings**.
   Mapper names can differ between 26.x builds. Check them on your server (**not tested**).
4. The admin UI gets the scope as Optional. The admin UI asks for it when people sign in (`organization:*` means all memberships; see `docs/keycloak/README.md` checklist item 3).

### A11. Test users (dev only)

See section 5, step B8. In an existing realm, create these users only in the dev realm.

### A12. Check

Go to [section 7](#7-how-to-check-the-result-verify-tokensps1).

---

## 5. Part B: create a new realm from scratch

Use this for a new, empty Keycloak (dev or a disposable test realm). **Do not do this in production.** The realm file is for test data. It has no secrets.

The prepared file is `docs/keycloak/realm-fixture.json`. It describes realm `configuration-test`: 3 client roles, 2 client scopes, 7 clients,
2 organizations and 5 users (four people and the service account user `service-account-configuration-registry-sync`). It holds no secret.

### B0. Choose how to load the file

| Route | Use it? | Why |
|---|---|---|
| **A: create the realm by hand, then partial import** | **Recommended** | You keep the built-in client scopes. The fixture can then name `configuration-dev` without editing the file. |
| B: full import (`kc.sh import --file realm-fixture.json` with the server stopped) | Only for a scripted rebuild | The file lists `clientScopes`, so Keycloak may create **only** those two scopes and leave out the built-in ones. The `roles` scope then is missing and role checks fail. Not tested here. |

The rest of this part follows route A.

### B1. Create the realm

1. In the realm list (top left), button **Create realm**.
2. **Realm name**: `configuration-dev` for development (use `configuration-test` for a test realm). **Enabled** On. Create.
   The fixture file says `configuration-test` inside it. The partial import in B4 does not use the realm name, so the file works for either realm.
3. Do steps A1 and A2: turn **Organizations** On, set **Access Token Lifespan** to 5 minutes, create the organizations `acme` and `beta`.
   **Write down the real id of `acme`.** The fixture ids (`11111111-...`) are fakes; the console makes its own.

### B2. Create the client scopes (before the import)

The fixture clients name the scope `configuration-api`. The partial import cannot create client scopes, so make it first.

1. Do step A3 (client scope `configuration-api` with its Audience mapper). If the audience client is not in the list yet, type the id, or do B3 first and come back.
2. Open **Client scopes**, `organization`. It should exist in a new realm. Do step A10 on it.
3. Check that the built-in scope `roles` exists. It makes the claims `realm_access` and `resource_access`.

### B3. Partial import of roles, clients and users

1. **Realm settings**, button **Action** (top right), **Partial import**.
2. Choose the file `docs/keycloak/realm-fixture.json`. A list appears with what the file holds.
3. Tick **Clients**, **Roles** and **Users**. Leave the others off. **If a resource already exists**: `Skip` is fine for a first run.
4. Import. Expected: 7 clients (`configuration-api`, `billing`, `configuration-admin-ui`, `configuration-verify`, `billing-acme`,
   `configuration-registry-sync`, `shared-editors`), 3 client roles, 5 users (the fifth is the service account user `service-account-configuration-registry-sync`).
5. If the import complains about a missing client scope, create it (B2) and import again.

What a partial import does **not** do (section 8):

- It does not import organizations or client scopes.
- It does not create the service account of a client. Do B5.
- It does not import organization groups or their roles.
- It does not set passwords.
- It sets only the scopes that the file names. Check B6.

### B4. Fix the organization id of `billing-acme`

The file holds a fake organization id. Use the real one.

1. Open **Clients**, `billing-acme`, find the attribute `configuration.organization-id` and set it to `<acme-org-id>`.
2. Or edit `docs/keycloak/billing-acme-import.json` (replace `REPLACE-WITH-REAL-ACME-ORG-ID` with the real id) and partial-import it with
   **If a resource already exists**: `Overwrite`, only **Clients**. Do not commit the edited file with a real id unless the owner wants that.

### B5. Re-create the service accounts

For both `billing-acme` and `configuration-registry-sync`:

1. **Clients**, open the client, tab **Settings**. Switch **Service accounts roles** Off. Save. Switch it On. Save.
2. Without this, the token request fails with `The associated service account for the client does not exist`.

### B6. Check the scopes and the secrets of each client

1. For each of the 7 clients, tab **Client scopes**. Compare with this table. Add anything that is missing.

   | Client | Default scopes it needs | Optional |
   |---|---|---|
   | `configuration-admin-ui` | `configuration-api`, `roles`, `profile`, `basic`, `web-origins` | `organization` |
   | `billing-acme` | `configuration-api`, `roles`, `basic` | none |
   | `configuration-registry-sync` | `roles`, `profile`, `basic`, **`kc-admin-api`** | none |
   | `configuration-verify` (dev and test only) | `configuration-api`, `organization`, `roles`, `profile` | none |

   The fixture lists `defaultClientScopes` for each client. The registry-sync entry now lists `roles` and `kc-admin-api`. Whether a partial import applies these lists
   to a new client is **not confirmed**: after import, check the real list and add what is missing.
2. **`billing-acme`**: tab **Credentials**, copy the client secret to your secret store. Check the two attributes.
3. **`configuration-registry-sync`**: tab **Credentials**, copy the secret. Tab **Service accounts roles**, **Assign role**, **Filter by clients**: the fixture lists
   `view-clients`, `view-realm`, `query-clients`, `view-organizations` and `query-organizations`. Service accounts are not created by a partial import (B5), so
   check that the re-created service account really has all five, and add what is missing. Do A7 step 5 (`kc-admin-api`) if the scope is not there.
4. **`configuration-admin-ui`**: tab **Settings**: check that **Valid post logout redirect URIs** shows `http://localhost:4200/*` (the fixture sets it in the client attribute
   `post.logout.redirect.uris`). If it is empty, add it (section 8, mistake 7).
5. **`configuration-verify`** and `configuration-admin-ui`: the fixture sets **Access Token Lifespan** to 300 seconds. Keep it.

### B7. Roles and groups

Do step A9. In the fixture, `admin-user` already has `platform-admin` and `shared-user` already has `global-config-editor`. The group
`billing-editors` in `acme` is **not** in the file. Create it and add `editor-acme` and `editor-both` to it. Make `editor-both` a member of
`beta` with **no** group and no role. This shows that roles are read per organization.

### B8. Users for dev testing

The file creates the four people `admin-user`, `editor-acme`, `editor-both` and `shared-user`. It has no passwords. (Its fifth user is the service account `service-account-configuration-registry-sync`. That one has no password and needs none.)

1. Menu **Users**, open the user, tab **Credentials**, button **Set password**. Type a password you make up. **Temporary** Off. Save.
   Keep the passwords in your local secret file. Never in the repository.
2. Leave **Required user actions** empty. Keycloak would otherwise ask for a profile update, and the check script cannot do that.
   The fixture sets first and last names for this reason.
3. Organization membership: menu **Organizations**, `acme`, tab **Members**, add `editor-acme` and `editor-both`. For `beta`, add `editor-both`.
   `admin-user` and `shared-user` need no organization.

| User | Needs | Roles it should show |
|---|---|---|
| `admin-user` | password | `configuration-api` / `platform-admin` (direct) |
| `editor-acme` | password; member of `acme` and of its group `billing-editors` | `billing` / `configuration-editor` inside `acme` |
| `editor-both` | password; member of `acme` (with the group) and `beta` (no group) | role in `acme` only |
| `shared-user` | password | `shared-editors` / `global-config-editor` (direct) |

### B9. Check

Go to [section 7](#7-how-to-check-the-result-verify-tokensps1).

---

## 6. Token lifetimes that matter

| Lifetime | Where | Value | Why |
|---|---|---|---|
| Access Token Lifespan of the realm | **Realm settings**, tab **Tokens** | 5 minutes (300 s) | A removed role or a disabled account stays valid until the token ends. The owner decided on 5 minutes at most (Q12) for the UI and the consumers. |
| Access Token Lifespan of a client | Client, tab **Advanced**, **Advanced settings** | 5 minutes. The fixture sets it for the UI, the verify client, `billing-acme` and the sync client. | Overrides the realm value for that client. |
| SSO Session Idle / Max | **Realm settings**, tab **Sessions** | Keycloak defaults. Not specified by the project (not confirmed). | The admin UI renews its token before it ends (keycloak-js). A very short session makes people sign in again often. |

The check script fails when a token lives longer than 300 seconds (`lifetime <= 300 s`).

A consumer application renews its token by itself when it needs a new one. Do not make the access token longer to "fix" an outage.

---

## 7. How to check the result: verify-tokens.ps1

The script `docs/keycloak/verify-tokens.ps1` asks Keycloak for real tokens, looks at their **shape** (which claims exist and which roles are
where), and prints PASS, FAIL or SKIP per check. It never prints a token or a password. It writes a file that lists only claim names and types.

**Who:** you, or the owner of the secrets. **Where:** PowerShell, in the repository folder. It uses Windows PowerShell 5.1 or PowerShell 7.

### What it needs

- The client `configuration-verify` (test and dev only). It uses it to get a token for a user.
- The five secrets as environment variables of your shell. If one is missing, you get one SKIP row for that token, and the other checks of that token are left out. The total is then below 27. SKIP is not PASS.

| Variable | Holds |
|---|---|
| `VERIFY_ADMIN_PASSWORD` | the password of `admin-user` |
| `VERIFY_EDITOR_ACME_PASSWORD` | the password of `editor-acme` |
| `VERIFY_EDITOR_BOTH_PASSWORD` | the password of `editor-both` |
| `VERIFY_SHARED_PASSWORD` | the password of `shared-user` |
| `VERIFY_SERVICE_ACCOUNT_SECRET` | the client secret of `billing-acme` |

In this repository the owner keeps them in the git-ignored file `.env.secrets.ps1`. Load it with a dot and a space (this prints nothing):

```powershell
. .\.env.secrets.ps1
```

If you do not have the file, set the variables for this window only. Do not echo them. Close the window afterwards.

### The command

```powershell
New-Item -ItemType Directory -Force local-results | Out-Null   # git-ignored folder; needed once
./docs/keycloak/verify-tokens.ps1 -BaseUrl https://<keycloak-host>/auth -Realm configuration-dev -EvidenceFile ./local-results/ac6-evidence.json
```

- `-BaseUrl` is the Keycloak address **without** `/realms/...`. If your Keycloak has a context path such as `/auth`, include it (the
  dev Keycloak has one). The script builds `<BaseUrl>/realms/<Realm>`.
- `-Realm` defaults to `configuration-test`. **For dev always give `-Realm configuration-dev`.** Without it you ask the wrong realm.
- `-EvidenceFile` is where the claim shapes are written. Its default is `./ac6-evidence.json`, which lands in the folder you run the script from (the repository root). It is git-ignored there too, but it is tidier to pass `-EvidenceFile ./local-results/ac6-evidence.json`: the folder `local-results/` is git-ignored. It is a local file. Do not commit it.
- Other options (`-Audience`, `-Scope`, `-AdminRole`, `-EditorRole`, `-ApplicationClient`, `-AcmeAlias`, `-BetaAlias`,
  `-ServiceAccountClient`, `-VerifyClient`) are for different names. The defaults are the names of this guide.

`scripts/run-local-checks.ps1` runs this same script as one of its steps, with `-Realm configuration-dev`. Use `-SkipNewman` there to skip the longer API test run.
It also starts the API and runs the registry sync, so use the script directly when you only want to check Keycloak.

### What the output means

The script prints one table, then one line. This is a real run on the dev realm (host replaced; the table is shortened where the
console cut the text; the result values are as printed):

```
Check                                                                                 Result Detail
-----                                                                                 ------ ------
admin issuer                                                                          PASS   iss=https://<keycloak-host>/auth/realms/configuration-dev
admin audience contains configuration-api                                             PASS
admin scope contains configuration-api                                                PASS
admin lifetime <= 300 s                                                               PASS   lifetime=300
admin has client role platform-admin on configuration-api (top-level resource_access) PASS
admin role is NOT reachable through organization groups                               PASS
editor-acme issuer                                                                    PASS   ...
...
organization.acme.resource_access.billing.roles contains configuration-editor         PASS   proposed nested mapping ...
no top-level (flattened) editor role                                                  PASS   ...
nested role still present after refresh                                               PASS
...
no sid (no human session)                                                             PASS   ...
no organization claim                                                                 PASS

PASS=27 FAIL=0 SKIP=0. Evidence (shapes only): ./local-results/ac6-evidence.json
```

Result on 2026-12-06 against `configuration-dev`: **PASS=27 FAIL=0 SKIP=0**. A complete, healthy run shows 27 checks and no FAIL or SKIP.

| Result | Meaning | What to do |
|---|---|---|
| PASS | The token has the expected shape. | Nothing. |
| FAIL | The token is different from what the service expects. The script ends with exit code 1. | Read the check name (table below). Fix Keycloak. Do not loosen the check. |
| SKIP | A secret variable was not set, so that token was not checked. | Set the variable and run again. A run with SKIP is not a full check. |
| An error like `(400) Bad Request` or `(401) Unauthorized` and no table | Wrong password or secret, a disabled user or client, the `configuration-verify` client missing or without **Direct access grants**, or "Required user actions" still set on the user. | Fix the user or the client. |

What the checks mean and where to look when they FAIL:

| Check (shortened) | If it FAILs |
|---|---|
| `... issuer` | The token came from another realm or address. Check `-BaseUrl` and `-Realm`. The service refuses a token from another realm. |
| `... audience contains configuration-api` | The client scope `configuration-api` or its Audience mapper is missing on the client (A3, A6, A8). |
| `... scope contains configuration-api` | The scope is not a default scope of the client, or **Include in token scope** is Off. |
| `... lifetime <= 300 s` | Access Token Lifespan is too long (section 6). |
| `admin has client role platform-admin ...` | The role is not on the user directly, or the `roles` scope is missing from `configuration-verify` (section 8). |
| `admin role is NOT reachable through organization groups` | `platform-admin` is mapped to a group in an organization. Remove it from the group. |
| `organization claim is an object keyed by alias`, `organization.<alias>.id is a GUID` | The `organization` scope or its Organization Membership mapper is missing, or **Add organization id** is Off (A10). |
| `organization.acme.resource_access.billing.roles contains configuration-editor` | The group has no role, the user is not in the group, or the Organization Group Membership mapper is missing (A9, A10). |
| `no top-level (flattened) editor role` | The editor role also shows at top level. The service ignores it, so this is an observation to report, not a break. |
| `no organization entry for beta`, `no role in Beta` | `editor-acme` is also a member of `beta`, or `editor-both` has a role in `beta`. |
| `nested role still present after refresh` | The role is lost on refresh. Report it (Keycloak issue #52764). |
| `shared role at top-level resource_access.shared-editors.roles` | `shared-user` has not got the role, or the `roles` scope is missing. |
| `azp (or client_id) equals the pair client` | The token is not from `billing-acme`. Check the client id. |
| `no sid (no human session)` | The consumer token has a session id. The service would take it for a person. Report it. |
| `no organization claim` (service account) | The `organization` scope is a default scope of the consumer. Remove it. |

The script checks tokens only. It does **not** check the registry sync client or its `kc-admin-api` scope, the post logout redirect URI,
the redirect URIs, or the client attributes. Check those with the steps below.

### Check the registry sync client (not covered by the script)

The simplest test is to run the registry sync once and read its last line ([service manual](service-manual.md), section 6.9; the command is in the
[start page](README.md), Step 2). A good result looks like `Registry sync finished: ran=True succeeded=True tenants=2 applications=1 serviceAccounts=1 ...`.
If it fails with a Keycloak 401, look at the `kc-admin-api` scope (section 8). If it fails with `source_unavailable`, look at the `realm-management` roles.

### Check the admin UI sign-in and sign-out (not covered by the script)

Open the admin UI (dev: http://localhost:4200), sign in as `admin-user`, then sign out. Sign-in shows the **Settings** page. If sign-out ends on a Keycloak
error page "Invalid parameter: redirect_uri", the post logout redirect URI is missing (section 8). Sign-in and sign-out (with the post logout redirect URI) were checked in a real browser by QA on 2026-12-06 (see the [admin UI manual](admin-ui-manual.md), section 18).

---

## 8. Common mistakes seen so far

Each item says what you see, why, and the fix.

### 1. The `roles` client scope is missing on a client

- **What you see:** a token from that client has no `resource_access` (and no `realm_access`). The Keycloak admin API answers 401/403, or the service says the
  user has no role. In the registry sync this shows as `source_unavailable`.
- **Why:** the `roles` scope is the built-in client scope that puts the roles into the token. A client created from an import file gets only the scopes the file names.
  The fixture lists `defaultClientScopes` for each client, and for `configuration-registry-sync` it names `roles` and `kc-admin-api`. The mistake still happens when you configure a realm by hand. Full import (route B) may also create only the two
  custom scopes and leave the built-in ones out. Whether a partial import removes the built-in defaults of a new client: **not confirmed**. Check every client.
- **Fix:** client, tab **Client scopes**, **Add client scope**, `roles`, **Default**. Request a fresh token. Check the realm has the scope: menu **Client scopes**.

### 2. `kc-admin-api` is missing on the registry-sync client

- **What you see:** the sync fails. A call to `https://<keycloak-host>/auth/admin/realms/<realm>/organizations` answers a bare `401 {"error":"HTTP 401 Unauthorized"}`.
  The server log shows nothing useful. The roles look right and the token request works.
- **Why:** Keycloak 26.8.2 wants Admin REST API tokens to carry the built-in client scope `kc-admin-api` and its audience. The `realm-management` roles alone are not enough.
- **Fix:** client `configuration-registry-sync`, tab **Client scopes**, **Add client scope**, `kc-admin-api`, **Default**. Request a new token. Its `scope` should include
  `kc-admin-api`, and its `aud` should include `realm-management`. Do **not** add your own Audience mapper and do not switch off the audience check.
  This applies to every client that calls the Admin REST API. It does not apply to consumer clients or to people.

### 3. The service account toggle

- **What you see:** `The associated service account for the client does not exist` when you ask for a token with client credentials.
- **Why:** a client made by an import has **Service accounts roles** set, but Keycloak has not created the service-account user.
- **Fix:** client, tab **Settings**: **Service accounts roles** Off, Save, On, Save. Then assign the roles again (the sync client needs its `realm-management` roles; the
  user `service-account-<client-id>` is the one to check, menu **Users**).

### 4. Organization ids

- **What you see:** an application with the right secret gets "access denied" (`AccessDenied`), or a tenant is missing in the registry.
- **Why:** the attribute `configuration.organization-id` of a consumer client must equal the **real** id of the organization. The ids in the fixture
  (`11111111-...`, `22222222-...`) are fakes. Keycloak makes its own ids when you create an organization, and you cannot choose them. A typo is not found by Keycloak.
- **Fix:** open the organization, copy the id from the address bar, and put it in the attribute of the consumer client. Do it again in every realm and environment.
  The id also appears in a person's token: `organization.<alias>.id`.

### 5. The limits of a partial import

A partial import (**Realm settings**, **Action**, **Partial import**) takes only part of the file:

- It does **not** import organizations, client scopes, organization groups, organization members or passwords.
- It does **not** create the service-account user of a client (mistake 3).
- It sets exactly the scopes the file lists (mistake 1).
- The fixture has the fake organization ids (mistake 4).
- With **If a resource already exists** set to `Skip`, a second import changes nothing. To change a client, use `Overwrite`, and only for the part you mean (the file `billing-acme-import.json` is made for that).
- Nothing in the import checks that the names fit together. Run the check script (section 7) after every import.

### 6. The realm name: `configuration-dev` and `configuration-test`

- **What you see:** `verify-tokens.ps1` asks for tokens, and every check fails, or the token request fails with "realm not found". Or the UI says the realm is unknown.
- **Why:** the fixture and the script default to `configuration-test`. Local development uses `configuration-dev`.
- **Fix:** pass `-Realm configuration-dev` to the script. Make sure `DEV_KEYCLOAK_AUTHORITY` in `.env` ends with `/realms/configuration-dev`, and the same realm is in
  `web/admin-ui/public/config.json`. The API must use the same realm as the people, because it refuses a token from another issuer.

### 7. The post logout redirect URI is missing

- **What you see:** sign-in works. Sign-out ends on a Keycloak error page about an invalid redirect URI.
- **Why:** the admin UI sends the user back to itself after sign-out. Keycloak allows that only for addresses in **Valid post logout redirect URIs**. The fixture now contains this value (`http://localhost:4200/*`),
  but a realm that you configured by hand needs it set by hand. The owner added it by hand to the dev realm on 2026-12-05.
- **Fix:** client `configuration-admin-ui`, tab **Settings**, **Valid post logout redirect URIs**: `http://localhost:4200/*` in dev. An exact HTTPS address in test and production. Save.

### 8. Other mistakes from the documents

- **The role `platform-admin` in a group.** Never give it to a group inside an organization. The service ignores it there.
- **Old tokens.** After you change scopes, roles or attributes, ask for a **new** token. Sign out and in again in the UI.
- **`configuration-verify` in production.** It allows password logins for inspection. Never create it in production.
- **A typo in a shared grant role.** The admin UI does not check that the role exists in Keycloak. A typo makes a grant that matches nobody and shows no error.
- **Pair editors get "No access" in the UI.** This is by design while the organization-claims switch is OFF (section 3). It is not a Keycloak error.
- **A mapper name differs.** The organization mapper names differ between 26.x builds. Check them on your server and read the real token.

---

## 9. Known limits

- **Verified only on the dev realm.** The dev realm `configuration-dev` on Keycloak 26.8.2 passed the check script (27 PASS, 0 FAIL, 0 SKIP). **The test realm has not been checked.** Identity
  providers (for example Entra) have not been tried.
- **Q11 is open.** The role and scope names are not confirmed for test and production (section 2).
- **Organization-based editing is dev only.** The switch `Authorization:OrganizationClaimsEnabled` is OFF in test and production. Pair editors are denied there.
  Administrators, shared editors and consumers do not depend on it.
- **Where roles appear in a token.** Keycloak issue #52764 says that roles from organization groups may be missing from the top-level claims. On the dev realm they appear
  nested under `organization.<alias>.resource_access` and not at top level, which is what the service wants. That is the observed behaviour on this realm only.
- **Organization ids are not importable.** You must copy them by hand per realm.
- **Organization groups and their roles are not importable.** Make them by hand.
- **The fixture is not complete.** It lacks the Organization Group Membership mapper, the organization groups, passwords and the real organization ids.
  It names the built-in scopes `roles` and `kc-admin-api` for the sync client but does not define them (the realm must already have them). Loading it by partial import was
  not re-run after it was changed on 2026-12-06 (only parsed as JSON); the service account roles and default scopes may still need a manual check (section 5, B5 and B6).
- **The registry sync lists what carries the attributes.** A logical application needs `configuration.application = true`. A consumer needs `configuration.application-client-id`
  and `configuration.organization-id`. In a hosted environment the Kubernetes files in `deploy/k8s` set the sync to run every 5 minutes (not tested), so a new pair appears after the next run.
- **Role removal takes effect at the next token.** At most 5 minutes (Q12). Deactivation of a registry entry is immediate.
- **Console wording.** The exact labels of Keycloak 26.8.2 were not seen (see section 10).
- **No Kubernetes or production steps.** Deployment is not in this guide.

---

## 10. What was checked and what was not

Checked on 2026-12-06:

- `docs/keycloak/verify-tokens.ps1 -Realm configuration-dev` was run against the dev Keycloak, with the secrets from `.env.secrets.ps1` (nothing was printed). Result: PASS=27 FAIL=0 SKIP=0.
  The output format shown in section 7 comes from that run.
- The public **well-known** page of the dev realm was read (read only). It lists the scopes `roles`, `kc-admin-api`, `organization` and `configuration-api`, and the PKCE method `S256`.
  This supports section 8, mistakes 1 and 2.
- Names, attributes, roles and defaults come from `docs/04-keycloak-setup.md`, `docs/keycloak/README.md`, `docs/keycloak/realm-fixture.json`, `docs/keycloak/billing-acme-import.json`,
  `docs/keycloak/verify-tokens.ps1`, `web/admin-ui/README.md`, `scripts/run-local-checks.ps1` and the ADRs.

Not tested:

- **The Keycloak admin console.** It was not opened, and nothing in Keycloak was changed. All menu, tab and field names are the Keycloak 26 names as written in the repository documents and from
  general knowledge of Keycloak 26. Not seen on 26.8.2: the client wizard steps, the position of custom attributes (Settings, Attributes or Advanced), the position of the PKCE and
  token lifespan fields, the "Groups" tab of an organization, the creation of a client with no flows, and the Partial import dialog.
- A run of Part B on an empty Keycloak. Part B joins steps that were done in pieces before. Whether a partial import removes the built-in scopes of a new client is not confirmed.
- Sign-out in the admin UI with a browser was not tested for this guide. Sign-in was checked by QA (see the [admin UI manual](admin-ui-manual.md), section 18).
- `scripts/run-local-checks.ps1`: not run. It restarts containers; the direct run of the verify script was enough for this guide.

Not confirmed (owner decisions):

- The role and scope names for test and production (Q11).
- The name of the test and production realms, the production redirect URI pattern, and the SSO session settings.
- Whether `configuration-verify` stays in the test realm.
