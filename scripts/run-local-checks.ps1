<#
.SYNOPSIS
  Starts the API against the dev Keycloak, fills the registry from Keycloak (registry sync job, the default; Q1 B) and compares it with the
  expected fixture entries, runs the token-shape check,
  the offline collection check and the Postman collection (newman).
  Secrets come from the git-ignored .env.secrets.ps1 and are used in memory only. Nothing secret is printed or written to tracked files;
  everything written to local-results/ is redacted.
.PARAMETER SkipSync
  Do not run the Keycloak registry sync (default: it runs; needs REGISTRY_SYNC_SECRET and the built-in client scope kc-admin-api as Default scope on the
  sync client, Keycloak 26.8+). The registry content is still compared with the expectation afterwards.
.PARAMETER ManualRegistry
  Fallback A: additionally (or, with -SkipSync, instead) create tenants/application/service account through /v1/admin/registry (GET first, 409 tolerated).
  Manual entries are flagged source=manual and win over sync entries (the sync reports conflicts and never overwrites them).
.PARAMETER SkipBootstrap
  Deprecated alias of leaving -ManualRegistry off (manual bootstrap is no longer the default).
.PARAMETER SkipNewman
  Skip the newman run.
  The two open-ended SSE requests of the collection are skipped under newman (environment variable skipSse=true; the stream stays open until the token
  expires); the runner checks the first SSE frame itself. newman runs with per-request, per-script and whole-run timeouts, so it cannot hang forever.
  Without -ManualRegistry the runner asserts that tenants acme + beta, application billing and service account billing-acme are source=sync, both after
  the sync and again after newman (the collection must not adopt synced rows as manual).
.PARAMETER OrgClaimsEnabled
  Dev only (ADR-0002, 2026-12-03): start the local API with Authorization__OrganizationClaimsEnabled=true and run the collection with orgClaimsEnabled=true,
  so the editor requests expect pair-editor access in the own tenant and 403 in the other one. Needs VERIFY_EDITOR_BOTH_PASSWORD. At the end of the run
  (also after a failure) the api container is recreated with the switch OFF. After every run (with or without this switch) DEV_ORG_CLAIMS_ENABLED is
  left at false in the shell, also when it was set before (the runner then prints a note) and also when the editor-both precheck stops the run,
  so a later manual compose up starts with the switch OFF.
  Without it the API runs with the switch OFF (the default).
#>
param(
  [string] $KeycloakBase = '',   # empty: KEYCLOAK_BASE_URL, else taken from DEV_KEYCLOAK_AUTHORITY in .env (the part before /realms/)
  [string] $Realm = 'configuration-dev',
  [string] $ApiBase = 'http://localhost:8080',
  [string] $OpsBase = 'http://localhost:9090',
  [string] $VerifyClientId = 'configuration-verify',
  [string] $AdminUsername = 'admin-user',
  [string] $EditorUsername = 'editor-acme',
  [string] $EditorBothUsername = 'editor-both',
  [string] $TenantAlias = 'acme',
  [string] $OtherTenantAlias = 'beta',
  [string] $ApplicationName = 'billing',
  [string] $ConsumerClientId = 'billing-acme',
  [switch] $SkipSync,
  [switch] $ManualRegistry,
  [switch] $SkipBootstrap,
  [switch] $SkipNewman,
  [switch] $OrgClaimsEnabled
)
$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
. "$root/.env.secrets.ps1"
if (-not $KeycloakBase) { $KeycloakBase = $env:KEYCLOAK_BASE_URL }
if (-not $KeycloakBase -and (Test-Path "$root/.env")) {
  $line = Select-String -Path "$root/.env" -Pattern '^\s*DEV_KEYCLOAK_AUTHORITY=(.+)$' | Select-Object -First 1
  if ($line) { $KeycloakBase = ($line.Matches[0].Groups[1].Value.Trim() -replace '/realms/.*$', '') }
}
if (-not $KeycloakBase) {
  Write-Host 'FAIL  No Keycloak address. Use -KeycloakBase https://<host>/auth, or set KEYCLOAK_BASE_URL, or set DEV_KEYCLOAK_AUTHORITY in the git-ignored .env. Nothing was started.' -ForegroundColor Red
  exit 1
}
$compose = @('-f', 'docker-compose.dev.yml')
# Always set explicitly, so a value left in the shell never turns organization-derived authorization on by accident. Left at false at the end,
# also after the early stop below.
$previousOrgClaims = $env:DEV_ORG_CLAIMS_ENABLED
function Reset-OrgClaimsSwitch {
  # Never give a previous 'on' value back: a later manual "docker compose up" in this shell would then run with organization claims ON without a warning.
  $env:DEV_ORG_CLAIMS_ENABLED = 'false'
  if (-not [string]::IsNullOrWhiteSpace($previousOrgClaims) -and "$previousOrgClaims".Trim() -ine 'false') {
    Write-Host "NOTE  DEV_ORG_CLAIMS_ENABLED was set in this shell before the run (not 'false'). It is now false (organization claims OFF). Set it to true again only on purpose." -ForegroundColor Yellow
  }
}
# Without editor-both the "member of both organizations, rights in one" requests would be skipped silently.
if ($OrgClaimsEnabled -and -not $env:VERIFY_EDITOR_BOTH_PASSWORD) {
  Write-Host 'FAIL  -OrgClaimsEnabled needs VERIFY_EDITOR_BOTH_PASSWORD (environment variable VERIFY_EDITOR_BOTH_PASSWORD is empty or not set; it comes from .env.secrets.ps1). Nothing was started.' -ForegroundColor Red
  Reset-OrgClaimsSwitch
  exit 1
}
$orgClaims = $(if ($OrgClaimsEnabled) { 'true' } else { 'false' })
$env:DEV_ORG_CLAIMS_ENABLED = $orgClaims
Write-Host "Organization-derived authorization (Authorization__OrganizationClaimsEnabled): $orgClaims"
$out = Join-Path $root 'local-results'   # git-ignored (.gitignore: local-results/)
New-Item -ItemType Directory -Force $out | Out-Null
$script:failures = 0

# ---- redaction: every text that is printed or written goes through this
$secretNames = 'VERIFY_SERVICE_ACCOUNT_SECRET', 'REGISTRY_SYNC_SECRET', 'VERIFY_ADMIN_PASSWORD', 'VERIFY_EDITOR_ACME_PASSWORD', 'VERIFY_EDITOR_BOTH_PASSWORD', 'VERIFY_SHARED_PASSWORD'
function Redact([string] $text) {
  if ([string]::IsNullOrEmpty($text)) { return $text }
  foreach ($n in $secretNames) {
    $v = [Environment]::GetEnvironmentVariable($n)
    if ($v -and $v.Length -ge 4) { $text = $text.Replace($v, '<redacted>') }
  }
  return [regex]::Replace($text, 'eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]*', '<redacted-token>')
}
function Say([string] $text) { Write-Host (Redact $text) }
function Fail([string] $text) { $script:failures++; Write-Host (Redact ("FAIL  $text")) -ForegroundColor Red }
function Ok([string] $text) { Write-Host (Redact ("PASS  $text")) -ForegroundColor Green }

# ---- helpers (Windows PowerShell 5.1 and PowerShell 7)
function ConvertFrom-JwtPayload([string] $jwt) {
  $p = $jwt.Split('.')[1].Replace('-', '+').Replace('_', '/')
  switch ($p.Length % 4) { 2 { $p += '==' } 3 { $p += '=' } }
  [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($p)) | ConvertFrom-Json
}
function Invoke-Api([string] $Method, [string] $Uri, [string] $Token, $Body = $null) {
  $h = @{ Authorization = "Bearer $Token" }
  $p = @{ Method = $Method; Uri = $Uri; Headers = $h; UseBasicParsing = $true; ErrorAction = 'Stop' }
  if ($null -ne $Body) { $p.Body = ($Body | ConvertTo-Json -Compress); $p.ContentType = 'application/json' }
  try {
    $r = Invoke-WebRequest @p
    return [pscustomobject]@{ Status = [int]$r.StatusCode; Json = ($(if ($r.Content) { $r.Content | ConvertFrom-Json } else { $null })) }
  } catch {
    $code = 0
    if ($_.Exception.Response) { $code = [int]$_.Exception.Response.StatusCode }
    return [pscustomobject]@{ Status = $code; Json = $null; Error = (Redact ([string]$_.ErrorDetails.Message)) }
  }
}
# Password-grant token of a human test user; the password comes from the named environment variable. Returns $null (after a FAIL or a WARN) when it cannot be had.
function Get-UserToken([string] $Label, [string] $Username, [string] $PasswordVar, [bool] $Required = $true) {
  $pw = [Environment]::GetEnvironmentVariable($PasswordVar)
  if (-not $pw) { if (-not $Required) { Say "WARN  $Label token skipped: $PasswordVar not set" }; return $null }
  $body = @{ grant_type = 'password'; client_id = $VerifyClientId; username = $Username; password = $pw; scope = 'openid configuration-api organization:*' }
  try {
    $r = Invoke-RestMethod -Method Post -Uri "$($KeycloakBase.TrimEnd('/'))/realms/$Realm/protocol/openid-connect/token" -Body $body -ContentType 'application/x-www-form-urlencoded' -ErrorAction Stop
    return $r.access_token
  } catch {
    $m = "$Label token request failed: " + (Redact $_.Exception.Message)
    if ($Required) { Fail $m } else { Say "WARN  $m" }
    return $null
  }
}
function Get-AdminToken { Get-UserToken 'admin' $AdminUsername 'VERIFY_ADMIN_PASSWORD' $true }
# Asserts that the fixture rows are still owned by the Keycloak sync (source=sync). With -ManualRegistry the sources are only printed.
function Assert-RegistrySource([string] $When) {
  $token = Get-AdminToken
  if (-not $token) { Fail "registry source check ($When) skipped: no admin token"; return }
  $wanted = @(
    @{ Route = 'applications'; Field = 'clientId'; Value = $ApplicationName; Label = "application $ApplicationName" },
    @{ Route = 'tenants'; Field = 'alias'; Value = $TenantAlias; Label = "tenant $TenantAlias" },
    @{ Route = 'tenants'; Field = 'alias'; Value = $OtherTenantAlias; Label = "tenant $OtherTenantAlias" },
    @{ Route = 'service-accounts'; Field = 'clientId'; Value = $ConsumerClientId; Label = "service account $ConsumerClientId" })
  foreach ($w in $wanted) {
    $list = Invoke-Api 'GET' "$ApiBase/v1/admin/registry/$($w.Route)" $token
    if ($list.Status -ne 200) { Fail "registry source check (${When}): $($w.Route) list returned $($list.Status)"; continue }
    $entry = @($list.Json.items) | Where-Object { $_.($w.Field) -eq $w.Value } | Select-Object -First 1
    if (-not $entry) { Fail "registry source check (${When}): $($w.Label) not found" }
    elseif ($ManualRegistry) { Say "INFO  registry source (${When}): $($w.Label) source=$($entry.source) active=$($entry.active)" }
    elseif ($entry.source -eq 'sync' -and $entry.active) { Ok "registry source (${When}): $($w.Label) source=sync active" }
    else { Fail "registry source (${When}): $($w.Label) source=$($entry.source) active=$($entry.active), expected source=sync and active" }
  }
}
# First SSE frame of GET /v1/runtime/changes, read with a time limit (the stream itself stays open until the token expires).
function Test-RuntimeStream {
  if (-not $env:VERIFY_SERVICE_ACCOUNT_SECRET) { Fail 'SSE check skipped: VERIFY_SERVICE_ACCOUNT_SECRET not set'; return }
  try {
    $t = (Invoke-RestMethod -Method Post -Uri "$($KeycloakBase.TrimEnd('/'))/realms/$Realm/protocol/openid-connect/token" -ContentType 'application/x-www-form-urlencoded' -Body @{ grant_type = 'client_credentials'; client_id = $ConsumerClientId; client_secret = $env:VERIFY_SERVICE_ACCOUNT_SECRET; scope = 'configuration-api' } -TimeoutSec 30 -ErrorAction Stop).access_token
  } catch { Fail ('SSE check: consumer token request failed: ' + (Redact $_.Exception.Message)); return }
  Add-Type -AssemblyName System.Net.Http
  $client = New-Object System.Net.Http.HttpClient
  $client.Timeout = [TimeSpan]::FromSeconds(20)
  try {
    $req = New-Object System.Net.Http.HttpRequestMessage ([System.Net.Http.HttpMethod]::Get), "$ApiBase/v1/runtime/changes"
    $req.Headers.Authorization = New-Object System.Net.Http.Headers.AuthenticationHeaderValue 'Bearer', $t
    $req.Headers.Accept.ParseAdd('text/event-stream')
    $resp = $client.SendAsync($req, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
    $type = [string]$resp.Content.Headers.ContentType
    if ([int]$resp.StatusCode -ne 200 -or $type -notlike 'text/event-stream*') { Fail "SSE check: status $([int]$resp.StatusCode), content type '$type'"; return }
    $reader = New-Object System.IO.StreamReader ($resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
    $found = $false
    for ($i = 0; $i -lt 20 -and -not $found; $i++) {
      $read = $reader.ReadLineAsync()
      if (-not $read.Wait(10000) -or $null -eq $read.Result) { break }
      $found = $read.Result -eq 'event: revision'
    }
    if ($found) { Ok 'SSE check: 200 text/event-stream, first frame is a revision event' } else { Fail 'SSE check: no revision event within the time limit' }
  } catch { Fail ('SSE check failed: ' + (Redact $_.Exception.Message)) }
  finally { $client.Dispose() }
}
# The ADMIN token has no organization claim (the admin is not an organization member): organization ids exist only in human org-member tokens.
# Reads organization.<alias>.id for the wanted aliases from one such token; returns a hashtable alias -> id (only found ones).
function Get-OrgIds([string] $Token, [string[]] $Aliases) {
  $ids = @{}
  if (-not $Token) { return $ids }
  $claims = ConvertFrom-JwtPayload $Token
  if ($claims.organization) { foreach ($a in $Aliases) { $id = $claims.organization.$a.id; if ($id) { $ids[$a] = [string]$id } } }
  return $ids
}
function Wait-Ready {
  for ($i = 0; $i -lt 40; $i++) {
    try { if ((Invoke-WebRequest -UseBasicParsing -Uri "$OpsBase/health/ready" -ErrorAction Stop).StatusCode -eq 200) { return $true } } catch { }
    Start-Sleep -Seconds 3
  }
  return $false
}
# The switch must be what was asked for inside the running container (only this one variable is read).
function Assert-OrgClaimsSwitch([string] $Expected) {
  $effective = ([string](docker compose @compose exec -T api printenv Authorization__OrganizationClaimsEnabled)).Trim()
  if ($effective -eq $Expected) { Ok "container Authorization__OrganizationClaimsEnabled=$effective" }
  else { Fail "container Authorization__OrganizationClaimsEnabled='$effective', expected '$Expected'" }
}
# GET first, create when absent, tolerate 409 (already registered). Returns the entry id or $null. Never prints ids' tokens or secrets.
function Register([string] $Label, [string] $Route, [scriptblock] $Match, $Body, [string] $Token) {
  $list = Invoke-Api 'GET' "$ApiBase/v1/admin/registry/$Route" $Token
  if ($list.Status -ne 200) { Fail "${Label}: list returned $($list.Status) $($list.Error)"; return $null }
  $found = @($list.Json.items) | Where-Object $Match | Select-Object -First 1
  if ($found) {
    if (-not $found.active) { Say "WARN  $Label exists but is INACTIVE (activate it with POST /v1/admin/registry/$Route/{id}:activate)" } else { Ok "$Label already registered (skipped)" }
    return $found.id
  }
  $r = Invoke-Api 'POST' "$ApiBase/v1/admin/registry/$Route" $Token $Body
  if ($r.Status -eq 201) { Ok "$Label created"; return $r.Json.id }
  # pair_taken: another client id already serves this application-tenant pair, so the wanted account does NOT exist: a failure, not "already registered".
  if ($r.Status -eq 409 -and "$($r.Error)" -match 'pair_taken') { Fail "${Label}: 409 pair_taken (the pair is served by a different client id)"; return $null }
  if ($r.Status -eq 409) { Ok "$Label already exists (409 tolerated)"; return $null }
  Fail "${Label}: create returned $($r.Status) $($r.Error)"; return $null
}

# try/finally (body not indented): whatever happens, an -OrgClaimsEnabled run ends with the switch OFF again.
try {
Write-Host '== 1. Start API' ; docker compose @compose up -d --build; if ($LASTEXITCODE -ne 0) { throw 'docker compose up failed' }
if (-not (Wait-Ready)) { Fail "API not ready on $OpsBase/health/ready" }
Assert-OrgClaimsSwitch $orgClaims

# ---- 2. Keycloak registry sync (default source, Q1 B)
if ($SkipSync) { Write-Host '== 2. Keycloak registry sync SKIPPED (-SkipSync)' }
elseif (-not $env:REGISTRY_SYNC_SECRET) { Fail 'REGISTRY_SYNC_SECRET is empty: registry sync cannot run (set it in .env.secrets.ps1, or use -SkipSync -ManualRegistry for the manual fallback)' }
else {
  Write-Host '== 2. Registry sync (docker compose run --rm api --job registry-sync)'
  # The secret is handed to docker by name (-e VAR takes the value from this process's environment), never as a command-line argument.
  $env:KeycloakSync__ClientSecret = $env:REGISTRY_SYNC_SECRET
  try {
    docker compose @compose run --rm -e KeycloakSync__ClientId=configuration-registry-sync -e KeycloakSync__ClientSecret api --job registry-sync 2>&1 | ForEach-Object { Say "$_" }
    $syncExit = $LASTEXITCODE
  } finally { Remove-Item Env:KeycloakSync__ClientSecret -ErrorAction SilentlyContinue }
  if ($syncExit -ne 0) { Fail "registry sync exited with $syncExit (token endpoint 401/400: wrong REGISTRY_SYNC_SECRET or sync client id; Admin API 401/403: the sync client needs the kc-admin-api client scope as Default scope on Keycloak 26.8+ plus the realm-management roles view-clients/view-realm; use -ManualRegistry for the manual fallback)" }
}

# ---- 2b. compare the registry with the expectation: tenants acme + beta, application billing, service account billing-acme (billing/acme)
Write-Host '== 2b. Registry check (sync-status and lists)'
$cmpToken = Get-AdminToken
if (-not $cmpToken) { Fail 'registry check skipped: no admin token' } else {
  $st = Invoke-Api 'GET' "$ApiBase/v1/admin/registry/sync-status" $cmpToken
  if ($st.Status -eq 200 -and $st.Json.lastRun) {
    Say ("sync-status: succeeded=$($st.Json.lastRun.succeeded) tenants=$($st.Json.lastRun.tenants) applications=$($st.Json.lastRun.applications) serviceAccounts=$($st.Json.lastRun.serviceAccounts) deactivated=$($st.Json.lastRun.deactivated) error=$($st.Json.lastRun.errorCode) conflicts=$($st.Json.lastRun.conflicts)")
    if (-not $st.Json.lastRun.succeeded) { Fail 'last registry sync run did not succeed' }
    if ($st.Json.lastRun.conflicts -gt 0) { Say 'WARN  sync conflicts with manual entries: see conflictDetails in GET /v1/admin/registry/sync-status (manual entries win)' }
  } elseif ($st.Status -eq 200) { Say 'sync-status: no run recorded yet' } else { Fail "sync-status returned $($st.Status)" }
  $tenants = @((Invoke-Api 'GET' "$ApiBase/v1/admin/registry/tenants" $cmpToken).Json.items)
  $apps = @((Invoke-Api 'GET' "$ApiBase/v1/admin/registry/applications" $cmpToken).Json.items)
  $accts = @((Invoke-Api 'GET' "$ApiBase/v1/admin/registry/service-accounts" $cmpToken).Json.items)
  foreach ($alias in @($TenantAlias, $OtherTenantAlias)) {
    $t = $tenants | Where-Object { $_.alias -eq $alias -and $_.active } | Select-Object -First 1
    if ($t) { Ok "tenant $alias active (source $($t.source))" } else { Say "MISSING tenant $alias (will be created by -ManualRegistry if requested)"; if (-not $ManualRegistry) { Fail "tenant $alias missing in the registry" } }
  }
  $a = $apps | Where-Object { $_.clientId -eq $ApplicationName -and $_.active } | Select-Object -First 1
  if ($a) { Ok "application $ApplicationName active (source $($a.source))" } elseif (-not $ManualRegistry) { Fail "application $ApplicationName missing in the registry" }
  $sa = $accts | Where-Object { $_.clientId -eq $ConsumerClientId -and $_.active } | Select-Object -First 1
  if ($sa) { Ok "service account $ConsumerClientId active (source $($sa.source))" } elseif (-not $ManualRegistry) { Fail "service account $ConsumerClientId missing in the registry" }
}

if (-not $ManualRegistry) { Assert-RegistrySource 'after sync, before newman' }

# ---- 3. manual fallback: bootstrap the registry through the admin API (only with -ManualRegistry)
if (-not $ManualRegistry -or $SkipBootstrap) { Write-Host '== 3. Manual registry bootstrap SKIPPED (fallback A; use -ManualRegistry)' } else {
  Write-Host '== 3. Manual registry bootstrap (fallback A, admin API, idempotent)'
  $token = Get-AdminToken
  if (-not $token) { Fail 'no admin token (VERIFY_ADMIN_PASSWORD missing or token request failed): bootstrap skipped' } else {
    # Registration uses the admin token; the organization ids come from member tokens: editor-both (acme + beta), editor-acme as the fallback for acme.
    $ids = Get-OrgIds (Get-UserToken 'editor-both' $EditorBothUsername 'VERIFY_EDITOR_BOTH_PASSWORD' $false) @($TenantAlias, $OtherTenantAlias)
    if (-not $ids[$TenantAlias]) {
      $fallback = Get-OrgIds (Get-UserToken 'editor-acme' $EditorUsername 'VERIFY_EDITOR_ACME_PASSWORD' $false) @($TenantAlias)
      if ($fallback[$TenantAlias]) { $ids[$TenantAlias] = $fallback[$TenantAlias] }
    }
    $orgAcme = $ids[$TenantAlias]; $orgBeta = $ids[$OtherTenantAlias]
    Say ("organization ids (from member tokens): $TenantAlias " + $(if ($orgAcme) { 'found' } else { 'MISSING' }) + ", $OtherTenantAlias " + $(if ($orgBeta) { 'found' } else { 'absent (beta skipped)' }))
    $tenantId = $null; $appId = $null
    if ($orgAcme) {
      $tenantId = Register "tenant $TenantAlias" 'tenants' { $_.alias -eq $TenantAlias } @{ keycloakOrgId = $orgAcme; alias = $TenantAlias; displayName = 'Acme' } $token
    } else { Fail "tenant ${TenantAlias} not registered, and the service account step is skipped: organization.$TenantAlias.id was not found in the editor-both or editor-acme token (set VERIFY_EDITOR_BOTH_PASSWORD or VERIFY_EDITOR_ACME_PASSWORD; the admin token has no organization claim)" }
    if ($orgBeta) { [void](Register "tenant $OtherTenantAlias" 'tenants' { $_.alias -eq $OtherTenantAlias } @{ keycloakOrgId = $orgBeta; alias = $OtherTenantAlias; displayName = 'Beta' } $token) }
    $appId = Register "application $ApplicationName" 'applications' { $_.clientId -eq $ApplicationName } @{ clientId = $ApplicationName; displayName = 'Billing' } $token
    # ids may be null after a tolerated 409, so resolve them with a list call
    if (-not $tenantId -and $orgAcme) { $tenantId = (@((Invoke-Api 'GET' "$ApiBase/v1/admin/registry/tenants" $token).Json.items) | Where-Object { $_.alias -eq $TenantAlias } | Select-Object -First 1).id }
    if (-not $appId) { $appId = (@((Invoke-Api 'GET' "$ApiBase/v1/admin/registry/applications" $token).Json.items) | Where-Object { $_.clientId -eq $ApplicationName } | Select-Object -First 1).id }
    if ($tenantId -and $appId) {
      [void](Register "service account $ConsumerClientId ($ApplicationName/$TenantAlias)" 'service-accounts' { $_.clientId -eq $ConsumerClientId } @{ clientId = $ConsumerClientId; applicationId = $appId; tenantId = $tenantId } $token)
    } else { Fail 'service account not registered: tenant or application id unresolved' }
  }
}

# ---- 3b. the switch as the API applies it: the organization editor is pairEditor with it on and denied (403) with it off
$editorToken = Get-UserToken 'editor-acme' $EditorUsername 'VERIFY_EDITOR_ACME_PASSWORD' $false
if ($editorToken) {
  $me = Invoke-Api 'GET' "$ApiBase/v1/admin/me" $editorToken
  $applied = $(if ($OrgClaimsEnabled) { $me.Status -eq 200 -and $me.Json.principalType -eq 'pairEditor' } else { $me.Status -eq 403 })
  $seen = "status $($me.Status)" + $(if ($me.Json.principalType) { " principalType=$($me.Json.principalType)" } else { '' })
  if ($applied) { Ok "organization claims $orgClaims is effective: editor-acme GET /v1/admin/me $seen" }
  else { Fail "organization claims $orgClaims is NOT effective: editor-acme GET /v1/admin/me $seen" }
} else { Say 'WARN  editor check of the organization-claims switch skipped: no editor token' }

# ---- 4. token shape check
Write-Host '== 4. Token shape check'
& "$root/docs/keycloak/verify-tokens.ps1" -BaseUrl $KeycloakBase -Realm $Realm -EvidenceFile "$out/ac6-evidence.json" 2>&1 | Out-String -Stream | Where-Object { $_ -notmatch "^Microsoft.PowerShell.Commands.Internal.Format" } | ForEach-Object { Redact "$_" } | Tee-Object "$out/verify-tokens.txt"

# ---- 5. offline collection check (syntax of scripts, openapi coverage)
Write-Host '== 5. Collection check (offline)'
node "$root/postman/check-collection.js" 2>&1 | ForEach-Object { Say "$_" }
if ($LASTEXITCODE -ne 0) { $script:failures++ }

# ---- 6. newman
Write-Host '== 5b. Runtime change stream (SSE, first frame)'
Test-RuntimeStream

if ($SkipNewman) { Write-Host '== 6. newman SKIPPED' } else {
  Write-Host '== 6. Postman collection (newman)'
  # Secrets go into a temporary environment file inside the git-ignored local-results folder (not onto the command line); it is deleted afterwards.
  $tmpEnv = Join-Path $out '.newman-env.tmp.json'
  $raw = Join-Path $out 'newman.raw.json'
  Remove-Item $raw -Force -ErrorAction SilentlyContinue   # never read a stale report from an earlier run
  try {
    $envDef = Get-Content "$root/postman/ConfigurationService.local.postman_environment.json" -Raw | ConvertFrom-Json
    $set = @{
      keycloakBaseUrl = $KeycloakBase; realm = $Realm; baseUrl = $ApiBase; opsUrl = $OpsBase
      verifyClientId = $VerifyClientId; adminUsername = $AdminUsername; tenantAlias = $TenantAlias; otherTenantAlias = $OtherTenantAlias
      applicationName = $ApplicationName; consumerClientId = $ConsumerClientId
      consumerClientSecret = $env:VERIFY_SERVICE_ACCOUNT_SECRET; adminPassword = $env:VERIFY_ADMIN_PASSWORD
      editorPassword = $env:VERIFY_EDITOR_ACME_PASSWORD; editorBothPassword = $env:VERIFY_EDITOR_BOTH_PASSWORD;
      editorUsername = $EditorUsername; editorBothUsername = $EditorBothUsername; sharedPassword = $env:VERIFY_SHARED_PASSWORD
      orgClaimsEnabled = $orgClaims; skipSse = 'true'
    }
    foreach ($v in $envDef.values) { if ($set.ContainsKey($v.key)) { $v.value = [string]$set[$v.key] } }
    $envDef | ConvertTo-Json -Depth 6 | Set-Content -Path $tmpEnv -Encoding UTF8
    npx --yes newman run "$root/postman/ConfigurationService.postman_collection.json" -e $tmpEnv `
      --timeout-request 30000 --timeout-script 30000 --timeout 480000 `
      --reporters json --reporter-json-export $raw --suppress-exit-code 2>&1 | ForEach-Object { Say "$_" }
  } finally { Remove-Item $tmpEnv -Force -ErrorAction SilentlyContinue }

  if (Test-Path $raw) {
    try {
      $run = Get-Content $raw -Raw | ConvertFrom-Json
      $lines = New-Object System.Collections.Generic.List[string]
      $pass = 0; $bad = 0
      $executions = @($run.run.executions)
      foreach ($e in $executions) {
        foreach ($a in $e.assertions) {
          if ($a.error) { $bad++; $lines.Add("FAIL  $($e.item.name) :: $($a.assertion) :: $($a.error.message)") }
          else { $pass++; $lines.Add("PASS  $($e.item.name) :: $($a.assertion)") }
        }
        if ($e.requestError) { $bad++; $lines.Add("FAIL  $($e.item.name) :: request error: $($e.requestError.message)") }
      }
      # script exceptions and an aborted run (whole-run timeout) do not show up as assertions
      foreach ($f in @($run.run.failures)) {
        if ($f -and "$($f.at)" -notlike 'assertion*' -and "$($f.at)" -notlike 'request*') { $bad++; $lines.Add("FAIL  $($f.source.name) :: $($f.at): $($f.error.message)") }
      }
      if ($run.run.error) { $bad++; $lines.Add("FAIL  newman run aborted: $($run.run.error.message)") }
      $lines.Add("SUMMARY requests=$($executions.Count) assertions passed=$pass failed=$bad")
      $text = Redact ($lines -join "`n")
      Set-Content -Path "$out/newman-summary.txt" -Value $text -Encoding UTF8
      ($text -split "`n") | Where-Object { $_ -like 'FAIL*' -or $_ -like 'SUMMARY*' } | ForEach-Object { Write-Host $_ }
      if ($executions.Count -eq 0) { Fail 'newman ran zero requests (collection or environment not loaded)' }
      if ($bad -gt 0) { $script:failures++ }
      Write-Host "Full pass/fail list: $out/newman-summary.txt (redacted)."
    } finally {
      # The raw report contains request headers including bearer tokens; it is removed even if parsing above throws.
      Remove-Item $raw -Force -ErrorAction SilentlyContinue
    }
  } else { Fail 'newman produced no report' }
}

if (-not $SkipNewman -and -not $ManualRegistry) { Assert-RegistrySource 'after newman' }
} finally {
  if ($OrgClaimsEnabled) {
    Write-Host '== 7. Restore: recreate api with organization claims OFF'
    $env:DEV_ORG_CLAIMS_ENABLED = 'false'
    docker compose @compose up -d api
    if ($LASTEXITCODE -ne 0) { Fail 'restore failed: docker compose up -d api; the api may still run with organization claims ON' }
    else {
      if (-not (Wait-Ready)) { Fail "API not ready on $OpsBase/health/ready after the restore" }
      Assert-OrgClaimsSwitch 'false'
    }
  }
  Reset-OrgClaimsSwitch
}

Write-Host ("== Done. Failures: " + $script:failures + ". Results in $out (git-ignored, redacted).")
if ($script:failures -gt 0) { exit 1 }
