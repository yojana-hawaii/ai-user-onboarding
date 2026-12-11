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

function Set-DaHubRestrictedAcl($Item, [System.Security.AccessControl.FileSystemAccessRule[]]$Rules) {
    if ($Item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "The protected path must not be a link or junction: $($Item.FullName)"
    }
    $access = [Security.AccessControl.AccessControlSections]::Access
    $acl = [IO.FileSystemAclExtensions]::GetAccessControl($Item, ($access -bor [Security.AccessControl.AccessControlSections]::Owner))
    $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    $caller = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    if ($owner -notin @('S-1-5-18', 'S-1-5-32-544', $caller)) {
        throw "Unexpected owner of protected path $($Item.FullName)."
    }
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($rule in $acl.GetAccessRules($true, $false, [Security.Principal.SecurityIdentifier])) {
        $acl.RemoveAccessRuleSpecific($rule)
    }
    foreach ($rule in $Rules) { $acl.AddAccessRule($rule) }
    [IO.FileSystemAclExtensions]::SetAccessControl($Item, $acl)
    $actual = [IO.FileSystemAclExtensions]::GetAccessControl($Item, $access)
    if ($actual.GetSecurityDescriptorSddlForm($access) -ne $acl.GetSecurityDescriptorSddlForm($access)) {
        throw "Could not verify the protected ACL on $($Item.FullName)."
    }
}

# Protects new files through inheritance and replaces the ACL on each existing managed file.
function Protect-DaHubDirectory([string]$Path, [string[]]$ReadAccounts = @(), [string[]]$ModifyAccounts = @(), [string[]]$FileNames = @()) {
    $directory = [IO.Directory]::CreateDirectory($Path)
    $inheritance = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    $rights = @{
        'S-1-5-18' = 'FullControl'
        'S-1-5-32-544' = 'FullControl'
    }
    foreach ($account in $ReadAccounts) {
        $sid = [Security.Principal.NTAccount]::new($account).Translate([Security.Principal.SecurityIdentifier]).Value
        if (-not $rights.ContainsKey($sid)) { $rights[$sid] = 'ReadAndExecute' }
    }
    foreach ($account in $ModifyAccounts) {
        $sid = [Security.Principal.NTAccount]::new($account).Translate([Security.Principal.SecurityIdentifier]).Value
        if ($rights[$sid] -ne 'FullControl') { $rights[$sid] = 'Modify' }
    }
    $directoryRules = foreach ($entry in $rights.GetEnumerator()) {
        [Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($entry.Key), $entry.Value, $inheritance, 'None', 'Allow')
    }
    Set-DaHubRestrictedAcl $directory $directoryRules
    foreach ($name in $FileNames) {
        try { $file = Get-Item -LiteralPath (Join-Path $directory.FullName $name) -Force -ErrorAction Stop }
        catch [Management.Automation.ItemNotFoundException] { continue }
        if ($file.PSIsContainer) { throw "Expected a protected file at $($file.FullName)." }
        $fileRules = foreach ($rule in $directoryRules) {
            [Security.AccessControl.FileSystemAccessRule]::new($rule.IdentityReference, $rule.FileSystemRights, 'Allow')
        }
        Set-DaHubRestrictedAcl $file $fileRules
    }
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
