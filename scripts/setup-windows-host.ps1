#Requires -Version 7.0
<#
.SYNOPSIS
Configures a Windows 11, Windows Server 2022 or Windows Server 2025 host for DaHub.

.DESCRIPTION
Run in an elevated PowerShell 7 session. Use -WhatIf to preview changes.
- Enables full IIS (not IIS Express) without Windows Authentication. When IIS is newly
  installed, the Default Web Site is stopped and set not to start automatically.
- Optionally installs the ASP.NET Core Hosting Bundle and URL Rewrite from local installers
  that you downloaded from Microsoft. Both must carry a valid Microsoft Authenticode signature.
- Disables Schannel server TLS 1.0 and TLS 1.1 after exporting a registry backup.
- Optionally limits inbound HTTP 80 and HTTPS 443 to the given client addresses.
Exits 3010 when a restart is required. Rerun after the restart until it exits 0.
Hostname, static IP, DNS, BitLocker and account separation stay manual because they are
environment-specific.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string[]]$AllowedClients,
    [string]$HostingBundlePath,
    [string]$UrlRewritePath,
    [switch]$SkipIis,
    [switch]$SkipTls
)

$ErrorActionPreference = 'Stop'
$restartNeeded = $false
$problems = [Collections.Generic.List[string]]::new()

function Assert-MicrosoftInstaller([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Installer not found: $Path" }
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
        throw "The installer does not have a valid Microsoft signature: $(Split-Path -Leaf $Path)"
    }
}
function Invoke-Installer([string]$FilePath, [string[]]$Arguments, [string]$Name) {
    $process = Start-Process -FilePath $FilePath -ArgumentList $Arguments -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -eq 3010) { return $true }
    if ($process.ExitCode -ne 0) { throw "$Name exited with code $($process.ExitCode)." }
    $false
}

$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script in an elevated PowerShell 7 session.'
}

$os = Get-CimInstance Win32_OperatingSystem
$build = [int]$os.BuildNumber
$isServer = $os.ProductType -ne 1
$osName = switch ($true) {
    { -not $isServer -and $build -ge 22000 } { 'Windows 11'; break }
    { $isServer -and $build -eq 20348 } { 'Windows Server 2022'; break }
    { $isServer -and $build -eq 26100 } { 'Windows Server 2025'; break }
    default { throw "Unsupported OS: $($os.Caption) build $build. Use Windows 11, Server 2022 or Server 2025." }
}
Write-Host "Host OS: $osName (build $build)"
if ($osName -eq 'Windows Server 2025') {
    Write-Warning 'Windows Server 2025 is an evaluated alternative. The recorded deployment baseline is Windows Server 2022.'
}

$appcmd = Join-Path $env:windir 'System32/inetsrv/appcmd.exe'
if (-not $SkipIis) {
    $hadIis = Test-Path -LiteralPath (Join-Path $env:windir 'System32/inetsrv/config/applicationHost.config')
    # The same DISM feature names work on Windows 11 and Windows Server. CIM reads the state and
    # dism.exe makes changes, because the PowerShell 7 DISM and ServerManager modules can fail to
    # load ("Class not registered") on some builds.
    $states = @{}
    Get-CimInstance Win32_OptionalFeature | ForEach-Object { $states[$_.Name] = $_.InstallState }   # 1 = enabled
    $features = 'IIS-WebServerRole', 'IIS-WebServer', 'IIS-ManagementConsole', 'IIS-StaticContent', 'IIS-DefaultDocument', 'IIS-HttpErrors', 'IIS-RequestFiltering'
    $unavailable = @($features | Where-Object { -not $states.ContainsKey($_) })
    foreach ($name in $unavailable) {
        if ($name -eq 'IIS-ManagementConsole') { Write-Warning 'IIS Manager is not available on this edition (Server Core); manage IIS remotely or with PowerShell.' }
        else { throw "Windows feature $name is not available on this edition." }
    }
    $missing = @($features | Where-Object { $states.ContainsKey($_) -and $states[$_] -ne 1 })
    if ($missing -and $PSCmdlet.ShouldProcess(($missing -join ', '), 'Enable Windows features')) {
        $arguments = @('/online', '/enable-feature', '/all', '/norestart', '/quiet') + ($missing | ForEach-Object { "/featurename:$_" })
        & (Join-Path $env:windir 'System32/dism.exe') @arguments | Out-Null
        if ($LASTEXITCODE -eq 3010) { $restartNeeded = $true }
        elseif ($LASTEXITCODE -ne 0) { throw "Enabling IIS features failed (dism exit code $LASTEXITCODE)." }
    }
    if ($states['IIS-WindowsAuthentication'] -eq 1) { $problems.Add('Windows Authentication (IIS-WindowsAuthentication) is enabled. DaHub does not use it; disable it.') }

    if (-not $hadIis -and (Test-Path -LiteralPath $appcmd) -and $PSCmdlet.ShouldProcess('Default Web Site', 'Stop and disable automatic start')) {
        $state = & $appcmd list site 'Default Web Site' /text:state
        if ($LASTEXITCODE -eq 0 -and $state) {
            & $appcmd set site 'Default Web Site' /serverAutoStart:false | Out-Null
            if ($state -eq 'Started') { & $appcmd stop site 'Default Web Site' | Out-Null }
        }
    }

    $ancm = Join-Path $env:ProgramFiles 'IIS/Asp.Net Core Module/V2/aspnetcorev2.dll'
    if ($HostingBundlePath) {
        Assert-MicrosoftInstaller $HostingBundlePath
        # Repair when the module already exists so a newly added IIS registers it.
        $mode = if (Test-Path -LiteralPath $ancm -PathType Leaf) { '/repair' } else { '/install' }
        if ($PSCmdlet.ShouldProcess((Split-Path -Leaf $HostingBundlePath), "Run Hosting Bundle $mode")) {
            if (Invoke-Installer $HostingBundlePath @($mode, '/quiet', '/norestart') 'Hosting Bundle') { $restartNeeded = $true }
        }
    }
    $rewrite = Join-Path $env:windir 'System32/inetsrv/rewrite.dll'
    if ($UrlRewritePath -and -not (Test-Path -LiteralPath $rewrite -PathType Leaf)) {
        Assert-MicrosoftInstaller $UrlRewritePath
        if ($PSCmdlet.ShouldProcess((Split-Path -Leaf $UrlRewritePath), 'Install URL Rewrite')) {
            $msiexec = Join-Path $env:windir 'System32/msiexec.exe'
            if (Invoke-Installer $msiexec @('/i', ('"' + $UrlRewritePath + '"'), '/qn', '/norestart') 'URL Rewrite') { $restartNeeded = $true }
        }
    }

    if (-not $restartNeeded -and (Test-Path -LiteralPath $appcmd)) {
        $modules = & $appcmd list config /section:system.webServer/globalModules
        if (-not ($modules -match 'AspNetCoreModuleV2')) { $problems.Add('ASP.NET Core Module V2 is not registered. Download the .NET 10 Hosting Bundle from https://dotnet.microsoft.com/download/dotnet/10.0 and rerun with -HostingBundlePath.') }
        if (-not ($modules -match 'RewriteModule')) { $problems.Add('URL Rewrite is not registered. Download URL Rewrite 2.1 from https://www.iis.net/downloads/microsoft/url-rewrite and rerun with -UrlRewritePath.') }
    }
}

if (-not $SkipTls) {
    $schannel = 'HKLM:\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols'
    $pending = @('TLS 1.0', 'TLS 1.1' | Where-Object {
            $key = Get-ItemProperty -LiteralPath "$schannel\$_\Server" -ErrorAction SilentlyContinue
            -not ($key -and $key.Enabled -eq 0 -and $key.DisabledByDefault -eq 1)
        })
    if ($pending -and $PSCmdlet.ShouldProcess(($pending -join ', '), 'Disable Schannel server protocols')) {
        $backupDirectory = Join-Path $env:ProgramData 'DaHub/host-backup'
        New-Item -ItemType Directory -Path $backupDirectory -Force | Out-Null
        $backup = Join-Path $backupDirectory ("schannel-{0:yyyyMMdd-HHmmss}.reg" -f (Get-Date))
        & reg.exe export 'HKLM\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL' $backup /y | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Could not export the Schannel registry backup.' }
        Write-Host "Schannel backup: $backup"
        foreach ($protocol in $pending) {
            $path = "$schannel\$protocol\Server"
            New-Item -Path $path -Force | Out-Null
            New-ItemProperty -Path $path -Name Enabled -Value 0 -PropertyType DWord -Force | Out-Null
            New-ItemProperty -Path $path -Name DisabledByDefault -Value 1 -PropertyType DWord -Force | Out-Null
        }
        $restartNeeded = $true
    }
    $tls12 = Get-ItemProperty -LiteralPath "$schannel\TLS 1.2\Server" -ErrorAction SilentlyContinue
    if ($tls12 -and $tls12.Enabled -eq 0) { $problems.Add('TLS 1.2 is disabled for the server side. Re-enable it before using IIS or SQL Server.') }
}

if ($AllowedClients) {
    foreach ($rule in @(@{ Name = 'DaHub-HTTP-In'; Port = 80; Display = 'DaHub HTTP (redirect only)' },
            @{ Name = 'DaHub-HTTPS-In'; Port = 443; Display = 'DaHub HTTPS' })) {
        if (-not $PSCmdlet.ShouldProcess("$($rule.Display) from $($AllowedClients -join ', ')", 'Set inbound firewall rule')) { continue }
        if (Get-NetFirewallRule -Name $rule.Name -ErrorAction SilentlyContinue) {
            Set-NetFirewallRule -Name $rule.Name -RemoteAddress $AllowedClients -Enabled True -Action Allow
        } else {
            New-NetFirewallRule -Name $rule.Name -DisplayName $rule.Display -Direction Inbound -Protocol TCP `
                -LocalPort $rule.Port -RemoteAddress $AllowedClients -Action Allow | Out-Null
        }
    }
}

foreach ($problem in $problems) { Write-Warning $problem }
if ($restartNeeded) {
    Write-Host 'Restart Windows, then run this script again to finish and verify.'
    exit 3010
}
if ($problems.Count -gt 0) { exit 1 }
Write-Host 'Host configuration is complete. Run ./scripts/check-prerequisites.ps1 to review the result.'
