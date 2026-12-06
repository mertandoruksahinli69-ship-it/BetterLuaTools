param([switch]$InstallTestRuntime)
$ErrorActionPreference = 'Stop'
$prepareRoot = Split-Path -Parent $PSScriptRoot
$prepareTools = Join-Path $prepareRoot '.tools/release-inputs'
$prepareDist = Join-Path $prepareRoot 'dist'
New-Item -ItemType Directory -Path $prepareTools, $prepareDist -Force | Out-Null

function Get-VerifiedInput([string]$Url, [string]$Path, [string]$Sha256) {
    if (-not (Test-Path -LiteralPath $Path)) { Invoke-WebRequest -Uri $Url -OutFile $Path }
    if ((Get-FileHash -LiteralPath $Path).Hash -ne $Sha256) { throw "Build input hash mismatch: $Path" }
}
$prepareInno = Join-Path $prepareTools 'innosetup-7.1.0-x64.exe'
$prepareExtract = Join-Path $prepareTools 'innoextract-1.13.0.exe'
Get-VerifiedInput 'https://github.com/jrsoftware/issrc/releases/download/is-7_1_0/innosetup-7.1.0-x64.exe' $prepareInno '0362A383ED217D4C4239B5933866DD96D3EB2102737DA92F80F6057A4B40DF2F'
Get-VerifiedInput 'https://github.com/crazy-max/innoextract/releases/download/v1.13.0/innoextract-windows-amd64.exe' $prepareExtract '5700FB1E82E6812BB341B964470537161E07A127D29EECFE176F5198CF215A59'
$prepareCompiler = Join-Path $prepareRoot '.tools/inno7/app/ISCC.exe'
if (-not (Test-Path -LiteralPath $prepareCompiler)) {
    & $prepareExtract -s -e -d (Join-Path $prepareRoot '.tools/inno7') $prepareInno
    if ($LASTEXITCODE -ne 0) { throw 'Compiler extraction failed.' }
}
if ((Get-AuthenticodeSignature -LiteralPath $prepareCompiler).Status -ne 'Valid') { throw 'Compiler signature invalid.' }
$prepareRuntime = Join-Path $prepareRoot '.tools/old-setup/tmp/MicrosoftEdgeWebView2RuntimeInstallerX64.exe'
if (-not (Test-Path -LiteralPath $prepareRuntime) -or (Get-Item -LiteralPath $prepareRuntime).Length -lt 50MB) {
    New-Item -ItemType Directory -Path (Split-Path -Parent $prepareRuntime) -Force | Out-Null
    Invoke-WebRequest 'https://go.microsoft.com/fwlink/?LinkId=2124701' -OutFile $prepareRuntime
}
if ((Get-Item -LiteralPath $prepareRuntime).Length -lt 50MB) { throw 'Expected full x64 offline runtime, not the online bootstrapper.' }
$prepareSignature = Get-AuthenticodeSignature -LiteralPath $prepareRuntime
if ($prepareSignature.Status -ne 'Valid' -or $prepareSignature.SignerCertificate.Subject -notmatch 'Microsoft Corporation') {
    throw 'WebView2 installer signature invalid.'
}
if ($InstallTestRuntime) {
    $prepareProcess = Start-Process -FilePath $prepareRuntime -ArgumentList '/silent','/install' -WindowStyle Hidden -Wait -PassThru
    if ($prepareProcess.ExitCode -notin 0,3010,1641) { throw "WebView2 install failed: $($prepareProcess.ExitCode)" }
}

# Redistribution sources and licences are already embedded in the pinned native bundles.
Add-Type -AssemblyName System.IO.Compression.FileSystem
foreach ($prepareBundle in @('BetterSteamTools-v1.0.4','OpenSteamTool-1.4.8','SteamPlugin-v2.2')) {
    $prepareZip = [IO.Compression.ZipFile]::OpenRead((Join-Path $prepareRoot "src/LuaToolsGui/Resources/$prepareBundle.zip"))
    try {
        foreach ($prepareEntry in $prepareZip.Entries) {
            if ($prepareEntry.Name -like '*-source.zip' -or $prepareEntry.Name -eq 'LICENSE.txt') {
                $prepareName = if ($prepareEntry.Name -eq 'LICENSE.txt') { "$prepareBundle-LICENSE.txt" } else { $prepareEntry.Name }
                [IO.Compression.ZipFileExtensions]::ExtractToFile($prepareEntry, (Join-Path $prepareDist $prepareName), $true)
            }
        }
    } finally { $prepareZip.Dispose() }
}
Copy-Item -LiteralPath (Join-Path $prepareRoot 'RELEASE-VERIFICATION.md') -Destination (Join-Path $prepareDist 'DOGRULAMA.md') -Force
Write-Output 'Verified compiler, Microsoft runtime, bundled sources and licences prepared.'
