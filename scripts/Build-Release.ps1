param(
    [string]$Dotnet,
    [string]$InnoCompiler,
    [string]$WebViewInstaller
)
$ErrorActionPreference = 'Stop'
$releaseRoot = Split-Path -Parent $PSScriptRoot
if (-not $Dotnet) {
    $Dotnet = Join-Path $releaseRoot '.tools/dotnet/dotnet.exe'
    if (-not (Test-Path -LiteralPath $Dotnet)) { $Dotnet = (Get-Command dotnet -ErrorAction Stop).Source }
}
if (-not $InnoCompiler) { $InnoCompiler = Join-Path $releaseRoot '.tools/inno7/app/ISCC.exe' }
if (-not $WebViewInstaller) { $WebViewInstaller = Join-Path $releaseRoot '.tools/old-setup/tmp/MicrosoftEdgeWebView2RuntimeInstallerX64.exe' }
foreach ($releaseInput in @($Dotnet, $InnoCompiler, $WebViewInstaller)) {
    if (-not (Test-Path -LiteralPath $releaseInput)) { throw "Missing build input: $releaseInput" }
}
$releaseSignature = Get-AuthenticodeSignature -LiteralPath $WebViewInstaller
if ((Get-Item -LiteralPath $WebViewInstaller).Length -lt 50MB) { throw 'Full offline WebView2 runtime required; bootstrapper rejected.' }
if ($releaseSignature.Status -ne 'Valid' -or $releaseSignature.SignerCertificate.Subject -notmatch 'Microsoft Corporation') {
    throw 'The offline WebView2 installer must have a valid Microsoft signature.'
}
$releaseDist = Join-Path $releaseRoot 'dist'
$releaseStage = Join-Path $releaseRoot 'build/release-stage'
New-Item -ItemType Directory -Path $releaseDist, $releaseStage -Force | Out-Null
& $Dotnet publish (Join-Path $releaseRoot 'src/LuaToolsGui/LuaToolsGui.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $releaseStage --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw 'Application publish failed.' }
Copy-Item -LiteralPath (Join-Path $releaseStage 'BetterLuaTools.exe') -Destination $releaseDist -Force
$releaseCsc = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$releaseLauncher = Join-Path $releaseStage 'SteamLauncher.exe'
& $releaseCsc /nologo /target:winexe /platform:anycpu /optimize+ "/out:$releaseLauncher" (Join-Path $PSScriptRoot 'SteamLauncher.cs')
if ($LASTEXITCODE -ne 0) { throw 'Steam launcher compilation failed.' }
& $releaseCsc /nologo /target:winexe /platform:anycpu /optimize+ /r:System.Windows.Forms.dll "/win32icon:$(Join-Path $releaseRoot 'src/LuaToolsGui/icon.ico')" "/out:$(Join-Path $releaseDist 'BetterLuaTools-Uninstall.exe')" (Join-Path $PSScriptRoot 'UninstallLauncher.cs')
if ($LASTEXITCODE -ne 0) { throw 'Uninstall launcher compilation failed.' }
$releaseLauncherHash = (Get-FileHash -LiteralPath $releaseLauncher).Hash
& $InnoCompiler /Qp "/DWebViewInstaller=$WebViewInstaller" "/DSteamLauncher=$releaseLauncher" "/DSteamLauncherHash=$releaseLauncherHash" (Join-Path $PSScriptRoot 'BetterLuaTools.iss')
if ($LASTEXITCODE -ne 0) { throw 'Setup compilation failed.' }
& (Join-Path $PSScriptRoot 'Package-Release.ps1')
Write-Output "Created $(Join-Path $releaseDist 'BetterLuaTools-Setup-x64.exe')"
