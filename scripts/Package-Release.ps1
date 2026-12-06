$ErrorActionPreference = 'Stop'
$packageRoot = Split-Path -Parent $PSScriptRoot
$packageDist = Join-Path $packageRoot 'dist'
$packageFiles = @(
    (Join-Path $packageDist 'BetterLuaTools.exe'),
    (Join-Path $packageRoot 'LICENSE'),
    (Join-Path $packageDist 'BetterSteamTools-v1.0.4-source.zip'),
    (Join-Path $packageDist 'BetterSteamTools-v1.0.4-LICENSE.txt'),
    (Join-Path $packageDist 'OpenSteamTool-1.4.8-source.zip'),
    (Join-Path $packageDist 'OpenSteamTool-1.4.8-LICENSE.txt'),
    (Join-Path $packageDist 'LTSP-v2.2-source.zip'),
    (Join-Path $packageDist 'DOGRULAMA.md')
)
Compress-Archive -LiteralPath $packageFiles -DestinationPath (Join-Path $packageDist 'BetterLuaTools-Portable-x64.zip') -Force
$packageSums = Get-ChildItem -LiteralPath $packageDist -File |
    Where-Object Extension -In @('.exe', '.zip') | Sort-Object Name | ForEach-Object {
        "{0}  {1}" -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash, $_.Name
    }
$packageSums | Set-Content -LiteralPath (Join-Path $packageDist 'SHA256SUMS.txt') -Encoding ascii
Write-Output 'Portable ZIP and SHA256SUMS.txt updated.'
