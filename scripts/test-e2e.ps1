#Requires -Version 7.3
param([string]$NpmCli, [switch]$InstallBrowsers)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
if ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port -contains 5080) {
    throw 'Port 5080 must be free for the isolated browser-test API.'
}
if (-not $NpmCli) {
    $NpmCli = & (Join-Path $PSScriptRoot 'initialize-verification-npm.ps1')
    Push-Location (Join-Path $root 'src/dahub-web')
    try {
        node $NpmCli ci
        node $NpmCli run security:picomatch
    }
    finally { Pop-Location }
}

# Keep this synthetic API independent of real development connections and secrets.
$artifacts = Join-Path $root 'artifacts/e2e'
dotnet build (Join-Path $root 'src/DaHub.API') --configuration Release --artifacts-path $artifacts
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$api = [Diagnostics.ProcessStartInfo]::new($dotnet)
$api.UseShellExecute = $false
if ($IsWindows) { $api.CreateNoWindow = $true }
$api.WorkingDirectory = $artifacts
$api.ArgumentList.Add((Join-Path $artifacts 'bin/DaHub.API/release/DaHub.API.dll'))
$api.Environment.Clear()
foreach ($key in @('PATH', 'SystemRoot', 'WINDIR', 'TEMP', 'TMP', 'TMPDIR', 'DOTNET_ROOT')) {
    $value = [Environment]::GetEnvironmentVariable($key)
    if ($value) { $api.Environment[$key] = $value }
}
$api.Environment['ASPNETCORE_ENVIRONMENT'] = 'Development'
$api.Environment['ASPNETCORE_URLS'] = 'http://127.0.0.1:5080'
$api.Environment['Https__AllowDevelopmentHttp'] = 'true'
$api.Environment['Logging__Directory'] = Join-Path $artifacts 'logs'
$api.Environment['DOTNET_CLI_HOME'] = $artifacts
# The app loads standard Development user secrets. Give this test process an isolated home.
$api.Environment['HOME'] = $artifacts
$api.Environment['APPDATA'] = $artifacts
$server = [Diagnostics.Process]::Start($api)
try {
    $health = $null
    for ($attempt = 0; $attempt -lt 40 -and -not $server.HasExited; $attempt++) {
        try {
            $health = Invoke-WebRequest -Uri 'http://127.0.0.1:5080/api/health/live' -NoProxy -TimeoutSec 1
            if ($health.StatusCode -eq 200) { break }
        }
        catch { Start-Sleep -Milliseconds 250 }
    }
    if ($server.HasExited -or $health.StatusCode -ne 200) { throw 'The isolated browser-test API did not start.' }
    Push-Location (Join-Path $root 'src/dahub-web')
    try {
        if ($InstallBrowsers) {
            $installArguments = if ($IsLinux) { @('--with-deps') } else { @() }
            node $NpmCli exec -- playwright install @installArguments
        }
        node $NpmCli run test:e2e
    }
    finally { Pop-Location }
}
finally {
    if (-not $server.HasExited) { $server.Kill($true); $server.WaitForExit() }
    $server.Dispose()
}
