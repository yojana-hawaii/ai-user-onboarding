#Requires -Version 7.0
<#
.SYNOPSIS
Publishes DaHub to a dedicated IIS site on one HTTPS origin, with optional Okta sign-in.

.DESCRIPTION
Run in an elevated PowerShell 7 session after ./scripts/setup-windows-host.ps1.
Build first as your normal account:
  dotnet publish src/DaHub.API -c Release -o artifacts/publish/api
  npm.cmd --prefix src/dahub-web run build
Safe to run again: it updates the files, web.config, bindings and protected settings.
- Creates or updates a dedicated app pool (ApplicationPoolIdentity, no managed runtime)
  and site under -SiteRoot, with access limited to SYSTEM, Administrators and the pool.
- Uses -CertificateThumbprint, or a non-exportable self-signed lab certificate for -HostName.
  -TrustCertificate adds that lab certificate to this machine's trusted roots.
- HTTP only redirects (301) to the same HTTPS path and query.
- Reports success only after the expected redirect, trusted HTTPS and API health checks pass.
- Removes query strings, cookies and referrers from the site's IIS logs.
- With .secrets/sql/runtime-connection present, copies it for the site and grants the pool
  identity the restricted dahub_app_runtime role (the session must be a SQL sysadmin).
- With -EnableOkta, reads DAHUB_OKTA_ISSUER and DAHUB_OKTA_CLIENT_ID from .env and the secret
  from .secrets/okta-client-secret. Register https://<host>/api/auth/callback and
  https://<host>/api/auth/signed-out in Okta first.
  Requires site-level IIS logging so DaHub can redact authentication request data.
The host name can come from DAHUB_IIS_HOSTNAME in .env.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$HostName,
    [ValidatePattern('^[A-Za-z0-9 ._-]{1,64}$')][string]$SiteName = 'DaHub',
    [ValidatePattern('^[A-Za-z0-9._-]{1,64}$')][string]$PoolName = 'DaHub',
    [string]$SiteRoot = (Join-Path $env:ProgramData 'DaHub/iis'),
    [string]$ApiPublishPath,
    [string]$CertificateThumbprint,
    [switch]$TrustCertificate,
    [switch]$EnableOkta
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'dahub-env.ps1')
. (Join-Path $PSScriptRoot 'dahub-iis.ps1')
Assert-DaHubAdministrator
if (-not $HostName) { $HostName = Get-DaHubSetting 'DAHUB_IIS_HOSTNAME' 'localhost' }
if ($HostName -notmatch '^(?=.{1,253}$)[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)*$') { throw "Invalid host name: $HostName" }
if (-not $ApiPublishPath) { $ApiPublishPath = Join-Path $script:DaHubRoot 'artifacts/publish/api' }
$angular = Join-Path $script:DaHubRoot 'src/dahub-web/dist/dahub-web/browser'
$origin = "https://$HostName"

# --- Checks -----------------------------------------------------------------------------
$inetsrv = Join-Path $env:windir 'System32/inetsrv'
$appcmd = Join-Path $inetsrv 'appcmd.exe'
if (-not (Test-Path -LiteralPath $appcmd)) { throw 'IIS is not installed. Run ./scripts/setup-windows-host.ps1 first.' }
$modules = & $appcmd list config /section:system.webServer/globalModules
if ($LASTEXITCODE -ne 0) { throw 'Could not read IIS global modules.' }
if (-not ($modules -match 'AspNetCoreModuleV2') -or -not ($modules -match 'RewriteModule')) {
    throw 'IIS needs the ASP.NET Core Module V2 and URL Rewrite. Run ./scripts/setup-windows-host.ps1 with the installers.'
}
if (-not (Test-Path -LiteralPath (Join-Path $ApiPublishPath 'DaHub.API.dll')) -or -not (Test-Path -LiteralPath (Join-Path $angular 'index.html'))) {
    throw "Build first as your normal account:`n  dotnet publish src/DaHub.API -c Release -o artifacts/publish/api`n  npm.cmd --prefix src/dahub-web run build"
}
$okta = $null
if ($EnableOkta) {
    $issuer = Get-DaHubSetting 'DAHUB_OKTA_ISSUER'
    $clientId = Get-DaHubSetting 'DAHUB_OKTA_CLIENT_ID'
    $secretFile = Join-Path $script:DaHubRoot '.secrets/okta-client-secret'
    $uri = $null
    if (-not [uri]::TryCreate($issuer, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -ne 'https' -or $issuer.EndsWith('/') -or -not $clientId) {
        throw 'Set DAHUB_OKTA_ISSUER (exact HTTPS issuer, no trailing slash) and DAHUB_OKTA_CLIENT_ID in .env.'
    }
    Assert-DaHubProtectedFile $secretFile
    $okta = @{ Issuer = $issuer; ClientId = $clientId; SecretFile = $secretFile }
}
$runtimeConnection = Join-Path $script:DaHubRoot '.secrets/sql/runtime-connection'
$sqlCertificate = Join-Path $script:DaHubRoot '.secrets/sql/sql-server.cer'
$useDatabase = (Test-Path -LiteralPath $runtimeConnection) -and (Test-Path -LiteralPath $sqlCertificate)
if (-not $useDatabase) { Write-Warning 'No .secrets/sql/runtime-connection; the site will run without a database (readiness returns 503).' }

Add-Type -Path (Join-Path $inetsrv 'Microsoft.Web.Administration.dll')
$sitePath = Join-Path $SiteRoot 'site'
$configPath = Join-Path $SiteRoot 'config'
$logsPath = Join-Path $SiteRoot 'logs'
$manager = [Microsoft.Web.Administration.ServerManager]::new()
try {
    $appHost = $manager.GetApplicationHostConfiguration()
    $logMode = [string]$appHost.GetSection('system.applicationHost/log').GetAttributeValue('centralLogFileMode')
    if ($okta) { Assert-DaHubIisSiteLogging $logMode }
    $site = $manager.Sites[$SiteName]
    if ($site -and $site.Applications['/'].VirtualDirectories['/'].PhysicalPath -ne $sitePath) {
        throw "An IIS site named '$SiteName' already exists at another path. Choose another -SiteName."
    }
    $pool = $manager.ApplicationPools[$PoolName]
    if ($pool) { Assert-DaHubDedicatedPool $manager $pool $SiteName }
    $loopbackOnly = $HostName -eq 'localhost'
    $bindingInfo = if ($loopbackOnly) { @('127.0.0.1:{0}:localhost', '[::1]:{0}:localhost') } else { @("*:{0}:$HostName") }
    foreach ($other in $manager.Sites | Where-Object Name -NE $SiteName) {
        foreach ($binding in $other.Bindings) {
            foreach ($port in 80, 443) {
                if ($bindingInfo | ForEach-Object { $_ -f $port } | Where-Object { $_ -eq $binding.BindingInformation }) {
                    throw "Site '$($other.Name)' already uses binding $($binding.BindingInformation)."
                }
            }
        }
    }
    if (-not $PSCmdlet.ShouldProcess("$SiteName ($origin) at $SiteRoot", 'Publish DaHub to IIS')) { return }

    # --- App pool -----------------------------------------------------------------------
    if (-not $pool) {
        $pool = $manager.ApplicationPools.Add($PoolName)
        $pool.ManagedRuntimeVersion = ''
        $pool.ProcessModel.IdentityType = [Microsoft.Web.Administration.ProcessModelIdentityType]::ApplicationPoolIdentity
        $pool.ProcessModel.LoadUserProfile = $true
        $manager.CommitChanges()
    } elseif ($pool.State -ne 'Stopped') {
        if ($pool.State -ne 'Stopping') { [void]$pool.Stop() }
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while ($pool.State -ne 'Stopped' -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 500 }
        if ($pool.State -ne 'Stopped') { throw "IIS pool '$PoolName' did not stop before the publish timeout." }
    }
    $poolAccount = "IIS AppPool\$PoolName"

    # --- Files --------------------------------------------------------------------------
    Protect-DaHubDirectory $SiteRoot -ReadAccounts @($poolAccount)
    New-Item -ItemType Directory -Path $sitePath -Force | Out-Null
    Protect-DaHubDirectory $logsPath -ModifyAccounts @($poolAccount)
    Protect-DaHubDirectory $configPath -ReadAccounts @($poolAccount) -FileNames @('sql-server.cer', 'database-connection', 'okta-client-secret')
    & robocopy.exe $ApiPublishPath $sitePath /MIR /XD wwwroot /XF web.config /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw 'Copying the published API failed.' }
    & robocopy.exe $angular (Join-Path $sitePath 'wwwroot') /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw 'Copying the Angular build failed.' }

    $environment = [ordered]@{
        ASPNETCORE_ENVIRONMENT = 'Production'
        AllowedHosts           = $HostName
        DirectoryHealth__Mode  = 'Unconfigured'
        Logging__Directory     = $logsPath
        Okta__Enabled          = 'false'
    }
    if ($useDatabase) {
        [IO.File]::WriteAllBytes((Join-Path $configPath 'sql-server.cer'), [IO.File]::ReadAllBytes($sqlCertificate))
        $connection = [IO.File]::ReadAllText($runtimeConnection) -replace 'Server Certificate=[^;]*', ('Server Certificate=' + (Join-Path $configPath 'sql-server.cer'))
        [IO.File]::WriteAllText((Join-Path $configPath 'database-connection'), $connection)
        $environment['Database__ConnectionStringFile'] = Join-Path $configPath 'database-connection'
    }
    if ($okta) {
        [IO.File]::WriteAllBytes((Join-Path $configPath 'okta-client-secret'), [IO.File]::ReadAllBytes($okta.SecretFile))
        $environment['Okta__Enabled'] = 'true'
        $environment['Okta__Issuer'] = $okta.Issuer
        $environment['Okta__ClientId'] = $okta.ClientId
        $environment['Okta__ClientSecretFile'] = Join-Path $configPath 'okta-client-secret'
        $environment['Okta__PublicOrigin'] = $origin
    }
    $variables = ($environment.GetEnumerator() | ForEach-Object {
            '          <environmentVariable name="{0}" value="{1}" />' -f $_.Key, [Security.SecurityElement]::Escape($_.Value)
        }) -join "`n"
    $webConfig = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <location path="." inheritInChildApplications="false">
    <system.webServer>
      <rewrite>
        <rules>
          <rule name="Redirect HTTP to HTTPS" stopProcessing="true">
            <match url="(.*)" />
            <conditions><add input="{HTTPS}" pattern="^OFF$" /></conditions>
            <action type="Redirect" url="https://$HostName/{R:1}" redirectType="Permanent" appendQueryString="true" />
          </rule>
          <rule name="Serve built Angular assets" stopProcessing="true">
            <match url="^((?!(?:api|health|wwwroot)(?:/|$)).+)$" />
            <conditions>
              <add input="{REQUEST_METHOD}" pattern="^(GET|HEAD)$" />
              <add input="{APPL_PHYSICAL_PATH}wwwroot\{R:1}" matchType="IsFile" />
            </conditions>
            <action type="Rewrite" url="wwwroot/{R:1}" />
          </rule>
          <rule name="Serve Angular navigation" stopProcessing="true">
            <match url="^(?!(?:api|health|wwwroot)(?:/|$))[^.]*$" />
            <conditions><add input="{REQUEST_METHOD}" pattern="^(GET|HEAD)$" /></conditions>
            <action type="Rewrite" url="wwwroot/index.html" />
          </rule>
        </rules>
      </rewrite>
      <handlers>
        <add name="aspNetCore" path="*" verb="*" modules="AspNetCoreModuleV2" resourceType="Unspecified" />
      </handlers>
      <aspNetCore processPath="dotnet" arguments=".\DaHub.API.dll" stdoutLogEnabled="false" hostingModel="inprocess">
        <environmentVariables>
$variables
        </environmentVariables>
      </aspNetCore>
      <httpErrors existingResponse="PassThrough" />
    </system.webServer>
  </location>
  <location path="wwwroot">
    <system.webServer>
      <handlers><remove name="aspNetCore" /></handlers>
    </system.webServer>
  </location>
</configuration>
"@
    [xml]$validated = $webConfig
    [IO.File]::WriteAllText((Join-Path $sitePath 'web.config'), $validated.OuterXml)

    # --- Certificate ----------------------------------------------------------------------
    if ($CertificateThumbprint) {
        $certificate = Get-Item -LiteralPath "Cert:\LocalMachine\My\$CertificateThumbprint"
    } else {
        $friendly = "DaHub IIS ($HostName)"
        $certificate = Get-ChildItem Cert:\LocalMachine\My | Where-Object {
            $_.FriendlyName -eq $friendly -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(14)
        } | Sort-Object NotAfter -Descending | Select-Object -First 1
        if (-not $certificate) {
            $certificate = New-SelfSignedCertificate -DnsName $HostName -Type SSLServerAuthentication -CertStoreLocation 'Cert:\LocalMachine\My' `
                -FriendlyName $friendly -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(1)
        }
        $publicCopy = Join-Path $script:DaHubRoot ".secrets/iis/$HostName.cer"
        New-Item -ItemType Directory -Path (Split-Path -Parent $publicCopy) -Force | Out-Null
        Export-Certificate -Cert $certificate -FilePath $publicCopy -Force | Out-Null
        Write-Host "Lab certificate (public part for test clients): $publicCopy"
        if ($TrustCertificate -and -not (Test-Path -LiteralPath "Cert:\LocalMachine\Root\$($certificate.Thumbprint)")) {
            Import-Certificate -FilePath $publicCopy -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
        }
    }
    if (-not $certificate.HasPrivateKey -or $certificate.NotAfter -le (Get-Date)) { throw 'The IIS certificate has no private key or has expired.' }

    # --- Site, bindings, authentication and logging ----------------------------------------
    if (-not $site) { $site = $manager.Sites.Add($SiteName, 'http', ($bindingInfo[0] -f 80), $sitePath) }
    $site.ServerAutoStart = $true
    $site.Applications['/'].ApplicationPoolName = $PoolName
    $site.Bindings.Clear()
    $sslFlags = if ($loopbackOnly) { [Microsoft.Web.Administration.SslFlags]::None } else { [Microsoft.Web.Administration.SslFlags]::Sni }
    foreach ($info in $bindingInfo) {
        [void]$site.Bindings.Add(($info -f 80), 'http')
        [void]$site.Bindings.Add(($info -f 443), $certificate.GetCertHash(), 'My', $sslFlags)
    }
    $anonymous = $appHost.GetSection('system.webServer/security/authentication/anonymousAuthentication', $SiteName)
    $anonymous['enabled'] = $true
    $anonymous['userName'] = ''
    $windows = $appHost.GetSection('system.webServer/security/authentication/windowsAuthentication', $SiteName)
    $windows['enabled'] = $false
    if ($okta) {
        $site.LogFile.LogFormat = 'W3C'
        $site.LogFile.GetChildElement('customFields').GetCollection().Clear()
    } elseif ($logMode -notin @('Site', '0')) {
        Write-Warning 'IIS uses centralized logging. Site log redaction does not apply to centralized logs.'
    }
    $flags = $site.LogFile.LogExtFileFlags
    $redacted = [Enum]::Parse($flags.GetType(), 'UriQuery, Cookie, Referer')
    $site.LogFile.LogExtFileFlags = [Enum]::ToObject($flags.GetType(), ([int]$flags -band (-bnot [int]$redacted)))
    if ($site.TraceFailedRequestsLogging) { $site.TraceFailedRequestsLogging.Enabled = $false }
    $manager.CommitChanges()
} finally {
    $manager.Dispose()
}

# --- Database access for the pool identity ----------------------------------------------
if ($useDatabase) {
    $server = [regex]::Match([IO.File]::ReadAllText($runtimeConnection), 'Data Source=([^;]+)').Groups[1].Value
    $database = [regex]::Match([IO.File]::ReadAllText($runtimeConnection), 'Initial Catalog=([^;]+)').Groups[1].Value
    Invoke-DaHubSql @('grant', $server, $sqlCertificate, $database, (Join-Path $PSScriptRoot 'sql/grant-runtime.sql'), $poolAccount)
}

# --- Start and check ----------------------------------------------------------------------
$manager = [Microsoft.Web.Administration.ServerManager]::new()
try {
    $pool = $manager.ApplicationPools[$PoolName]
    $site = $manager.Sites[$SiteName]
    if ($pool.State -eq 'Stopped') { [void]$pool.Start() }
    if ($site.State -eq 'Stopped') { [void]$site.Start() }
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ($pool.State -ne 'Started' -or $site.State -ne 'Started') {
        if ([DateTime]::UtcNow -ge $deadline) { throw "IIS site '$SiteName' or pool '$PoolName' did not start before the publish timeout." }
        Start-Sleep -Milliseconds 500
    }
} finally { $manager.Dispose() }

$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(30)
try { Assert-DaHubIisResponses $client $origin $useDatabase }
finally { $client.Dispose() }
Write-Host "Published $SiteName at $origin."
