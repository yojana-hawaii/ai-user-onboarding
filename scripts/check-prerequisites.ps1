#Requires -Version 7.0
# Read-only check of the Windows host and toolchain used for DaHub Sprint 1 setup.
# Exits 1 when a required item fails. Changes nothing.
param()

$ErrorActionPreference = 'Stop'
$results = [Collections.Generic.List[object]]::new()
function Add-Result([string]$Area, [string]$Item, [ValidateSet('Pass', 'Warn', 'Fail')][string]$Status, [string]$Detail) {
    $results.Add([pscustomobject]@{ Area = $Area; Item = $Item; Status = $Status; Detail = $Detail })
}
function Get-ToolVersion([string]$Command, [string[]]$Arguments) {
    if (-not (Get-Command $Command -CommandType Application -ErrorAction SilentlyContinue)) { return $null }
    $output = & $Command @Arguments 2>$null
    if ($LASTEXITCODE -ne 0) { return $null }
    $match = [regex]::Match(($output -join ' '), '\d+\.\d+\.\d+')
    if ($match.Success) { [version]$match.Value } else { $null }
}

$os = Get-CimInstance Win32_OperatingSystem
$build = [int]$os.BuildNumber
$osName = switch ($true) {
    { $os.ProductType -eq 1 -and $build -ge 22000 } { 'Windows 11'; break }
    { $os.ProductType -ne 1 -and $build -eq 20348 } { 'Windows Server 2022'; break }
    { $os.ProductType -ne 1 -and $build -eq 26100 } { 'Windows Server 2025'; break }
    default { $null }
}
if ($osName) { Add-Result 'OS' 'Edition' 'Pass' "$osName ($($os.Caption), build $build)" }
else { Add-Result 'OS' 'Edition' 'Fail' "$($os.Caption) build $build is not Windows 11, Server 2022 or Server 2025" }
if ($osName -eq 'Windows Server 2025') { Add-Result 'OS' 'Deployment baseline' 'Warn' 'Server 2025 is an evaluated alternative; the recorded baseline is Server 2022' }

$root = Split-Path -Parent $PSScriptRoot
if ($PSVersionTable.PSVersion -ge [version]'7.3') { Add-Result 'Toolchain' 'PowerShell' 'Pass' "$($PSVersionTable.PSVersion)" }
else { Add-Result 'Toolchain' 'PowerShell' 'Fail' "$($PSVersionTable.PSVersion); 7.3 or newer is required" }
if ($PSHOME -match '\\WindowsApps\\') {
    Add-Result 'Toolchain' 'PowerShell install' 'Warn' 'Microsoft Store install is per-user; a separate admin account cannot run it elevated. Install the MSI machine-wide.'
}

$git = Get-ToolVersion 'git' @('--version')
if ($git) { Add-Result 'Toolchain' 'Git' 'Pass' "$git" } else { Add-Result 'Toolchain' 'Git' 'Fail' 'git was not found on PATH' }

$required = [version](Get-Content -Raw -LiteralPath (Join-Path $root 'global.json') | ConvertFrom-Json).sdk.version
$sdks = @()
if (Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue) {
    $sdks = @(dotnet --list-sdks 2>$null | ForEach-Object { ($_ -split ' ')[0] -as [version] } | Where-Object { $_ })
}
$sdk = $sdks | Where-Object { $_.Major -eq $required.Major -and $_.Minor -eq $required.Minor -and $_ -ge $required } |
    Sort-Object -Descending | Select-Object -First 1
if ($sdk) { Add-Result 'Toolchain' '.NET SDK' 'Pass' "$sdk (global.json requires $required, latest feature band)" }
else { Add-Result 'Toolchain' '.NET SDK' 'Fail' ".NET SDK $($required.Major).$($required.Minor) at or above $required was not found" }

$node = Get-ToolVersion 'node' @('--version')
if ($node -and ($node.Major -eq 26 -or ($node.Major -eq 24 -and $node -ge [version]'24.15.0'))) { Add-Result 'Toolchain' 'Node.js' 'Pass' "$node" }
else { Add-Result 'Toolchain' 'Node.js' 'Fail' "$(if ($node) { $node } else { 'not found' }); Node.js 26.x is required (package.json engines)" }

$npm = Get-ToolVersion 'npm.cmd' @('--version')
if ($npm -and $npm.Major -eq 11) { Add-Result 'Toolchain' 'npm' 'Pass' "$npm" }
else { Add-Result 'Toolchain' 'npm' 'Fail' "$(if ($npm) { $npm } else { 'not found' }); npm 11.x is required" }

$gitleaks = Get-ToolVersion 'gitleaks' @('version')
if ($gitleaks -eq [version]'8.30.1') { Add-Result 'Toolchain' 'Gitleaks' 'Pass' "$gitleaks" }
elseif ($gitleaks) { Add-Result 'Toolchain' 'Gitleaks' 'Warn' "$gitleaks; the security gate is documented with 8.30.1" }
else { Add-Result 'Toolchain' 'Gitleaks' 'Fail' 'gitleaks was not found; ./scripts/verify-security.ps1 requires it' }

$sqlServices = @(Get-Service -Name 'MSSQLSERVER', 'MSSQL$*' -ErrorAction SilentlyContinue)
if ($sqlServices) { Add-Result 'SQL Server' 'Service' 'Pass' (($sqlServices | ForEach-Object { "$($_.Name)=$($_.Status)" }) -join ', ') }
else { Add-Result 'SQL Server' 'Service' 'Warn' 'No SQL Server instance found; install SQL Server 2022 before database setup' }

if (Get-Service -Name W3SVC -ErrorAction SilentlyContinue) { Add-Result 'IIS' 'Web server' 'Pass' 'W3SVC is installed' }
else { Add-Result 'IIS' 'Web server' 'Warn' 'IIS is not installed; run ./scripts/setup-windows-host.ps1 (elevated)' }
$ancm = Join-Path $env:ProgramFiles 'IIS/Asp.Net Core Module/V2/aspnetcorev2.dll'
if (Test-Path -LiteralPath $ancm -PathType Leaf) { Add-Result 'IIS' 'ASP.NET Core Module V2' 'Pass' 'Hosting Bundle module present' }
else { Add-Result 'IIS' 'ASP.NET Core Module V2' 'Warn' 'Install the .NET 10 Hosting Bundle after IIS' }
if (Test-Path -LiteralPath (Join-Path $env:windir 'System32/inetsrv/rewrite.dll') -PathType Leaf) { Add-Result 'IIS' 'URL Rewrite' 'Pass' 'rewrite.dll present' }
else { Add-Result 'IIS' 'URL Rewrite' 'Warn' 'Install IIS URL Rewrite 2.1' }

$schannel = 'HKLM:\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols'
foreach ($protocol in 'TLS 1.0', 'TLS 1.1') {
    $key = Get-ItemProperty -LiteralPath "$schannel\$protocol\Server" -ErrorAction SilentlyContinue
    if ($key -and $key.Enabled -eq 0) { Add-Result 'TLS' "$protocol server" 'Pass' 'Disabled' }
    else { Add-Result 'TLS' "$protocol server" 'Warn' 'Not explicitly disabled; run ./scripts/setup-windows-host.ps1 (elevated)' }
}

try {
    $defender = Get-MpComputerStatus
    if ($defender.RealTimeProtectionEnabled) { Add-Result 'OS' 'Defender real-time protection' 'Pass' 'On' }
    else { Add-Result 'OS' 'Defender real-time protection' 'Warn' 'Off or managed by another product' }
} catch { Add-Result 'OS' 'Defender real-time protection' 'Warn' 'Status unavailable' }
if ((Get-Service -Name W32Time -ErrorAction SilentlyContinue).Status -eq 'Running') { Add-Result 'OS' 'Time sync' 'Pass' 'W32Time running' }
else { Add-Result 'OS' 'Time sync' 'Warn' 'W32Time is not running' }

$results | Format-Table -AutoSize | Out-String -Width 200 | Write-Output
if ($results.Status -contains 'Fail') {
    Write-Error 'One or more required prerequisites failed.' -ErrorAction Continue
    exit 1
}
