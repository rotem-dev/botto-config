# Publishing the NuGet package

This guide is for the owner. It shows how to put the client package on a package feed. A **feed** is a web address that stores packages
so that other developers can install them.

You do not need to do anything now. Read it when you are ready to publish.

How to read the marks: "Verified" means it was run on a developer machine. "Not tested" means it was not run. Steps that need your
accounts (nuget.org, GitHub, Azure DevOps) could not be run by the writer, so they are "Not tested". Where facts come from a vendor
page, the page is named. Web pages change, so check them again before you act.

## Contents

1. [The package, the version rules and the changelog](#1-the-package-the-version-rules-and-the-changelog)
2. [The package name](#2-the-package-name)
3. [Before you publish: a local dry run](#3-before-you-publish-a-local-dry-run)
4. [Part 1: nuget.org (public)](#4-part-1-nugetorg-public)
5. [Part 2: GitHub Packages (private company fork)](#5-part-2-github-packages-private-company-fork)
6. [Part 3: Azure DevOps Artifacts](#6-part-3-azure-devops-artifacts)
7. [Part 4: comparison and the fork checklist](#7-part-4-comparison-and-the-fork-checklist)
8. [The release workflow: settings and what you must do on GitHub](#8-the-release-workflow-settings-and-what-you-must-do-on-github)

## 1. The package, the version rules and the changelog

- The package is built from `src/ConfigurationService.Client`. It targets `net10.0`. Its usage is in the [client manual](client-manual.md).
- The package settings (name, license, links, symbols) are in `src/ConfigurationService.Client/ConfigurationService.Client.csproj`.
- The changelog is `src/ConfigurationService.Client/CHANGELOG.md`. Add a short entry for every release. The package points to it.

**Version rules.**

- We use [Semantic Versioning](https://semver.org/): `MAJOR.MINOR.PATCH`, for example `0.2.0`.
- While the major number is `0`, the package is young. A **minor** change (`0.2.0` to `0.3.0`) may break callers. A **patch** change
  (`0.2.0` to `0.2.1`) only fixes bugs. Say clearly in the changelog when something breaks.
- `1.0.0` means "the public API is stable". After that, breaking changes need a new major number.
- A **pre-release** has a dash, for example `0.3.0-rc.1`. NuGet shows it only to people who ask for pre-releases.
- A version is final. nuget.org never lets you upload the same version twice, and you cannot delete a version (see section 4, step 9).
- The **git tag** drives the version. The tag `v0.3.0` means package version `0.3.0`. The release workflow (`.github/workflows/release-nuget.yml`, name "Release NuGet") takes the
  tag, removes the `v`, and gives it to the build:

```powershell
# the workflow does this; $tag is the tag name, for example v0.3.0
$version = $tag.TrimStart('v')
dotnet pack src/ConfigurationService.Client -c Release -p:Version=$version -o artifacts
```

`-p:Version=` overrides the `<Version>` in the csproj. The csproj value (now `0.2.0`) is only the default for local builds. Keep it
close to the last release. (Verified on 2026-12-06: `dotnet build` and `dotnet pack` with `-p:Version=0.2.1-test.1` made `...0.2.1-test.1.nupkg` and `.snupkg`. Section 3 uses the csproj value.)

## 2. The package name

The package id is `Botto.Config.Client`. The owner decided this on 2026-12-06. The id is set in `<PackageId>` in the csproj.
The C# namespace and the assembly name are **not** changed: they are still `ConfigurationService.Client`. So the code says
`using ConfigurationService.Client;`, and the install command says `dotnet add package Botto.Config.Client`.

**Why not the old name.** On 2026-12-06 the name `ConfigurationService.Client` was already taken on nuget.org by another author. It has
versions from 0.1.0 to 1.0.2 and many downloads. nuget.org will refuse to let you add versions to it, and a consumer could restore
their package by mistake. The name is also very generic. On the same day `Botto.Config.Client` was free (nuget.org returned "not
found" for it and the search found nothing). Check again just before the first publish.

The release workflow stops a nuget.org release if the id is ever set back to `ConfigurationService.Client` (any letter case).

**Optional: reserve the prefix.** nuget.org lets you reserve an ID prefix (for example `Botto.`) so that nobody else can use it. Ask
for it after the first publish (see nuget.org "ID prefix reservation"). It is still a good idea, but it is not required.

**A company fork** may choose its own id. Where this guide says `<PACKAGE_ID>`, a fork uses its own id. The official id is
`Botto.Config.Client`.

## 3. Before you publish: a local dry run

This was run on a developer machine on 2026-12-06 (Verified). Nothing leaves your machine. Run it in the repository folder, in
PowerShell. `<SCRATCH>` is any empty folder outside the repository.

1. Pack the package:

   ```powershell
   dotnet pack src/ConfigurationService.Client -c Release -o <SCRATCH>\pack
   ```

   You should see two lines "Successfully created package" for `...0.2.0.nupkg` and `...0.2.0.snupkg`. If you do not, read the first
   error. A warning is an error here (`TreatWarningsAsErrors`).

   The `.snupkg` is the **symbol package**. It holds debug information so that other developers can step into your code.

2. Look inside. A package is a zip file. Copy it, rename the copy to `.zip`, and open it. You should see in the `.nupkg`: `README.md`,
   `lib/net10.0/<name>.dll`, `lib/net10.0/<name>.xml` (the code comments) and a `.nuspec` file. In the `.snupkg`: `lib/net10.0/<name>.pdb`.
   The `.nuspec` should show: license `MIT`, `projectUrl`, `repository` (with `type="git"`, the URL and the commit), `readme`, `releaseNotes`,
   `tags`, and the eight `Microsoft.Extensions.*` dependencies under `net10.0`.

3. Install it into a fresh project, using a local folder as the feed:

   ```powershell
   mkdir <SCRATCH>\consumer; cd <SCRATCH>\consumer
   dotnet new console -n Consumer -o app; cd app
   ```

   Create `nuget.config` in this `app` folder with the local folder `<SCRATCH>\pack` and nuget.org as sources. (The package's
   dependencies come from nuget.org, so keep it.) Use this exact shape:

   ```xml
   <?xml version="1.0" encoding="utf-8"?>
   <configuration>
     <packageSources>
       <clear />
       <add key="local" value="<SCRATCH>\pack" />
       <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
     </packageSources>
     <packageSourceMapping>
       <packageSource key="local">
         <package pattern="Botto.Config.Client" />
       </packageSource>
       <packageSource key="nuget.org">
         <package pattern="*" />
       </packageSource>
     </packageSourceMapping>
   </configuration>
   ```

   `<clear />` removes every other source. The `packageSourceMapping` block is **not optional**. It makes the id `Botto.Config.Client` come
   **only** from the local folder, and everything else from nuget.org. This matters because, before you publish, someone else could
   upload a package with the same id to nuget.org. Without the mapping, NuGet may restore theirs instead of yours. (A fork with its own id writes that id here.) Then:

   ```powershell
   dotnet add package Botto.Config.Client --version 0.2.0
   dotnet add package Microsoft.Extensions.Hosting --version 10.0.0
   ```

   You should see "PackageReference for package ... added". Put this in `Program.cs`:

   ```csharp
   using ConfigurationService.Client;
   using Microsoft.Extensions.Hosting;

   var builder = Host.CreateApplicationBuilder(args);
   builder.AddConfigurationService();
   ```

   Then `dotnet build`. You should see "Build succeeded. 0 Warning(s) 0 Error(s)". (This only builds. It does not start the service.)

4. Run the existing tests: `dotnet build ConfigurationService.slnx -c Release` and
   `dotnet test tests/ConfigurationService.Client.Tests -c Release`. On 2026-12-06: build succeeded, 233 tests passed.

What the dry run cannot show (Not tested): an upload to a real feed, nuget.org's checks, and how the nuget.org page looks.
Also, when the build runs from a tag in CI, the build is marked as a "continuous integration build" (`GITHUB_ACTIONS` is set). On your
machine it is not. That only changes file paths inside the debug file, so that the symbols match across machines.

Delete `<SCRATCH>` when you are done. Never leave `.nupkg` files in the repository (git ignores them).

## 4. Part 1: nuget.org (public)

Do this part first. It is the public home of the package.

### One-time set-up

1. **Create an account.** Go to https://www.nuget.org and choose "Sign in". Use a Microsoft account. Pick a profile name (this is public).
   Turn on two-factor sign-in in the account settings. If you want a company to own the package, create or join an organization there first.
2. **Check the package name** (section 2): it is `Botto.Config.Client`. Check again that it is still free. A name cannot be moved or removed later.
3. **Choose how the workflow proves who it is.** There are two ways. Choose one.

   **Way A: an API key stored as a secret.** An **API key** is a long password that allows uploads.
   - On nuget.org, open your name, then "API Keys", then "Create".
   - Key name: for example `botto-config-github`. Select scopes: "Push new packages and package versions".
   - Glob pattern: your package name (for example `Botto.Config.Client`). Do not use `*`. The key then works for this package only.
   - Set an expiry (for example 365 days). Put the renewal date in your calendar. Create the key and copy it at once. nuget.org shows it only one time.
   - (A key for a package that does not exist yet needs the scope to push new packages and a matching glob. This is how the first publish works.)
   - On GitHub open the repository, then Settings, Environments, `nuget`, "Add environment secret". Name `NUGET_API_KEY`. Paste the key.
     Do **not** use a repository secret: any workflow on any branch can read a repository secret, which bypasses the reviewer gate of the
     environment. An environment secret is given only to a job that runs in that environment, after the reviewer approves.
     Never put the key in a file, a chat or a log.

   **Way B: Trusted Publishing (no long-lived key).** The workflow asks GitHub for a short proof of identity, and nuget.org gives back a key
   that lasts one hour. No secret is stored. This is described on the Microsoft page
   https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing (read on 2026-12-06). In short:
   - On nuget.org open your name, then "Trusted Publishing", and add a policy: repository owner (your GitHub account or organization), repository (`botto-config`),
     workflow file name only (`release-nuget.yml`), and the GitHub "environment" name: set it to `nuget`, so that only the approved publish job can get a key. Choose the scopes and the package glob.
   - In the workflow, the job `publish-nugetorg` needs `permissions: id-token: write`, and a step `uses: NuGet/login` with your nuget.org
     profile name (not your email). That step gives the temporary key, which `dotnet nuget push` then uses. The exact lines are in a
     comment inside `.github/workflows/release-nuget.yml`, in the job `publish-nugetorg`. Put the profile name in a variable `NUGET_USER`.
   - A policy for a private repository is active for only 7 days until one publish succeeds. A public repository does not have this limit.
   - Recommended once it works, because there is no secret to leak or renew. Not tested: it was not set up.
     The workflow uses `NUGET_API_KEY` (Way A) until you switch it.

### How a release works

4. **Prepare.** Update `CHANGELOG.md` (move "Unreleased" items under the new version and date). Merge to `main`. Wait for the CI to pass.
5. **Tag.** In the repository folder:

   ```powershell
   git tag v0.3.0
   git push origin v0.3.0
   ```

   (Do this only when you are ready. A pushed tag starts the release.) You should see the "Release NuGet" workflow start in the GitHub
   "Actions" tab. If it does not start, check that the workflow file exists on `main` and that the tag starts with `v`.
6. **What the workflow does** (file `.github/workflows/release-nuget.yml`; Not tested on GitHub, see section 8):
   it checks that the tag is a valid version and that the tagged commit is on `main`, builds, runs the tests, runs
   `dotnet pack -p:Version=<tag without v>`, and runs `dotnet nuget push --skip-duplicate` for the `.nupkg` (the `.snupkg`
   goes with it) to `https://api.nuget.org/v3/index.json` with the key from the secret `NUGET_API_KEY`. The publish job runs in the
   GitHub environment `nuget`.
7. **Wait for validation.** After the push, nuget.org checks the package (virus scan, signing, metadata). This takes from a few minutes to
   about an hour. You get an e-mail. The package page may say "Validating". Then the package is indexed, so search finds it. Search can lag
   behind by up to about an hour after that. If it fails, the e-mail says why. Fix the problem and publish a new, higher version.
8. **Consumers install it:**

   ```powershell
   dotnet add package Botto.Config.Client
   ```

   For a pre-release add `--prerelease`.
9. **Mistakes.** You cannot delete a version from nuget.org. You can **unlist** it: on the package page choose "Manage package", untick
   "List in search results". New projects do not find it. Old projects that already use that exact version still work. If the version
   is bad, publish a fixed higher version and say so in the changelog. (If a package holds a secret by mistake, change the secret first,
   then contact nuget.org support.)

**What cannot be tested locally (Not tested):** the account, the key, the policy, the upload, the validation, the package page and
search. The first real publish is the first test. A safe way to practise: publish a `0.3.0-rc.1` pre-release first. (It still stays on
nuget.org forever, unlisted at best.) nuget.org also has a test site, https://int.nugettest.org, with its own account and keys. It is
good for practice. Its package names are separate.

## 5. Part 2: GitHub Packages (private company fork)

Use this when a company copies the repository (a "fork" or a private copy) and wants a private feed. The packages stay inside the
company. Facts below are from https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-nuget-registry
(read on 2026-12-06). Not tested: nothing here was run.

1. **Feed address:** `https://nuget.pkg.github.com/<OWNER>/index.json`. `<OWNER>` is the GitHub organization or user that owns the
   repository, in lower case.
2. **Link the package to the repository.** The csproj `RepositoryUrl` must be the address of the company repository, for example
   `https://github.com/<OWNER>/<REPO>`. GitHub then connects the package to the repository and uses the repository's permissions. The owner
   in the URL must match `<OWNER>` of the feed. New packages are private by default.
3. **Publish from GitHub Actions.** (A real GitHub fork must also set `ALLOW_FORK_RELEASE` to `true`; a private copy needs nothing.) Set the repository variable `PACKAGE_FEED` to `github`. The job `publish-github` in
   `release-nuget.yml` then uses the built-in `GITHUB_TOKEN`. Only this job has `permissions: packages: write` (and `contents: read`).
   No stored secret is needed. The job pushes only the `.nupkg` (`--no-symbols`) to `https://nuget.pkg.github.com/<OWNER>/index.json`,
   where `<OWNER>` is the repository owner in lower case.

4. **Symbols.** The GitHub page does not mention `.snupkg` files. Treat symbol packages as not supported there. Check the current docs. Push
   only the `.nupkg` (the `.snupkg` is then not used). The package still works. People just cannot download debug symbols from the feed.
5. **Consumers need a token, even to read.** GitHub Packages accepts only a **personal access token (classic)**. This is a long password
   you create at GitHub, Settings, Developer settings, Personal access tokens, "Tokens (classic)". For reading give it only the scope
   `read:packages`. Set an expiry. If the company uses single sign-on, choose "Configure SSO" next to the token and authorize it.
   Inside a GitHub Actions workflow of another repository, `GITHUB_TOKEN` can read the package only if that repository was given access
   to the package (package settings, "Manage Actions access").
6. **Consumer `nuget.config`** (in the consumer's solution folder). The token comes from an environment variable. Never write the token in this file or commit it:

   ```xml
   <?xml version="1.0" encoding="utf-8"?>
   <configuration>
     <packageSources>
       <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
       <add key="github" value="https://nuget.pkg.github.com/<OWNER>/index.json" />
     </packageSources>
     <packageSourceCredentials>
       <github>
         <add key="Username" value="<GITHUB_USERNAME>" />
         <add key="ClearTextPassword" value="%GITHUB_TOKEN%" />
       </github>
     </packageSourceCredentials>
   </configuration>
   ```

   Set `GITHUB_TOKEN` in the shell or in the CI settings of the consumer. (NuGet expands `%NAME%` from environment variables, on all
   systems.) Then `dotnet add package <PACKAGE_ID>` works. If you see "401 Unauthorized", the token is missing, expired or has no `read:packages`.
7. **What changes in the repository:** `RepositoryUrl` and `PackageProjectUrl` (company repository), the push address and key in the
   workflow, and optionally `PackageId` (see the fork checklist).

## 6. Part 3: Azure DevOps Artifacts

Use this when the company works in Azure DevOps. Not tested: nothing here was run. The steps below are from general knowledge of the
service. Check the current Microsoft pages (search "Azure Artifacts NuGet") before you act.

1. **Create a feed.** In Azure DevOps open "Artifacts", then "Create Feed". Give it a name. Choose the **scope**:
   - **Project** scope: the feed belongs to one project. Its address contains the project name. Simpler to control access. Recommended for one team.
   - **Organization** scope: the feed is shared by all projects in the organization.
   Tick "Include packages from common public sources" if you want **upstream sources**. An upstream source lets the feed fetch
   packages (for example from nuget.org) and keep a copy, so consumers use one address only.
2. **Feed address:**
   - Project feed: `https://pkgs.dev.azure.com/<ORG>/<PROJECT>/_packaging/<FEED>/nuget/v3/index.json`
   - Organization feed: `https://pkgs.dev.azure.com/<ORG>/_packaging/<FEED>/nuget/v3/index.json`
3. **Permissions.** In the feed settings, "Permissions": give the build identity the role **Contributor** (can push) or **Feed and Upstream
   Reader** / **Reader** for people who only install.
4. **Publish from Azure Pipelines.** Add the task `NuGetAuthenticate@1` (it signs in with the pipeline identity, no secret), then push:

   ```yaml
   - task: NuGetAuthenticate@1
   - script: dotnet nuget push "artifacts/*.nupkg" --source "https://pkgs.dev.azure.com/<ORG>/<PROJECT>/_packaging/<FEED>/nuget/v3/index.json" --api-key AzureArtifacts
   ```

   (Azure Artifacts ignores the key value. The word is a required placeholder.)
5. **Publish from GitHub Actions.** Create a personal access token in Azure DevOps (User settings, "Personal access tokens") with the scope
   **Packaging: Read & write**. Set an expiry. Store it as an environment secret `AZURE_ARTIFACTS_PAT` in the environment `nuget` (not as a repository secret), and put the feed address (the `index.json` address from step 2) in the
   repository variable `AZURE_ARTIFACTS_FEED_URL`. Set `PACKAGE_FEED` to `azure`. (A real GitHub fork must also set `ALLOW_FORK_RELEASE` to `true`.) The job `publish-azure` in `release-nuget.yml` adds the
   feed as a source (without a password) and pushes the `.nupkg`. The token reaches NuGet only through the environment variable `NuGetPackageSourceCredentials_azure`. It is never printed and never written to a file or to the command line.
6. **Consumers.**
   - Best: install the **Azure Artifacts Credential Provider** (a small helper). It asks you to sign in once in a browser. No token is stored.
   - Or: a `nuget.config` that reads a token from an environment variable (same shape as in Part 2, with the Azure feed address, any user name, and `%AZDO_PAT%` with scope **Packaging: Read**). Never commit the token.
   - In Azure Pipelines of the consumer, use `NuGetAuthenticate@1` before `dotnet restore`.
7. **Symbols.** Azure Artifacts has a symbol server (it uses the "Publish symbols" pipeline task for `.pdb` files). It does not use the `.snupkg`
   the way nuget.org does. Check the current Microsoft docs. For a first version, push the `.nupkg` only.
8. **What changes in the repository:** `RepositoryUrl` and `PackageProjectUrl` (the company repository, if it is not on GitHub then the
   Azure Repos address), and the workflow or pipeline. SourceLink for GitHub works only for GitHub URLs. For Azure Repos, add the package
   `Microsoft.SourceLink.AzureRepos.Git` (Not tested).

## 7. Part 4: comparison and the fork checklist

| | nuget.org | GitHub Packages | Azure DevOps Artifacts |
|---|---|---|---|
| Who can install | Everyone | Only people with a token (and access to the package) | Only people with access to the feed |
| Cost | Free | Free amount, then by plan | Free amount, then by plan |
| Publish from CI without a stored secret | Yes, with Trusted Publishing | Yes, `GITHUB_TOKEN` | Yes in Azure Pipelines; in GitHub Actions a stored PAT |
| Consumer sign-in | None | Classic PAT with `read:packages` | Credential Provider or PAT |
| Delete a version | No (unlist only) | Yes (package settings) | Yes (feed settings, or unlist) |
| Symbols | `.snupkg` accepted | Not stated in the docs | Azure symbol server |
| Checks before it goes live | Yes (scan, minutes to an hour) | No | No |
| Best for | The public release | A private company copy on GitHub | A company that lives in Azure DevOps |

**Checklist: what changes when a company forks the repository**

1. Decide where the company copy publishes (Part 2 or Part 3). Never publish the company copy to nuget.org.
2. In the csproj: change `RepositoryUrl` and `PackageProjectUrl` to the company repository. Change `Authors` if wanted.
3. Change `PackageId` for nuget.org (the release workflow refuses the old id there). For a private feed (GitHub Packages or Azure) the change is recommended, not required: use a company prefix (for example `Contoso.Configuration.Client`). Then the company package can never be
   mixed up with the public one. If the same id exists on both feeds, a build can pick the wrong one. In the consumer `nuget.config`, use
   **package source mapping** (`<packageSourceMapping>`) so that each id comes from one named feed only.
4. Keep the license text (MIT requires the notice to stay with the code). Keep `PackageLicenseExpression`.
5. Set the variable `PACKAGE_FEED` to `github` or `azure` (and the matching settings in section 8) so that the workflow does not use nuget.org. Do not set `NUGET_API_KEY` in the company copy.
   A private copy (not made with the Fork button) runs the release workflows as they are. A real GitHub fork also needs the variable `ALLOW_FORK_RELEASE` set to `true`.
6. Remove or keep `.snupkg` according to the feed (see the table).
7. Check that the tag rule still gives the version (`v1.2.3` gives `1.2.3`). Keep the changelog for the company copy.
8. Create tokens with the least scope and an expiry. Write the renewal dates down. Store them only as secrets.
9. Test: pack locally (section 3), push a pre-release such as `0.0.1-test.1` to the company feed, and install it from a clean project.

## 8. The release workflow: settings and what you must do on GitHub

Files: `.github/workflows/ci.yml` (name "CI"), `.github/workflows/release-nuget.yml` (name "Release NuGet") and
`.github/workflows/release-images.yml` (name "Release images", see `deploy/README.md`). Nothing in the workflows contains a secret. The package id
is not written in the workflows. It comes from `<PackageId>` in the csproj.

**What each workflow does**

| Workflow | Starts when | Result |
|---|---|---|
| CI | a pull request, or a push to `main` | build, tests, a packed client package as a downloadable artifact, admin UI checks, image builds. Nothing is published. |
| Release NuGet | a tag like `v0.3.0` is pushed | pack and publish to the chosen feed |
| Release NuGet | you run it by hand ("Run workflow") | pack only (a dry run). The package is a downloadable artifact. Nothing is published. |

**One tag starts two workflows.** A tag such as `v0.3.0` also starts "Release images" (see `deploy/README.md`). If you want the images but not the package yet, the NuGet run waits for approval in the environment `nuget`, and rejecting it shows the run as failed (red). That is cosmetic: nothing is published. Options (none is done yet; the full text is in `deploy/README.md`, "Tag noise"):
1. Separate tag patterns: images on `v*.*.*`, NuGet on `client-v*.*.*` (edit the trigger and the version step, and the tag rules).
2. NuGet only by hand (`workflow_dispatch` with a `version` input; remove the tag trigger).
3. One tag; the NuGet workflow skips itself when the repository variable `SKIP_NUGET_RELEASE` is `true` (one line in the `if:` of the job `pack`). The run shows as skipped (grey).

**Recommendation: option 3 now** (smallest change, easy to undo, nothing waits and nothing turns red), then option 1 when the package gets its own version numbers. The red run you have now: leave it, or delete it (Actions tab, the run, the three dots, "Delete workflow run"). Next time, **cancel** the waiting run instead of rejecting it: a cancelled run is grey.

**Settings.** Set the variables as repository variables (Settings, Secrets and variables, Actions, Variables). Set the secrets as **environment
secrets** (Settings, Environments): `NUGET_API_KEY` and `AZURE_ARTIFACTS_PAT` in the environment `nuget`, and `IMAGE_REGISTRY_PASSWORD` in the environment `images`.
Do not make them repository secrets: a repository secret can be read by any workflow on any branch, which bypasses the reviewer gate.

| Name | Kind | Needed for | Value |
|---|---|---|---|
| `PACKAGE_FEED` | variable | all | `nugetorg` (the default when not set), `github` or `azure` |
| `NUGET_API_KEY` | environment secret (`nuget`) | `nugetorg` | the nuget.org API key (section 4) |
| `AZURE_ARTIFACTS_FEED_URL` | variable | `azure` | the feed `index.json` address (section 6) |
| `AZURE_ARTIFACTS_PAT` | environment secret (`nuget`) | `azure` | Azure DevOps token, scope Packaging read and write |
| `ALLOW_FORK_RELEASE` | variable | a real GitHub fork | `true` lets the release workflows run in a real fork (see below) |
| (none) | | `github` | uses the built-in `GITHUB_TOKEN` |

The publish jobs run in the environment `nuget`. This environment is **required**: create it (Settings, Environments) and set
(a) a required reviewer, so that every publish waits for your approval, and (b) a deployment rule "Selected branches and tags" with the
tag rule `v*`, so that only version tags can publish. The image release workflow uses the same settings for its environment `images`.
For ghcr.io the images are pushed with the built-in `GITHUB_TOKEN`, not with a stored secret. So for GHCR the environment `images` mostly
prevents accidents. The tag ruleset and the branch protection (below) matter more.

**Forks.** A real GitHub fork (made with the Fork button) skips the release workflows, so that a stray fork never publishes. A **private
copy** that was not made with the Fork button works as it is. If a company really uses a fork, set the repository variable
`ALLOW_FORK_RELEASE` to `true` in that fork. Also set `PACKAGE_FEED` there (Part 2 or Part 3), never nuget.org.

**What you must do (one time)**

1. Create the nuget.org account and turn on two-factor sign-in (section 4, step 1).
2. The package id is `Botto.Config.Client` (section 2; decided, and already set in the csproj). **Hard check (nuget.org only; the workflow skips it for other feeds):** the workflow stops the release if `<PackageId>` is
   `ConfigurationService.Client` (in any letter case). That old id belongs to someone else on nuget.org, so the push would fail
   (or a consumer could restore the wrong package). Do not set it back.
3. Create the nuget.org API key for that id (section 4, Way A).
4. On GitHub add the environment secret `NUGET_API_KEY` in the environment `nuget` (step 5; not a repository secret).
5. Create the environments `nuget` and `images` (Settings, Environments). For each one add a required reviewer and the deployment
   rule "Selected branches and tags" with the tag rule `v*`.
6. Add a tag ruleset (Settings, Rules, Rulesets) that limits who may create tags matching `v*`, and turn on branch protection for `main`
   (pull request and passing CI required). Both stop other people from starting a release.
   Optional: set the variable `PACKAGE_FEED` (only needed for `github` or `azure`; allowed values: `nugetorg`, `github`, `azure`).
7. Make sure the credential you use to push has the `workflow` scope. GitHub refuses a push that adds or changes files in
   `.github/workflows` without it. For a classic personal access token, tick `workflow`. A fine-grained token needs the
   "Workflows" permission with write access. (Not tested.)
8. To release: update `CHANGELOG.md`, merge to `main`, wait for CI, then `git tag v0.3.0` and `git push origin v0.3.0`.
9. First try the dry run: Actions tab, "Release NuGet", "Run workflow". Download the artifact `client-package` and look inside.

**Not tested.** The workflows were checked by parsing the YAML and by running the same commands on a developer machine (restore,
build, tests, pack with `-p:Version`, the admin UI `npm` scripts, and both Docker builds). They have never run on GitHub. These parts
are Not tested: the triggers, the concurrency rule, the artifacts, the cache, the environment, the fork guard, the push to
nuget.org, GitHub Packages and Azure Artifacts, Trusted Publishing, and the action versions (they are pinned by commit, see the
comments in the workflow files).
