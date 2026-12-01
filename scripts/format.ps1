#Requires -Version 7.3
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    dotnet format DaHub.slnx
    $npm = & (Join-Path $PSScriptRoot 'initialize-verification-npm.ps1')
    Push-Location src/dahub-web
    try {
        node $npm ci --ignore-scripts
        node $npm run format
    }
    finally { Pop-Location }
}
finally { Pop-Location }
