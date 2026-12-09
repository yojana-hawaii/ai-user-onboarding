#Requires -Version 7.0
<#
.SYNOPSIS
Stores the local development database and Okta settings in the API's .NET User Secrets.

.DESCRIPTION
Run as your normal (non-elevated) account after ./scripts/setup-sql-server.ps1.
Reads private values from the ignored files, never from the command line:
  .env                         DAHUB_OKTA_ISSUER, DAHUB_OKTA_CLIENT_ID
  .secrets/okta-client-secret  Okta client secret (one line)
  .secrets/sql/runtime-connection
The client secret is passed to dotnet user-secrets through standard input. Without the Okta
values, sign-in stays disabled and only the database setting is stored.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$PublicOrigin = 'https://localhost:4200',
    [switch]$DisableOkta
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'dahub-env.ps1')
$project = Join-Path $script:DaHubRoot 'src/DaHub.API/DaHub.API.csproj'
$settings = [ordered]@{}

$connection = Join-Path $script:DaHubRoot '.secrets/sql/runtime-connection'
if (Test-Path -LiteralPath $connection -PathType Leaf) { $settings['Database:ConnectionStringFile'] = $connection }
else { Write-Warning 'No .secrets/sql/runtime-connection yet. Run ./scripts/setup-sql-server.ps1 (elevated) first.' }

$issuer = Get-DaHubSetting 'DAHUB_OKTA_ISSUER'
$clientId = Get-DaHubSetting 'DAHUB_OKTA_CLIENT_ID'
$secretFile = Join-Path $script:DaHubRoot '.secrets/okta-client-secret'
if ($DisableOkta) {
    $settings['Okta:Enabled'] = 'false'
} elseif ($issuer -and $clientId -and (Test-Path -LiteralPath $secretFile -PathType Leaf)) {
    $uri = $null
    if (-not [uri]::TryCreate($issuer, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -ne 'https' -or $issuer.EndsWith('/')) {
        throw 'DAHUB_OKTA_ISSUER must be the exact HTTPS issuer without a trailing slash.'
    }
    Assert-DaHubProtectedFile $secretFile
    $secret = (Get-Content -Raw -LiteralPath $secretFile).Trim()
    if (-not $secret) { throw '.secrets/okta-client-secret is empty.' }
    $settings['Okta:Enabled'] = 'true'
    $settings['Okta:Issuer'] = $issuer
    $settings['Okta:ClientId'] = $clientId
    $settings['Okta:PublicOrigin'] = $PublicOrigin
    $settings['Okta:ClientSecret'] = $secret
    Remove-Variable secret
} else {
    Write-Warning 'Okta is not configured: set DAHUB_OKTA_ISSUER and DAHUB_OKTA_CLIENT_ID in .env and save the secret to .secrets/okta-client-secret.'
}

if (-not $settings.Count) { return }
if ($PSCmdlet.ShouldProcess('DaHub API User Secrets', 'Set ' + (($settings.Keys | Where-Object { $_ -ne 'Okta:ClientSecret' }) + $(if ($settings.Contains('Okta:ClientSecret')) { 'Okta:ClientSecret (hidden)' })) -join ', ')) {
    # JSON through standard input keeps the secret out of the process command line.
    $settings | ConvertTo-Json -Compress | dotnet user-secrets set --project $project | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'dotnet user-secrets set failed.' }
    if ($settings.Contains('Okta:ClientSecret')) {
        # The API requires exactly one secret source.
        dotnet user-secrets remove 'Okta:ClientSecretFile' --project $project | Out-Null
    }
    $settings.Clear()
    Write-Host 'Development settings stored. Clear any Okta__* or Database__* environment overrides, then run ./scripts/start-local.ps1 -Service Api.'
}
