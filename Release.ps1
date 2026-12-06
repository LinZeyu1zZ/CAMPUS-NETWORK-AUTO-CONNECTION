param([string]$Version = '1.0.0')
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a semantic version such as 1.0.0.' }
& (Join-Path $PSScriptRoot 'Build.ps1') -Test
& (Join-Path $PSScriptRoot 'Build.ps1')
$dist = Join-Path $PSScriptRoot 'dist'
$packageName = "CAMPUS-NETWORK-AUTO-CONNECTION-v$Version-windows-x64"
$package = Join-Path $dist $packageName
New-Item -ItemType Directory -Path $package -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'CAMPUS NETWORK AUTO CONNECTION.exe') -Destination $package -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $package -Force
$zip = Join-Path $dist "$packageName.zip"
Compress-Archive -LiteralPath (Join-Path $package 'CAMPUS NETWORK AUTO CONNECTION.exe'), (Join-Path $package 'README.md') -DestinationPath $zip -Force
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $packageName.zip" | Set-Content -LiteralPath (Join-Path $dist 'SHA256SUMS.txt') -Encoding ASCII
Get-Item -LiteralPath $zip
