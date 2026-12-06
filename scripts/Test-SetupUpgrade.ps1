param([string]$InnoCompiler, [string]$WebViewInstaller)
$ErrorActionPreference = 'Stop'
$upgradeRepo = Split-Path -Parent $PSScriptRoot
if (-not $InnoCompiler) { $InnoCompiler = Join-Path $upgradeRepo '.tools/inno7/app/ISCC.exe' }
if (-not $WebViewInstaller) { $WebViewInstaller = Join-Path $upgradeRepo '.tools/old-setup/tmp/MicrosoftEdgeWebView2RuntimeInstallerX64.exe' }
$upgradeFixture = Join-Path $upgradeRepo ('.tools/upgrade-fixture/' + [guid]::NewGuid().ToString('N'))
$upgradePayload = Join-Path $upgradeFixture 'payload'
$upgradeInstall = Join-Path $upgradeFixture 'installed'
New-Item -ItemType Directory -Path $upgradePayload, $upgradeInstall -Force | Out-Null
$upgradeCompiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$upgradeSource = Join-Path $upgradeFixture 'Fixture.cs'
$upgradeApp = Join-Path $upgradePayload 'BetterLuaTools.exe'
$upgradeSentinels = @{}
foreach ($upgradeIndex in 0..6) {
    $upgradeProfile = Join-Path $upgradeFixture ([string]$upgradeIndex)
    New-Item -ItemType Directory -Path $upgradeProfile -Force | Out-Null
    $upgradeSentinel = Join-Path $upgradeProfile 'settings-and-session.fixture'
    [IO.File]::WriteAllText($upgradeSentinel, "Preserved fixture $upgradeIndex")
    $upgradeSentinels[$upgradeSentinel] = (Get-FileHash -LiteralPath $upgradeSentinel).Hash
}
foreach ($upgradeVersion in 1..2) {
    [IO.File]::WriteAllText($upgradeSource, @"
using System.Reflection;
[assembly: AssemblyVersion("1.0.$upgradeVersion.0")]
[assembly: AssemblyInformationalVersion("1.0.$upgradeVersion")]
internal static class Fixture { private static void Main() { } }
"@)
    & $upgradeCompiler /nologo /target:winexe "/out:$upgradeApp" $upgradeSource
    if ($LASTEXITCODE -ne 0) { throw 'Fixture compilation failed.' }
    & $InnoCompiler /Qp "/DPayloadDir=$upgradePayload" "/DUpgradeTestRoot=$upgradeFixture" "/DWebViewInstaller=$WebViewInstaller" "/DSteamLauncher=$upgradeApp" /DSteamLauncherHash=fixture (Join-Path $PSScriptRoot 'BetterLuaTools.iss')
    if ($LASTEXITCODE -ne 0) { throw 'Upgrade fixture setup compilation failed.' }
    $upgradeSetup = Join-Path $upgradeFixture 'BetterLuaTools-Setup-x64.exe'
    $upgradeLog = Join-Path $upgradeFixture "setup-$upgradeVersion.log"
    $upgradeProcess = Start-Process -FilePath $upgradeSetup -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/DIR=`"$upgradeInstall`"", "/LOG=`"$upgradeLog`"") -WindowStyle Hidden -PassThru -Wait
    if ($upgradeProcess.ExitCode -ne 0) { throw "Fixture setup failed ($($upgradeProcess.ExitCode)); see $upgradeLog" }
    if ((Get-FileHash -LiteralPath (Join-Path $upgradeInstall 'BetterLuaTools.exe')).Hash -ne (Get-FileHash -LiteralPath $upgradeApp).Hash) { throw 'Installed EXE did not update.' }
    foreach ($upgradeSentinel in $upgradeSentinels.Keys) {
        if ((Get-FileHash -LiteralPath $upgradeSentinel).Hash -ne $upgradeSentinels[$upgradeSentinel]) { throw "User data changed: $upgradeSentinel" }
    }
    if (-not (Select-String -LiteralPath $upgradeLog -SimpleMatch 'all user profiles and startup preferences preserved' -Quiet)) { throw 'Preservation path was not executed.' }
    Write-Output "Upgrade fixture version $upgradeVersion passed; EXE replaced and seven profile/session fixtures preserved."
}
Write-Output "Upgrade fixture evidence: $upgradeFixture"
