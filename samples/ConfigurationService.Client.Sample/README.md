# Sample: a worker that uses the client package (Botto.Config.Client)

Registers one pair in the host configuration, binds typed options from the section `Sample` (settings `Sample.Greeting` and
`Sample.MaxItems`), logs key names and the revision on every change, and logs the health of the pair. The only values it writes are
the two sample settings.

## Run against the local development stack

The addresses and the client id are in `appsettings.json`. The API address is `http://127.0.0.1:8080`, not `localhost`: Docker
publishes the port on IPv4 only, and on Windows an attempt on `::1` is refused only after about two seconds. The client secret is not stored anywhere in the repository: supply it as an
environment variable. In PowerShell, from the repository root:

```powershell
& ./scripts/run-local-checks.ps1 -SkipNewman                  # starts the stack and fills the registry
. ./.env.secrets.ps1                                          # git-ignored; prints nothing
$env:ConfigurationService__ClientSecret = $env:VERIFY_SERVICE_ACCOUNT_SECRET
dotnet run --project samples/ConfigurationService.Client.Sample
```

### Rotating the secret while the sample runs

An environment variable is read once. To try a secret change without a restart, put the secret in a JSON file instead. The name
`secrets.json` and the folder `local-results/` are git-ignored. This writes the file without showing the secret:

```powershell
. ./.env.secrets.ps1
Remove-Item Env:ConfigurationService__ClientSecret -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force local-results | Out-Null
@{ ConfigurationService = @{ ClientSecret = $env:VERIFY_SERVICE_ACCOUNT_SECRET } } | ConvertTo-Json | Set-Content -Encoding UTF8 local-results/secrets.json
dotnet run --project samples/ConfigurationService.Client.Sample -- --SecretFile=local-results/secrets.json
```

Do not change the secret in Keycloak for this. Write a wrong dummy value into the file: within a few seconds the sample reports
`Revoked`, `TokenRefused` and `Unhealthy`, and keeps its values. Write the right value back (the `ConvertTo-Json` line above): it is
`Healthy` again within a few seconds. Delete the file afterwards (`Remove-Item local-results/secrets.json`).

### Settings changes and outages

To see the typed options change, create the keys `Sample.Greeting` (text) and, if you like, `Sample.MaxItems` (number). Then change
a value for application `billing` and tenant `acme` (Postman, or the admin UI) and watch the `OnChange` line.
Stop the API (`docker compose -f docker-compose.dev.yml stop api`): the sample reports `Degraded` and keeps its values. Start it again
(`docker compose -f docker-compose.dev.yml start api`): it catches up and reports `Healthy`.
