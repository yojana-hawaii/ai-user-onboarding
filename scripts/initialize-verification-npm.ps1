#Requires -Version 7.3
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Join-Path (Split-Path -Parent $PSScriptRoot) '.tools/verification-npm'
$version = '11.21.1'
$integrity = 'sha512-JroBFEmaejC7szGSfqOhF1QZHLKvX2wTA1+fWyfkpy3BjzdQKNPLKa2FtgeKVUDy5/UPUNkXEeCHJ5ZRBMLTVA=='
$prefix = Join-Path $root ('npm-' + $version + '-' + [guid]::NewGuid().ToString('N'))
$patches = Join-Path $prefix 'patches'
$npm = if ($IsWindows) { 'npm.cmd' } else { 'npm' }

# Patch a project-local tool copy. System npm remains untouched.
& $npm install --prefix $prefix --ignore-scripts --no-audit --no-fund --save-exact "npm@$version" | Out-Host
$modules = Join-Path $prefix 'node_modules/npm/node_modules'
$cli = Join-Path $prefix 'node_modules/npm/bin/npm-cli.js'
node $cli install --prefix $patches --ignore-scripts --no-audit --no-fund --save-exact 'undici@6.29.1' 'picomatch@npm:@ryotsu/picomatch@4.0.7-a' 'minimatch@11.0.12' | Out-Host
$lock = Get-Content -LiteralPath (Join-Path $patches 'package-lock.json') -Raw | ConvertFrom-Json -AsHashtable
if ($lock.packages['node_modules/picomatch'].integrity -cne $integrity) { throw 'Unexpected picomatch distribution integrity.' }
if ($lock.packages['node_modules/minimatch'].integrity -cne 'sha512-dGyog28vhmnAFXZovYZ1g2HRZoWBXiVSkNSttBGkPU/1u33JN7ZX/iY+xsXbrDcTkkFfeG9kLrJ89IuHZvoxRg==') {
    throw 'Unexpected minimatch distribution integrity.'
}
foreach ($package in @('undici', 'tinyglobby/node_modules/picomatch', 'minimatch')) {
    $destination = Join-Path $modules $package
    $source = Join-Path $patches ('node_modules/' + ($package.Split('/')[-1]))
    # Replace only the named packages in this verification tool copy.
    if (Test-Path -LiteralPath $destination) {
        $resolved = (Resolve-Path -LiteralPath $destination).Path
        $expected = [IO.Path]::GetFullPath($destination)
        if ($resolved -cne $expected -or ((Get-Item -LiteralPath $destination).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected npm dependency path.'
        }
        Remove-Item -LiteralPath $resolved -Recurse
    }
    New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
    Move-Item -LiteralPath $source -Destination $destination
}
$scope = Join-Path $modules 'minimatch/node_modules/@isaacs'
New-Item -ItemType Directory -Path $scope -Force | Out-Null
Move-Item -LiteralPath (Join-Path $patches 'node_modules/@isaacs/nonrecursive-glob-match') -Destination $scope
$cli
