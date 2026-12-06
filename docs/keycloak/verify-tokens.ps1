<#
.SYNOPSIS
  Acceptance check 6 helper: inspects the SHAPE of real Keycloak access tokens against what the Configuration API expects.
  Run against the dev realm configuration-dev on 2026-12-06: PASS=27 FAIL=0 SKIP=0. Not yet run against the test or production realm.
  Prints PASS/FAIL/SKIP per check and writes a claim-shape evidence file. Never prints or stores tokens or passwords.

.DESCRIPTION
  Uses the TEST-ONLY client 'configuration-verify' (direct access grants) for human users and client credentials for the service account.
  Secrets come from environment variables, never from the repository:
    VERIFY_ADMIN_PASSWORD, VERIFY_EDITOR_ACME_PASSWORD, VERIFY_EDITOR_BOTH_PASSWORD, VERIFY_SHARED_PASSWORD, VERIFY_SERVICE_ACCOUNT_SECRET
  Checks whose variable is missing are reported as SKIP (never PASS).

.EXAMPLE
  $env:VERIFY_ADMIN_PASSWORD = '...'; ./verify-tokens.ps1 -BaseUrl https://keycloak-test.example -Realm configuration-test
#>
param(
  [Parameter(Mandatory)] [string] $BaseUrl,
  [string] $Realm = 'configuration-test',
  [string] $Audience = 'configuration-api',
  [string] $Scope = 'configuration-api',
  [string] $AdminRole = 'platform-admin',
  [string] $EditorRole = 'configuration-editor',
  [string] $ApplicationClient = 'billing',
  [string] $AcmeAlias = 'acme',
  [string] $BetaAlias = 'beta',
  [string] $ServiceAccountClient = 'billing-acme',
  [string] $VerifyClient = 'configuration-verify',
  [string] $EvidenceFile = './ac6-evidence.json'
)
$ErrorActionPreference = 'Stop'
$issuer = "$($BaseUrl.TrimEnd('/'))/realms/$Realm"
$tokenUrl = "$issuer/protocol/openid-connect/token"
$results = New-Object System.Collections.Generic.List[object]
$evidence = [ordered]@{ issuer = $issuer; generatedUtc = (Get-Date).ToUniversalTime().ToString('o'); note = 'Claim shapes only; no token or password is stored.'; shapes = [ordered]@{} }

function Add-Result([string]$name, [string]$state, [string]$detail = '') {
  $results.Add([pscustomobject]@{ Check = $name; Result = $state; Detail = $detail }) | Out-Null
}
function Pass-Fail([bool]$ok) { if ($ok) { 'PASS' } else { 'FAIL' } }
function Decode-Payload([string]$jwt) {
  $p = $jwt.Split('.')[1].Replace('-', '+').Replace('_', '/')
  $p = $p.PadRight($p.Length + (4 - $p.Length % 4) % 4, '=')
  [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($p)) | ConvertFrom-Json
}
function Shape($node, [int]$depth = 0) {   # property names and types only, never values
  if ($null -eq $node -or $depth -gt 5) { return $null }
  if ($node -is [pscustomobject]) { $o = [ordered]@{}; foreach ($pr in $node.PSObject.Properties) { $o[$pr.Name] = Shape $pr.Value ($depth + 1) }; return $o }
  if ($node -is [System.Array]) { return "array[$($node.Count)]" }
  return $node.GetType().Name
}
function Get-HumanToken([string]$user, [string]$passwordVar) {
  $pw = [Environment]::GetEnvironmentVariable($passwordVar)
  if (-not $pw) { return $null }
  $body = @{ grant_type = 'password'; client_id = $VerifyClient; username = $user; password = $pw; scope = "openid $Scope organization:*" }
  Invoke-RestMethod -Method Post -Uri $tokenUrl -Body $body
}
function Get-Roles($claims, [string]$client) {
  if ($claims.resource_access -and $claims.resource_access.$client) { return @($claims.resource_access.$client.roles) } else { return @() }
}
function Test-Common($name, $claims) {
  Add-Result "$name issuer" (Pass-Fail ($claims.iss -eq $issuer)) "iss=$($claims.iss)"
  Add-Result "$name audience contains $Audience" (Pass-Fail (@($claims.aud) -contains $Audience))
  Add-Result "$name scope contains $Scope" (Pass-Fail (("$($claims.scope)" -split ' ') -contains $Scope))
  $life = [int]$claims.exp - [int]$claims.iat
  Add-Result "$name lifetime <= 300 s" (Pass-Fail ($life -le 300)) "lifetime=$life"
}

# 1. Platform administrator
$t = Get-HumanToken 'admin-user' 'VERIFY_ADMIN_PASSWORD'
if ($t) {
  $c = Decode-Payload $t.access_token; $evidence.shapes.admin = Shape $c
  Test-Common 'admin' $c
  Add-Result "admin has client role $AdminRole on $Audience (top-level resource_access)" (Pass-Fail ((Get-Roles $c $Audience) -contains $AdminRole))
  $nested = $false
  if ($c.organization -is [pscustomobject]) { foreach ($o in $c.organization.PSObject.Properties) { if ($o.Value.resource_access.$Audience.roles -contains $AdminRole) { $nested = $true } } }
  Add-Result 'admin role is NOT reachable through organization groups' (Pass-Fail (-not $nested))
} else { Add-Result 'admin token' 'SKIP' 'VERIFY_ADMIN_PASSWORD not set' }

# 2. Pair editor in Acme only: nested grant, never flattened to the top level
$t = Get-HumanToken 'editor-acme' 'VERIFY_EDITOR_ACME_PASSWORD'
if ($t) {
  $c = Decode-Payload $t.access_token; $evidence.shapes.editorAcme = Shape $c
  Test-Common 'editor-acme' $c
  $org = $c.organization
  Add-Result 'organization claim is an object keyed by alias' (Pass-Fail ($org -is [pscustomobject]))
  $acme = if ($org -is [pscustomobject]) { $org.$AcmeAlias } else { $null }
  Add-Result 'organization.<alias>.id is a GUID' (Pass-Fail ($null -ne $acme -and ($acme.id -as [guid])))
  Add-Result "organization.$AcmeAlias.resource_access.$ApplicationClient.roles contains $EditorRole" (Pass-Fail ($null -ne $acme -and ($acme.resource_access.$ApplicationClient.roles -contains $EditorRole))) 'proposed nested mapping (docs/04)'
  Add-Result 'no top-level (flattened) editor role' (Pass-Fail (-not ((Get-Roles $c $ApplicationClient) -contains $EditorRole))) 'if this FAILS the API still ignores top-level roles; document the observed behavior'
  Add-Result "no organization entry for $BetaAlias" (Pass-Fail (-not ($org -and $org.$BetaAlias)))
  if ($t.refresh_token) {
    $r = Invoke-RestMethod -Method Post -Uri $tokenUrl -Body @{ grant_type = 'refresh_token'; client_id = $VerifyClient; refresh_token = $t.refresh_token }
    $rc = Decode-Payload $r.access_token
    Add-Result 'nested role still present after refresh' (Pass-Fail ($rc.organization.$AcmeAlias.resource_access.$ApplicationClient.roles -contains $EditorRole))
  }
} else { Add-Result 'editor-acme token' 'SKIP' 'VERIFY_EDITOR_ACME_PASSWORD not set' }

# 3. Different roles in two organizations are evaluated independently
$t = Get-HumanToken 'editor-both' 'VERIFY_EDITOR_BOTH_PASSWORD'
if ($t) {
  $c = Decode-Payload $t.access_token; $evidence.shapes.editorBoth = Shape $c
  $a = $c.organization.$AcmeAlias; $b = $c.organization.$BetaAlias
  Add-Result 'both organizations present with distinct ids' (Pass-Fail ($a -and $b -and $a.id -ne $b.id))
  Add-Result 'role in Acme' (Pass-Fail ($a.resource_access.$ApplicationClient.roles -contains $EditorRole))
  Add-Result 'no role in Beta' (Pass-Fail (-not ($b.resource_access.$ApplicationClient.roles -contains $EditorRole)))
} else { Add-Result 'editor-both token' 'SKIP' 'VERIFY_EDITOR_BOTH_PASSWORD not set' }

# 4. Shared role is a top-level client role reference
$t = Get-HumanToken 'shared-user' 'VERIFY_SHARED_PASSWORD'
if ($t) {
  $c = Decode-Payload $t.access_token; $evidence.shapes.sharedUser = Shape $c
  Add-Result 'shared role at top-level resource_access.shared-editors.roles' (Pass-Fail ((Get-Roles $c 'shared-editors') -contains 'global-config-editor'))
} else { Add-Result 'shared-user token' 'SKIP' 'VERIFY_SHARED_PASSWORD not set' }

# 5. Consumer service account: client identity, audience, no human session, no organization claim
$secret = $env:VERIFY_SERVICE_ACCOUNT_SECRET
if ($secret) {
  $r = Invoke-RestMethod -Method Post -Uri $tokenUrl -Body @{ grant_type = 'client_credentials'; client_id = $ServiceAccountClient; client_secret = $secret; scope = $Scope }
  $c = Decode-Payload $r.access_token; $evidence.shapes.serviceAccount = Shape $c
  Test-Common 'service-account' $c
  Add-Result 'azp (or client_id) equals the pair client' (Pass-Fail ($c.azp -eq $ServiceAccountClient -or $c.client_id -eq $ServiceAccountClient))
  Add-Result 'no sid (no human session)' (Pass-Fail (-not $c.sid)) 'API setting Authentication:HumanIndicatorClaims'
  Add-Result 'no organization claim' (Pass-Fail (-not $c.organization))
} else { Add-Result 'service account token' 'SKIP' 'VERIFY_SERVICE_ACCOUNT_SECRET not set' }

$evidence | ConvertTo-Json -Depth 8 | Set-Content -Path $EvidenceFile -Encoding utf8
$results | Format-Table -AutoSize
$failed = @($results | Where-Object Result -eq 'FAIL').Count
$skipped = @($results | Where-Object Result -eq 'SKIP').Count
$passed = @($results | Where-Object Result -eq 'PASS').Count
Write-Host "PASS=$passed FAIL=$failed SKIP=$skipped. Evidence (shapes only): $EvidenceFile"
if ($failed -gt 0) { exit 1 }
exit 0
