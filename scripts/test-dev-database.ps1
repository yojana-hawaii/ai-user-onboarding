#Requires -Version 7.3
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (-not $env:DAHUB_TEST_SQL_CONNECTION_FILE -or -not [IO.Path]::IsPathFullyQualified($env:DAHUB_TEST_SQL_CONNECTION_FILE)) {
    throw 'Set DAHUB_TEST_SQL_CONNECTION_FILE to the absolute path of the protected local SQL administrator connection file.'
}
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    dotnet test tests/DaHub.Tests.Integration --configuration Release --filter FullyQualifiedName~MigrationsConstraintsRollbackAndRestrictedApiIdentityWorkOnRealSqlServer
}
finally { Pop-Location }
