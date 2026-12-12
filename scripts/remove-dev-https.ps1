#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
foreach ($port in 4200, 5081) {
    if ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port -contains $port) {
        throw 'Stop the native DaHub API and frontend before removing their development certificate.'
    }
}
& (Join-Path $PSScriptRoot 'manage-dev-https.ps1') -Action Remove
