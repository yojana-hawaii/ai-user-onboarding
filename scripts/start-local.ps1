#Requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [ValidateSet('Api', 'Web')]
    [string]$Service
)

$ErrorActionPreference = 'Stop'
$workspaceRoot = Split-Path -Parent $PSScriptRoot
& (Join-Path $PSScriptRoot 'check-dev-https.ps1')
$certificate = Join-Path $workspaceRoot '.certs/fullchain.pem'
$key = Join-Path $workspaceRoot '.certs/privkey.pem'

if ($Service -eq 'Api') {
    Push-Location $workspaceRoot
    try {
        dotnet run --project src/DaHub.API --launch-profile Development -- `
            "--Kestrel:Certificates:Default:Path=$certificate" `
            "--Kestrel:Certificates:Default:KeyPath=$key"
        if ($LASTEXITCODE -ne 0) { throw 'Local API startup or execution failed.' }
    }
    finally { Pop-Location }
    return
}

$previousCertificate = $env:DAHUB_LOCAL_API_CERT
Push-Location (Join-Path $workspaceRoot 'src/dahub-web')
try {
    $env:DAHUB_LOCAL_API_CERT = $certificate
    npm.cmd start -- --host localhost --ssl --ssl-cert $certificate --ssl-key $key
    if ($LASTEXITCODE -ne 0) { throw 'Local frontend startup or execution failed.' }
}
finally {
    $env:DAHUB_LOCAL_API_CERT = $previousCertificate
    Pop-Location
}
