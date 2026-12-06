<#
.SYNOPSIS
  Starts the local stack (database, migration, API, admin UI) and says clearly whether organization claims are on.
  The admin UI is then at http://localhost:4200. Needs no secrets file.
.PARAMETER OrganizationClaims
  Dev only (ADR-0002, 2026-12-03): the API gives organization members their pair-editor rights
  (Authorization__OrganizationClaimsEnabled=true). Needed to try the editor users. Off by default; run the script again
  without this switch to turn it off.
.PARAMETER Stop
  Stops the containers. The database content is kept.
.EXAMPLE
  .\scripts\start-admin-ui.ps1
.EXAMPLE
  .\scripts\start-admin-ui.ps1 -OrganizationClaims
#>
param(
  [switch] $OrganizationClaims,
  [switch] $Stop
)
$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
$compose = @('--project-directory', $root, '-f', (Join-Path $root 'docker-compose.dev.yml'))

if ($Stop) {
  docker compose @compose stop
  exit $LASTEXITCODE
}

# Compose gives the API and the UI the same Keycloak issuer (DEV_KEYCLOAK_AUTHORITY). Only the presence of the setting is checked.
$envFile = Join-Path $root '.env'
if (-not $env:DEV_KEYCLOAK_AUTHORITY -and -not ((Test-Path $envFile) -and (Select-String -Path $envFile -Pattern '^\s*DEV_KEYCLOAK_AUTHORITY=.' -Quiet))) {
  Write-Host 'WARN  DEV_KEYCLOAK_AUTHORITY is not set (shell or .env): the API and the UI use the default Keycloak on this machine (port 8081). Without one there, sign-in fails. See web/admin-ui/README.md.' -ForegroundColor Yellow
}

$claims = $(if ($OrganizationClaims) { 'true' } else { 'false' })
$code = 1
try {
  # Always set explicitly, so a value left in the shell or in .env never turns it on by accident.
  $env:DEV_ORG_CLAIMS_ENABLED = $claims
  docker compose @compose up -d --build --wait
  if ($LASTEXITCODE -ne 0) { Write-Host 'FAIL  the stack did not start (is something else, for example the Vite dev server, using port 4200?)' -ForegroundColor Red }
  else {
    # What the running API really uses (only this one variable is read).
    $effective = ([string](docker compose @compose exec -T api printenv Authorization__OrganizationClaimsEnabled)).Trim()
    if ($effective -ne $claims) { Write-Host "FAIL  the API runs with Authorization__OrganizationClaimsEnabled='$effective', expected '$claims'" -ForegroundColor Red }
    else {
      $code = 0
      Write-Host ''
      Write-Host 'Admin UI:  http://localhost:4200'
      if ($OrganizationClaims) {
        Write-Host 'Organization claims: ON (dev only). Editors get pair-editor access. Run this script without -OrganizationClaims to turn it off.' -ForegroundColor Yellow
      } else {
        Write-Host 'Organization claims: OFF (default). Only administrators and shared grants give access. Use -OrganizationClaims to try the editors.' -ForegroundColor Green
      }
      Write-Host 'Stop:      .\scripts\start-admin-ui.ps1 -Stop'
    }
  }
} finally {
  # A later "docker compose up" in this shell starts with the switch off.
  $env:DEV_ORG_CLAIMS_ENABLED = 'false'
}
exit $code
