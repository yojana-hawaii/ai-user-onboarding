#Requires -Version 7.0
<#
.SYNOPSIS
Configures a local SQL Server 2022 instance for DaHub and creates the DaHub database.

.DESCRIPTION
Run in an elevated PowerShell 7 session whose Windows account is a SQL Server sysadmin.
Use -WhatIf to preview the instance changes. Safe to run again.
1. Restricts TCP to 127.0.0.1 on a fixed port, pins a non-exportable certificate and
   forces encryption. The service restarts only when a setting changes; failed restarts
   restore the previous settings.
2. Disables the built-in sa login and creates the database if it is missing.
3. Applies the checked-in migrations with the pinned dotnet-ef tool.
4. Grants each -RuntimeAccount the restricted dahub_app_runtime role and verifies it holds
   no broader rights.
5. Writes these files to .secrets/sql/ (no passwords; integrated Windows authentication):
   sql-server.cer, runtime-connection and admin-connection (master, for the SQL test scripts).
Instance and port can come from DAHUB_SQL_INSTANCE and DAHUB_SQL_PORT in .env.

.EXAMPLE
./scripts/setup-sql-server.ps1 -RuntimeAccount "$env:COMPUTERNAME\developer"
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$Instance,
    [ValidateRange(1, 65535)][int]$Port,
    [ValidatePattern('^[A-Za-z][A-Za-z0-9_]{0,63}$')][string]$Database = 'DaHub',
    [string[]]$RuntimeAccount = @(),
    [switch]$EnableSqlLogins
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'dahub-env.ps1')
Assert-DaHubAdministrator
if (-not $Instance) { $Instance = Get-DaHubSetting 'DAHUB_SQL_INSTANCE' 'SQLEXPRESS' }
if (-not $Port) { $Port = [int](Get-DaHubSetting 'DAHUB_SQL_PORT' '1433') }

$serviceName = if ($Instance -eq 'MSSQLSERVER') { 'MSSQLSERVER' } else { "MSSQL`$$Instance" }
$instanceId = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL' -ErrorAction SilentlyContinue).$Instance
if (-not $instanceId) { throw "SQL Server instance '$Instance' was not found. Install SQL Server 2022 first." }
$base = "HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\$instanceId\MSSQLServer"
$network = Join-Path $base 'SuperSocketNetLib'
$tcp = Join-Path $network 'Tcp'
$service = Get-CimInstance Win32_Service -Filter "Name = '$($serviceName.Replace("'", "''"))'"
if (-not $service) { throw "SQL Server service $serviceName was not found." }

$secrets = Join-Path $script:DaHubRoot '.secrets/sql'
$readers = @($RuntimeAccount | Where-Object { $_ -notmatch '^IIS APPPOOL\\' })
if ($PSCmdlet.ShouldProcess($secrets, 'Protect SQL configuration directory and files')) {
    Protect-DaHubDirectory $secrets -ReadAccounts $readers -FileNames @('sql-server.cer', 'runtime-connection', 'admin-connection')
}
$certificateFile = Join-Path $secrets 'sql-server.cer'
$server = "tcp:127.0.0.1,$Port"

# --- 1. Listener, certificate and encryption -------------------------------------------
$addresses = @(Get-ChildItem -LiteralPath $tcp | Where-Object PSChildName -Match '^IP\d+$' | ForEach-Object {
        $values = Get-ItemProperty -LiteralPath $_.PSPath
        [pscustomobject]@{ Path = $_.PSPath; IP = $values.IpAddress; Enabled = $values.Enabled; Port = $values.TcpPort; Dynamic = $values.TcpDynamicPorts }
    })
$loopback = @($addresses | Where-Object IP -EQ '127.0.0.1')
if ($loopback.Count -ne 1) { throw 'Expected exactly one 127.0.0.1 entry in the SQL Server TCP configuration.' }
$previous = [pscustomobject]@{
    TcpEnabled  = (Get-ItemProperty -LiteralPath $tcp).Enabled
    ListenAll   = (Get-ItemProperty -LiteralPath $tcp).ListenOnAllIPs
    Force       = (Get-ItemProperty -LiteralPath $network).ForceEncryption
    Certificate = (Get-ItemProperty -LiteralPath $network).Certificate
    LoginMode   = (Get-ItemProperty -LiteralPath $base).LoginMode
}

$certificate = $null
if ($previous.Certificate) {
    $certificate = Get-Item -LiteralPath "Cert:\LocalMachine\My\$($previous.Certificate)" -ErrorAction SilentlyContinue
    if ($certificate -and (-not $certificate.HasPrivateKey -or $certificate.NotAfter -le (Get-Date).AddDays(14))) {
        Write-Warning 'The configured SQL certificate is missing its key or expires within 14 days; a new one will be created.'
        $certificate = $null
    }
}

$changes = [Collections.Generic.List[string]]::new()
if ($previous.TcpEnabled -ne 1) { $changes.Add('enable TCP') }
if ($previous.ListenAll -ne 0) { $changes.Add('stop listening on all addresses') }
foreach ($address in $addresses) {
    if ([int]$address.Enabled -ne [int]($address.IP -eq '127.0.0.1')) { $changes.Add("listen only on 127.0.0.1"); break }
}
if ($loopback[0].Port -ne [string]$Port -or $loopback[0].Dynamic) { $changes.Add("fixed port $Port") }
if (-not $certificate) { $changes.Add('pin a new certificate') }
if ($previous.Force -ne 1) { $changes.Add('force encryption') }
if ($EnableSqlLogins -and $previous.LoginMode -ne 2) { $changes.Add('enable SQL logins (mixed mode)') }

$other = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue | Where-Object OwningProcess -NE $service.ProcessId
if ($other) { throw "Port $Port is already used by another process." }

if ($changes.Count -and $PSCmdlet.ShouldProcess($serviceName, 'Apply: ' + ($changes -join ', ') + ', then restart')) {
    $newThumbprint = $null
    try {
        if (-not $certificate) {
            $certificate = New-SelfSignedCertificate -DnsName @('localhost', $env:COMPUTERNAME) -Type SSLServerAuthentication `
                -CertStoreLocation 'Cert:\LocalMachine\My' -FriendlyName "DaHub SQL Server TLS ($Instance)" `
                -Provider 'Microsoft RSA SChannel Cryptographic Provider' -KeySpec KeyExchange -KeyAlgorithm RSA -KeyLength 2048 `
                -KeyUsage DigitalSignature, KeyEncipherment -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(1)
            $newThumbprint = $certificate.Thumbprint
            $container = $certificate.PrivateKey.CspKeyContainerInfo.UniqueKeyContainerName
            $key = Join-Path $env:ProgramData "Microsoft/Crypto/RSA/MachineKeys/$container"
            & icacls.exe $key /grant:r "$($service.StartName):(R)" | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'Could not grant the SQL Server service read access to its certificate key.' }
        }
        Set-ItemProperty -LiteralPath $tcp -Name Enabled -Value 1
        Set-ItemProperty -LiteralPath $tcp -Name ListenOnAllIPs -Value 0
        foreach ($address in $addresses) { Set-ItemProperty -LiteralPath $address.Path -Name Enabled -Value ([int]($address.IP -eq '127.0.0.1')) }
        Set-ItemProperty -LiteralPath $loopback[0].Path -Name TcpDynamicPorts -Value ''
        Set-ItemProperty -LiteralPath $loopback[0].Path -Name TcpPort -Value ([string]$Port)
        Set-ItemProperty -LiteralPath $network -Name Certificate -Value $certificate.Thumbprint
        Set-ItemProperty -LiteralPath $network -Name ForceEncryption -Value 1 -Type DWord
        if ($EnableSqlLogins) { Set-ItemProperty -LiteralPath $base -Name LoginMode -Value 2 -Type DWord }

        Restart-Service -Name $serviceName -Force
        $deadline = [DateTime]::UtcNow.AddSeconds(60)
        do {
            Start-Sleep -Seconds 1
            $service = Get-CimInstance Win32_Service -Filter "Name = '$($serviceName.Replace("'", "''"))'"
            $listeners = @(Get-NetTCPConnection -OwningProcess $service.ProcessId -State Listen -ErrorAction SilentlyContinue |
                    Where-Object LocalPort -EQ $Port)
        } until ($listeners -or [DateTime]::UtcNow -ge $deadline)
        if (-not $listeners -or @($listeners | Where-Object LocalAddress -NE '127.0.0.1').Count) {
            throw "SQL Server did not start listening on 127.0.0.1:$Port only."
        }
    } catch {
        $failure = $_.Exception.Message
        Set-ItemProperty -LiteralPath $tcp -Name Enabled -Value ([int]$previous.TcpEnabled)
        Set-ItemProperty -LiteralPath $tcp -Name ListenOnAllIPs -Value ([int]$previous.ListenAll)
        foreach ($address in $addresses) { Set-ItemProperty -LiteralPath $address.Path -Name Enabled -Value ([int]$address.Enabled) }
        Set-ItemProperty -LiteralPath $loopback[0].Path -Name TcpDynamicPorts -Value ([string]$loopback[0].Dynamic)
        Set-ItemProperty -LiteralPath $loopback[0].Path -Name TcpPort -Value ([string]$loopback[0].Port)
        Set-ItemProperty -LiteralPath $network -Name Certificate -Value ([string]$previous.Certificate)
        Set-ItemProperty -LiteralPath $network -Name ForceEncryption -Value ([int]$previous.Force) -Type DWord
        Set-ItemProperty -LiteralPath $base -Name LoginMode -Value ([int]$previous.LoginMode) -Type DWord
        if ($newThumbprint) { Remove-Item -LiteralPath "Cert:\LocalMachine\My\$newThumbprint" -DeleteKey -ErrorAction SilentlyContinue }
        Restart-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
        throw "$failure Previous SQL Server settings were restored."
    }
} elseif (-not $changes.Count) {
    Write-Host "SQL Server instance settings already match (127.0.0.1:$Port, pinned certificate, forced encryption)."
}

if ($WhatIfPreference) { return }
Export-Certificate -Cert $certificate -FilePath $certificateFile -Force | Out-Null

# --- 2-4. Database, migrations and runtime access ------------------------------------
Invoke-DaHubSql @('prepare', $server, $certificateFile, $Database)

$migration = Join-Path $secrets ('migration-' + [guid]::NewGuid().ToString('N'))
try {
    [IO.File]::WriteAllText($migration, (New-DaHubConnectionString $server $Database $certificateFile))
    $env:DAHUB_MIGRATION_CONNECTION_FILE = $migration
    Push-Location $script:DaHubRoot
    try {
        dotnet tool restore | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'dotnet tool restore failed.' }
        dotnet ef database update --project src/DaHub.Infrastructure
        if ($LASTEXITCODE -ne 0) { throw 'Applying the DaHub migrations failed.' }
    } finally { Pop-Location }
} finally {
    Remove-Item Env:DAHUB_MIGRATION_CONNECTION_FILE -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $migration -ErrorAction SilentlyContinue
}

if ($RuntimeAccount) {
    Invoke-DaHubSql (@('grant', $server, $certificateFile, $Database, (Join-Path $PSScriptRoot 'sql/grant-runtime.sql')) + $RuntimeAccount)
}

# --- 5. Connection files --------------------------------------------------------------
[IO.File]::WriteAllText((Join-Path $secrets 'runtime-connection'), (New-DaHubConnectionString $server $Database $certificateFile))
[IO.File]::WriteAllText((Join-Path $secrets 'admin-connection'), (New-DaHubConnectionString $server 'master' $certificateFile))
Write-Host "SQL setup complete. Runtime connection: $(Join-Path $secrets 'runtime-connection')"
if ($EnableSqlLogins) { Write-Host 'SQL logins are enabled for ./scripts/test-dev-database.ps1; sa stays disabled.' }
