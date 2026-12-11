#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows) { throw 'The setup ACL checks require Windows.' }
. (Join-Path $PSScriptRoot 'dahub-env.ps1')
. (Join-Path $PSScriptRoot 'dahub-iis.ps1')

function Assert-Rejected([scriptblock]$Action, [string]$Message) {
    try { & $Action }
    catch {
        if ($_.Exception.Message -notlike "*$Message*") { throw }
        return
    }
    throw "Expected failure: $Message"
}

$testParent = Join-Path $script:DaHubRoot 'artifacts'
New-Item -ItemType Directory -Path $testParent -Force | Out-Null
$fixture = Join-Path $testParent ('dahub-setup-test-' + [guid]::NewGuid())
$existing = Join-Path $fixture 'existing'
$newFile = Join-Path $fixture 'new'
$caller = [Security.Principal.WindowsIdentity]::GetCurrent()
$staleSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-11')
$expectedSids = @('S-1-5-18', 'S-1-5-32-544', $caller.User.Value | Sort-Object -Unique)
try {
    New-Item -ItemType Directory -Path $fixture | Out-Null
    [IO.File]::WriteAllText($existing, 'synthetic fixture')
    foreach ($path in $fixture, $existing) {
        $acl = Get-Acl -LiteralPath $path
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($staleSid, 'ReadAndExecute', 'Allow'))
        Set-Acl -LiteralPath $path -AclObject $acl
        if ($staleSid -notin (Get-Acl -LiteralPath $path).GetAccessRules($true, $false, [Security.Principal.SecurityIdentifier]).IdentityReference) {
            throw 'The fixture did not acquire the stale explicit grant.'
        }
    }
    Protect-DaHubDirectory $fixture -ModifyAccounts @($caller.Name) -FileNames @('existing', 'new')
    [IO.File]::WriteAllText($newFile, 'synthetic fixture')
    Protect-DaHubDirectory $fixture -ModifyAccounts @($caller.Name) -FileNames @('existing')
    foreach ($path in $fixture, $existing, $newFile) {
        $acl = Get-Acl -LiteralPath $path
        $sids = $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]).IdentityReference.Value
        if (Compare-Object $expectedSids @($sids | Sort-Object -Unique)) { throw "Unexpected access rules on $path." }
    }
    if (-not (Get-Acl -LiteralPath $existing).AreAccessRulesProtected) { throw 'The old file must have a protected ACL.' }
    if ((Get-Acl -LiteralPath $newFile).AreAccessRulesProtected) { throw 'The new file must inherit the directory ACL.' }
    Write-Output 'PASS: removed stale explicit grants from the directory and existing file and verified inheritance for new files.'
} finally {
    foreach ($path in $existing, $newFile, $fixture) {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
    }
}

Assert-DaHubIisSiteLogging 'Site'
Assert-DaHubIisSiteLogging '0'
foreach ($mode in 'CentralW3C', '2', 'CentralBinary', '1', '') {
    Assert-Rejected { Assert-DaHubIisSiteLogging $mode } 'requires site-level IIS logging'
}
Write-Output 'PASS: Okta publishing accepts site logging and rejects centralized or unknown logging modes.'

$settingsFixture = Join-Path $testParent ('dahub-settings-test-' + [guid]::NewGuid())
$oldAppData = $env:APPDATA
try {
    $fixtureScripts = Join-Path $settingsFixture 'scripts'
    $fixtureProject = Join-Path $settingsFixture 'src/DaHub.API'
    $fixtureSecrets = Join-Path $settingsFixture '.secrets'
    $env:APPDATA = Join-Path $settingsFixture 'appdata'
    $secretId = 'dahub-settings-test-' + [guid]::NewGuid()
    $store = Join-Path $env:APPDATA "Microsoft/UserSecrets/$secretId"
    New-Item -ItemType Directory -Path $fixtureScripts, $fixtureProject, $store -Force | Out-Null
    foreach ($name in 'configure-dev-settings.ps1', 'dahub-env.ps1') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $fixtureScripts
    }
    Protect-DaHubDirectory $fixtureSecrets -ModifyAccounts @($caller.Name)
    [IO.File]::WriteAllText((Join-Path $fixtureProject 'DaHub.API.csproj'), @"
<Project Sdk="Microsoft.NET.Sdk">
    <PropertyGroup><TargetFramework>net10.0</TargetFramework><UserSecretsId>$secretId</UserSecretsId></PropertyGroup>
</Project>
"@)
    $savedSettings = Join-Path $store 'secrets.json'
    [IO.File]::WriteAllText($savedSettings, '{"Okta:Enabled":"true","Okta:ClientSecretFile":"synthetic-old-path"}')
    $configure = Join-Path $fixtureScripts 'configure-dev-settings.ps1'
    & $configure
    $settings = Get-Content -LiteralPath $savedSettings -Raw | ConvertFrom-Json -AsHashtable
    if ($settings['Okta:Enabled'] -ne 'false') { throw 'Missing inputs left Okta enabled.' }

    [IO.File]::WriteAllText((Join-Path $settingsFixture '.env'), "DAHUB_OKTA_ISSUER=https://example.test/oauth2/default`nDAHUB_OKTA_CLIENT_ID=synthetic-client`n")
    [IO.File]::WriteAllText((Join-Path $fixtureSecrets 'okta-client-secret'), 'synthetic-test-secret')
    & $configure
    $settings = Get-Content -LiteralPath $savedSettings -Raw | ConvertFrom-Json -AsHashtable
    if ($settings['Okta:Enabled'] -ne 'true' -or $settings['Okta:ClientSecretFile'] -ne '' -or
        $settings['Okta:ClientSecret'] -ne 'synthetic-test-secret') {
        throw 'Complete input did not leave exactly one effective Okta secret source.'
    }
    Write-Output 'PASS: native setup disables stale Okta settings and clears the old file source when re-enabled.'
} finally {
    $env:APPDATA = $oldAppData
    if (Test-Path -LiteralPath $settingsFixture) {
        $resolved = (Resolve-Path -LiteralPath $settingsFixture).Path
        if ($resolved -ne [IO.Path]::GetFullPath($settingsFixture) -or
            -not $resolved.StartsWith([IO.Path]::GetFullPath($testParent) + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'The settings fixture escaped its test directory.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}

$pool = [pscustomobject]@{
    Name = 'DaHubTest'
    ProcessModel = [pscustomobject]@{ IdentityType = 'ApplicationPoolIdentity' }
}
$application = [pscustomobject]@{ Path = '/'; ApplicationPoolName = $pool.Name }
$site = [pscustomobject]@{ Name = 'DaHubTest'; Applications = @($application) }
$manager = [pscustomobject]@{ Sites = @($site) }
Assert-DaHubDedicatedPool $manager $pool 'DaHubTest'
Assert-DaHubDedicatedPool ([pscustomobject]@{ Sites = @() }) $pool 'DaHubTest'
Assert-Rejected { Assert-DaHubDedicatedPool $manager $pool 'OtherSite' } 'is in use'
$application.Path = '/child'
Assert-Rejected { Assert-DaHubDedicatedPool $manager $pool 'DaHubTest' } 'is in use'
$application.Path = '/'
$pool.ProcessModel.IdentityType = 'LocalSystem'
Assert-Rejected { Assert-DaHubDedicatedPool $manager $pool 'DaHubTest' } 'must use ApplicationPoolIdentity'
Write-Output 'PASS: accepted a dedicated pool and rejected pools used by other applications or configured with another identity.'

& {
    $calls = [Collections.Generic.List[object]]::new()
    function Get-NetFirewallRule([string]$Name, [string]$ErrorAction) {
        if ($Name -eq 'DaHub-HTTP-In') { return $Name }
    }
    function Set-NetFirewallRule($Name, $Direction, $Protocol, $LocalPort, $RemoteAddress, $Enabled, $Action) {
        $calls.Add([pscustomobject]$PSBoundParameters)
    }
    function New-NetFirewallRule($Name, $DisplayName, $Direction, $Protocol, $LocalPort, $RemoteAddress, $Enabled, $Action) {
        $calls.Add([pscustomobject]$PSBoundParameters)
    }

    $clients = @('192.0.2.0/24', '2001:db8::/32')
    Set-DaHubIisFirewallRule 'DaHub-HTTP-In' 'HTTP for tests' 80 $clients
    Set-DaHubIisFirewallRule 'DaHub-HTTPS-In' 'HTTPS for tests' 443 $clients
    if ($calls.Count -ne 2 -or $calls[0].Name -ne 'DaHub-HTTP-In' -or $calls[0].LocalPort -ne 80 -or
        $calls[1].Name -ne 'DaHub-HTTPS-In' -or $calls[1].LocalPort -ne 443 -or $calls[1].DisplayName -ne 'HTTPS for tests') {
        throw 'Expected both DaHub firewall rules to be scoped to their own ports.'
    }
    foreach ($rule in $calls) {
        if ($rule.Direction -ne 'Inbound' -or $rule.Protocol -ne 'TCP' -or $rule.Action -ne 'Allow' -or
            $rule.Enabled -ne 'True' -or (Compare-Object $clients $rule.RemoteAddress)) {
            throw 'Expected an enabled inbound TCP allow rule scoped to the supplied clients.'
        }
    }
}
Write-Output 'PASS: firewall creation and updates target only the two DaHub rule names, ports and requested clients.'

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

public sealed class DaHubPublishProbeFixture : HttpMessageHandler
{
    public int RedirectStatus = 301;
    public string Location = "https://lab.example/api/health/live?probe=1";
    public int LiveStatus = 200;
    public int ReadyStatus = 200;
    public bool RejectTls;
    public readonly List<string> Requests = new List<string>();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri;
        Requests.Add(uri.AbsoluteUri);
        if (uri.Scheme == "http")
        {
            var response = new HttpResponseMessage((HttpStatusCode)RedirectStatus);
            if (!string.IsNullOrEmpty(Location)) response.Headers.Location = new Uri(Location);
            return Task.FromResult(response);
        }
        if (RejectTls) throw new HttpRequestException("Fixture TLS validation failure.");
        var status = uri.AbsolutePath == "/api/health/live" ? LiveStatus : ReadyStatus;
        return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
    }
}
'@

$probeFixture = [DaHubPublishProbeFixture]::new()
$probeClient = [Net.Http.HttpClient]::new($probeFixture)
try {
    $origin = 'https://lab.example'
    Assert-DaHubIisResponses $probeClient $origin $true
    $expectedRequests = @('http://lab.example/api/health/live?probe=1', "$origin/api/health/live", "$origin/api/health/ready")
    if (($probeFixture.Requests -join ',') -cne ($expectedRequests -join ',')) { throw 'Unexpected probe order or addresses.' }
    $probeFixture.ReadyStatus = 503
    Assert-DaHubIisResponses $probeClient $origin $false
    Assert-Rejected { Assert-DaHubIisResponses $probeClient $origin $true } 'returned 503, expected 200'
    $probeFixture.LiveStatus = 500
    Assert-Rejected { Assert-DaHubIisResponses $probeClient $origin $false } 'returned 500, expected 200'
    $probeFixture.LiveStatus = 302
    Assert-Rejected { Assert-DaHubIisResponses $probeClient $origin $false } 'returned 302, expected 200'
    $probeFixture.LiveStatus = 200
    $probeFixture.Location = "$origin/api/health/live"
    Assert-Rejected { Assert-DaHubIisResponses $probeClient $origin $false } 'HTTP must return 301'
    $probeFixture.Location = $null
    Assert-Rejected { Assert-DaHubIisResponses $probeClient $origin $false } 'HTTP must return 301'
    $probeFixture.Location = "$origin/api/health/live?probe=1"
    $probeFixture.RedirectStatus = 200
    Assert-Rejected { Assert-DaHubIisResponses $probeClient $origin $false } 'HTTP must return 301'
    $probeFixture.RedirectStatus = 301
    $probeFixture.RejectTls = $true
    Assert-Rejected { Assert-DaHubIisResponses $probeClient $origin $false } 'Fixture TLS validation failure'
    Write-Output 'PASS: publish probes require exact HTTP redirects, expected HTTPS health status and TLS validation.'
} finally { $probeClient.Dispose() }
