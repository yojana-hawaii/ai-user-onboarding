#Requires -Version 7.3
param([switch]$InstallBrowsers)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    dotnet build DaHub.slnx --configuration Release
    dotnet tool restore
    $ef = @('--project', 'src/DaHub.Infrastructure', '--configuration', 'Release', '--no-build')
    dotnet ef migrations list --no-connect @ef
    dotnet ef migrations has-pending-model-changes @ef
    New-Item -ItemType Directory -Force artifacts/migrations,artifacts/coverage | Out-Null
    dotnet ef migrations script --idempotent @ef --output artifacts/migrations/idempotent.sql

    $coverage = Join-Path (Get-Location) 'artifacts/coverage/coverage'
    foreach ($output in @("$coverage.json", "$coverage.cobertura.xml")) {
        if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output }
    }
    $sqlTestConnection = $env:DAHUB_TEST_SQL_CONNECTION_FILE
    try {
        $env:DAHUB_TEST_SQL_CONNECTION_FILE = $null
        dotnet test tests/DaHub.Tests.Unit -c Release --no-build -p:CollectCoverage=true "-p:CoverletOutput=$coverage"
        dotnet test tests/DaHub.Tests.Integration -c Release --no-build -p:CollectCoverage=true "-p:CoverletOutput=$coverage" "-p:MergeWith=$coverage.json" -p:Threshold=80
    }
    finally { $env:DAHUB_TEST_SQL_CONNECTION_FILE = $sqlTestConnection }
    dotnet format DaHub.slnx --verify-no-changes --no-restore

    $npm = & (Join-Path $PSScriptRoot 'initialize-verification-npm.ps1')
    Push-Location src/dahub-web
    try {
        node $npm ci
        node $npm run security:picomatch
        node $npm run lint
        node $npm run build
        node $npm test
        node $npm run format:check
    }
    finally { Pop-Location }
    & (Join-Path $PSScriptRoot 'test-e2e.ps1') -NpmCli $npm -InstallBrowsers:$InstallBrowsers
}
finally { Pop-Location }
