#Requires -Version 7.0
# Shared helpers for the DaHub setup scripts. Dot-source it; it changes nothing by itself.
# Private values live in the ignored .env file and .secrets/ directory, never in tracked files.

$script:DaHubRoot = Split-Path -Parent $PSScriptRoot

function Get-DaHubSetting([string]$Name, [string]$Default = '') {
    $path = Join-Path $script:DaHubRoot '.env'
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        foreach ($line in [IO.File]::ReadAllLines($path)) {
            $match = [regex]::Match($line, '^\s*' + [regex]::Escape($Name) + '\s*=\s*(.*?)\s*$')
            if ($match.Success) { return $match.Groups[1].Value.Trim().Trim([char[]]@([char]34, [char]39)) }
        }
    }
    $Default
}

function Assert-DaHubAdministrator {
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run this script in an elevated PowerShell 7 session.'
    }
}

# Creates (or re-protects) a directory readable only by SYSTEM, Administrators and the given accounts.
function Protect-DaHubDirectory([string]$Path, [string[]]$ReadAccounts = @(), [string[]]$ModifyAccounts = @()) {
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
    $grants = @('*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F')
    $grants += $ReadAccounts | ForEach-Object { "${_}:(OI)(CI)RX" }
    $grants += $ModifyAccounts | ForEach-Object { "${_}:(OI)(CI)M" }
    & icacls.exe $Path /inheritance:r /grant:r @grants | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not restrict access to $Path." }
}

function Assert-DaHubProtectedFile([string]$Path) {
    $item = Get-Item -LiteralPath $Path -ErrorAction Stop
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Length -eq 0) {
        throw "$Path must be a regular, nonempty file."
    }
    $acl = Get-Acl -LiteralPath $Path
    $broad = 'S-1-1-0', 'S-1-5-11', 'S-1-5-32-545'   # Everyone, Authenticated Users, Users
    foreach ($rule in $acl.Access) {
        $sid = try { $rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value } catch { '' }
        if ($rule.AccessControlType -eq 'Allow' -and $sid -in $broad) {
            throw "$Path is readable by a broad group. Restrict it to your account, SYSTEM and Administrators."
        }
    }
}

function Invoke-DaHubSql([string[]]$Arguments) {
    $helper = Join-Path $PSScriptRoot 'sql/DaHubSql.cs'
    # An elevated admin account may run dotnet for the first time here; don't create an
    # ASP.NET development certificate for it or print the first-run banner.
    $saved = $env:DOTNET_GENERATE_ASPNET_CERTIFICATE, $env:DOTNET_NOLOGO
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    $env:DOTNET_NOLOGO = 'true'
    try { & dotnet run --file $helper -- @Arguments }
    finally { $env:DOTNET_GENERATE_ASPNET_CERTIFICATE, $env:DOTNET_NOLOGO = $saved }
    if ($LASTEXITCODE -ne 0) { throw "The SQL helper failed ($($Arguments[0]))." }
}

function New-DaHubConnectionString([string]$Server, [string]$Database, [string]$Certificate) {
    "Data Source=$Server;Initial Catalog=$Database;Integrated Security=True;Encrypt=Mandatory;Trust Server Certificate=False;Server Certificate=$Certificate;Application Name=DaHub"
}
