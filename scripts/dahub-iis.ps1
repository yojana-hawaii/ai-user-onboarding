#Requires -Version 7.0

function Assert-DaHubIisSiteLogging([string]$Mode) {
    if ($Mode -notin @('Site', '0')) {
        throw 'Okta publishing requires site-level IIS logging. Centralized IIS logs cannot be redacted by this script.'
    }
}

function Assert-DaHubDedicatedPool($Manager, $Pool, [string]$SiteName) {
    if ($Pool.ProcessModel.IdentityType -ne 'ApplicationPoolIdentity') {
        throw "IIS pool '$($Pool.Name)' must use ApplicationPoolIdentity. Choose a dedicated -PoolName."
    }
    foreach ($site in $Manager.Sites) {
        foreach ($application in $site.Applications) {
            if ($application.ApplicationPoolName -eq $Pool.Name -and ($site.Name -ne $SiteName -or $application.Path -ne '/')) {
                throw "IIS pool '$($Pool.Name)' is in use by '$($site.Name)$($application.Path)'. Choose a dedicated -PoolName."
            }
        }
    }
}

function Set-DaHubIisFirewallRule([string]$Name, [string]$DisplayName, [int]$Port, [string[]]$Clients) {
    $parameters = @{
        Name          = $Name
        Direction     = 'Inbound'
        Protocol      = 'TCP'
        LocalPort     = $Port
        RemoteAddress = $Clients
        Enabled       = 'True'
        Action        = 'Allow'
    }
    if (Get-NetFirewallRule -Name $Name -ErrorAction SilentlyContinue) {
        Set-NetFirewallRule @parameters
    } else {
        New-NetFirewallRule @parameters -DisplayName $DisplayName | Out-Null
    }
}

function Assert-DaHubIisResponses([Net.Http.HttpClient]$Client, [string]$Origin, [bool]$UseDatabase) {
    $httpUrl = 'http://' + ([uri]$Origin).Authority + '/api/health/live?probe=1'
    $expectedLocation = "$Origin/api/health/live?probe=1"
    $redirect = $Client.GetAsync($httpUrl, [Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
    try {
        if ([int]$redirect.StatusCode -ne 301 -or $redirect.Headers.Location?.OriginalString -cne $expectedLocation) {
            throw "HTTP must return 301 to $expectedLocation."
        }
    } finally { $redirect.Dispose() }
    Write-Host 'HTTP redirect: 301 to the same HTTPS path and query.'

    $probes = [ordered]@{
        '/api/health/live'  = 200
        '/api/health/ready' = if ($UseDatabase) { 200 } else { 503 }
    }
    foreach ($probe in $probes.GetEnumerator()) {
        $uri = $Origin + $probe.Key
        $response = $Client.GetAsync($uri, [Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
        try {
            if ([int]$response.StatusCode -ne $probe.Value) {
                throw "$uri returned $([int]$response.StatusCode), expected $($probe.Value)."
            }
            Write-Host "$uri -> $([int]$response.StatusCode)"
        } finally { $response.Dispose() }
    }
}
