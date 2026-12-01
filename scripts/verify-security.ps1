#Requires -Version 7.3
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$scanner = (Get-Command gitleaks -CommandType Application -ErrorAction Stop).Source
$stage = Join-Path ([IO.Path]::GetTempPath()) ('dahub-security-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
Push-Location $root
try {
    # Scan tracked and non-ignored working files. Never copy ignored local secrets or tool output.
    $contents = git -c core.quotePath=false ls-files --cached --others --exclude-standard -z
    foreach ($relative in (($contents -join "`n") -split "`0" | Where-Object { $_ } | Sort-Object -Unique)) {
        if (-not (Test-Path -LiteralPath $relative -PathType Leaf)) { continue }
        $source = Get-Item -LiteralPath $relative -Force
        if ($source.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'The source scan requires regular workspace files.'
        }
        $target = Join-Path $stage $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
        Copy-Item -LiteralPath $source.FullName -Destination $target
    }
    $config = Join-Path $root '.gitleaks.toml'
    & $scanner dir $stage --config $config --redact=100 --exit-code 1
    & $scanner git $root --config $config --redact=100 --exit-code 1 --log-opts=--all

    dotnet restore DaHub.slnx --force --no-cache -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low
    $npm = & (Join-Path $PSScriptRoot 'initialize-verification-npm.ps1')
    Push-Location src/dahub-web
    try {
        node $npm audit --package-lock-only --audit-level=high
        node $npm ci --ignore-scripts --no-audit --no-fund
        node $npm run security:picomatch
    }
    finally { Pop-Location }
}
finally {
    Pop-Location
    $resolved = (Resolve-Path -LiteralPath $stage).Path
    if ($resolved -cne [IO.Path]::GetFullPath($stage) -or ((Get-Item -LiteralPath $stage).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected source scan directory.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
