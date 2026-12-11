#Requires -Version 7.0
<#
.SYNOPSIS
Enrolls the first DaHub administrator once, using scripts/bootstrap-admin.sql.

.DESCRIPTION
Run as a Windows account that is a SQL Server sysadmin, after ./scripts/setup-sql-server.ps1.
Reads the independently verified identity from an ACL-protected JSON file (default
.secrets/first-admin.json) and passes every value as a typed SQL parameter:
  { "Issuer": "https://<okta-domain>/oauth2/default", "Subject": "<okta-user-id>",
    "DisplayName": "<name>", "VerificationReference": "<approved verification record>" }
The issuer must exactly match DAHUB_OKTA_ISSUER in .env. Bootstrap succeeds only on an empty
identity registry and then retires itself permanently. -VerifyOnly checks the result without
changing anything. Delete the JSON file after a successful run.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$InputFile,
    [switch]$VerifyOnly
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'dahub-env.ps1')
if (-not $InputFile) { $InputFile = Join-Path $script:DaHubRoot '.secrets/first-admin.json' }
Assert-DaHubProtectedFile $InputFile
$issuer = Get-DaHubSetting 'DAHUB_OKTA_ISSUER'
if (-not $issuer) { throw 'Set DAHUB_OKTA_ISSUER in .env to the exact issuer configured for sign-in.' }

$connection = Join-Path $script:DaHubRoot '.secrets/sql/runtime-connection'
$certificate = Join-Path $script:DaHubRoot '.secrets/sql/sql-server.cer'
if (-not (Test-Path -LiteralPath $connection) -or -not (Test-Path -LiteralPath $certificate)) {
    throw 'Run ./scripts/setup-sql-server.ps1 first.'
}
$text = [IO.File]::ReadAllText($connection)
$server = [regex]::Match($text, 'Data Source=([^;]+)').Groups[1].Value
$database = [regex]::Match($text, 'Initial Catalog=([^;]+)').Groups[1].Value

if ($VerifyOnly) {
    Invoke-DaHubSql @('verify-admin', $server, $certificate, $database, $InputFile, $issuer)
    return
}
if ($PSCmdlet.ShouldProcess("$database on $server", 'Enroll the first administrator (one time only)')) {
    Invoke-DaHubSql @('bootstrap', $server, $certificate, $database, $InputFile, (Join-Path $PSScriptRoot 'bootstrap-admin.sql'), $issuer)
    Write-Host "Delete $InputFile now that bootstrap has succeeded."
}
