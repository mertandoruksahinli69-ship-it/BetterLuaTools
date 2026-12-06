param([string]$Application, [string]$InnoCompiler, [string]$WebViewInstaller)
$ErrorActionPreference = 'Stop'
$updaterRoot = Split-Path -Parent $PSScriptRoot
if (-not $Application) { $Application = Join-Path $updaterRoot 'dist/BetterLuaTools.exe' }
if (-not $InnoCompiler) { $InnoCompiler = Join-Path $updaterRoot '.tools/inno7/app/ISCC.exe' }
if (-not $WebViewInstaller) { $WebViewInstaller = Join-Path $updaterRoot '.tools/old-setup/tmp/MicrosoftEdgeWebView2RuntimeInstallerX64.exe' }
$updaterFixture = Join-Path $updaterRoot ('.tools/updater-fixture/' + [guid]::NewGuid().ToString('N'))
$updaterPayload = Join-Path $updaterFixture 'payload'
$updaterInstalled = Join-Path $updaterFixture 'installed'
New-Item -ItemType Directory -Path $updaterPayload,$updaterInstalled -Force | Out-Null
$updaterTarget = Join-Path $updaterInstalled 'BetterLuaTools.exe'
$updaterSource = Join-Path $updaterFixture 'Fixture.cs'
$updaterCsc = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
foreach ($updaterVersion in 1..2) {
    [IO.File]::WriteAllText($updaterSource, @"
using System;
using System.IO;
using System.Reflection;
[assembly: AssemblyVersion("1.0.$updaterVersion.0")]
[assembly: AssemblyInformationalVersion("1.0.$updaterVersion")]
internal static class Fixture {
    private static void Main(string[] args) {
        if (args.Length > 0 && args[0] == "--fixture-parent") { System.Threading.Thread.Sleep(2500); return; }
        File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "resumed.txt"), "$updaterVersion " + string.Join(" ",args));
    }
}
"@)
    $updaterOutput = if ($updaterVersion -eq 1) { $updaterTarget } else { Join-Path $updaterPayload 'BetterLuaTools.exe' }
    & $updaterCsc /nologo /target:winexe "/out:$updaterOutput" $updaterSource
    if ($LASTEXITCODE -ne 0) { throw 'Updater fixture compilation failed.' }
}
& $InnoCompiler /Qp "/DPayloadDir=$updaterPayload" "/DUpgradeTestRoot=$updaterFixture" "/DWebViewInstaller=$WebViewInstaller" "/DSteamLauncher=$updaterTarget" /DSteamLauncherHash=fixture (Join-Path $PSScriptRoot 'BetterLuaTools.iss')
if ($LASTEXITCODE -ne 0) { throw 'Updater fixture installer compilation failed.' }
$updaterSetup = Join-Path $updaterFixture 'BetterLuaTools-Setup-x64.exe'
$updaterSentinel = Join-Path $updaterInstalled 'saved-profile.fixture'
[IO.File]::WriteAllText($updaterSentinel, 'Preserve settings, sessions, keys and Steam selections')
$updaterBefore = (Get-FileHash -LiteralPath $updaterSentinel).Hash
$updaterCredentials = @{}
foreach ($credentialName in @('auth.dat','settings.json','settings.json.bak')) {
    $credentialPath = Join-Path $updaterInstalled $credentialName
    if ($credentialName -eq 'auth.dat') {
        [IO.File]::WriteAllBytes($credentialPath, [byte[]](0..255)) # synthetic encrypted-session fixture
    } else {
        [IO.File]::WriteAllText($credentialPath, '{"HubcapApiKey":"fixture-key","SelectedMode":"Bst","ContinueAsGuest":false,"GuestName":"fixture"}')
    }
    $updaterCredentials[$credentialPath] = (Get-FileHash -LiteralPath $credentialPath).Hash
}
$updaterParent = Start-Process -FilePath $updaterTarget -ArgumentList '--fixture-parent' -WindowStyle Hidden -PassThru
$updaterTicks = $updaterParent.StartTime.ToUniversalTime().Ticks
$updaterStart = [Diagnostics.ProcessStartInfo]::new($Application)
$updaterStart.UseShellExecute = $false
$updaterStart.CreateNoWindow = $true
$updaterStart.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
foreach ($updaterArgument in @('--apply-update',[string]$updaterParent.Id,[string]$updaterTicks,$updaterTarget,$updaterSetup,(Get-FileHash -LiteralPath $updaterSetup).Hash)) {
    $updaterStart.ArgumentList.Add($updaterArgument)
}
$updaterProcess = [Diagnostics.Process]::Start($updaterStart)
if (-not $updaterProcess.WaitForExit(60000)) { throw 'Updater helper did not finish.' }
if ($updaterProcess.ExitCode -ne 0) { throw "Updater helper failed: $($updaterProcess.ExitCode)" }
$updaterResume = Join-Path $updaterInstalled 'resumed.txt'
$updaterDeadline = [DateTime]::UtcNow.AddSeconds(5)
while (-not (Test-Path -LiteralPath $updaterResume) -and [DateTime]::UtcNow -lt $updaterDeadline) { Start-Sleep -Milliseconds 100 }
if ((Get-Content -LiteralPath $updaterResume -Raw) -ne '2 --minimized --tray-locked') { throw 'Updated backend did not resume correctly.' }
if ((Get-FileHash -LiteralPath $updaterTarget).Hash -ne (Get-FileHash -LiteralPath (Join-Path $updaterPayload 'BetterLuaTools.exe')).Hash) { throw 'Target binary mismatch.' }
if ((Get-FileHash -LiteralPath $updaterSentinel).Hash -ne $updaterBefore) { throw 'Saved profile changed.' }
foreach ($credentialPath in $updaterCredentials.Keys) {
    if ((Get-FileHash -LiteralPath $credentialPath).Hash -ne $updaterCredentials[$credentialPath]) { throw "Saved session or API keys changed: $credentialPath" }
}
Write-Output "Detached updater passed: waited for old process, installed verified package, preserved profile, resumed new backend. Evidence: $updaterFixture"
