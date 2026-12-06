; Build with Inno Setup 7 (ISCC). Only build-time inputs refer to the repository.
; Example: ISCC /DWebViewInstaller="C:\packages\MicrosoftEdgeWebView2RuntimeInstallerX64.exe" scripts\BetterLuaTools.iss
#define RepoRoot AddBackslash(SourcePath) + ".."
#ifndef PayloadDir
  #define PayloadDir RepoRoot + "\dist"
#endif
#ifndef WebViewInstaller
  #error WebViewInstaller must point to Microsoft's signed x64 Evergreen Standalone Installer.
#endif
#if !FileExists(PayloadDir + "\BetterLuaTools.exe")
  #error Publish BetterLuaTools.exe before compiling Setup.
#endif
#if !FileExists(WebViewInstaller)
  #error The offline WebView2 Runtime installer was not found.
#endif
#ifndef SteamLauncher
  #error SteamLauncher must point to the compiled scripts/SteamLauncher.cs compatibility starter.
#endif
#ifndef SteamLauncherHash
  #error SteamLauncherHash must be the SHA256 of that starter.
#endif
#ifndef UpgradeTestRoot
#if !FileExists(PayloadDir + "\BetterLuaTools-Uninstall.exe")
  #error Compile scripts/UninstallLauncher.cs before compiling Setup.
#endif
#endif
#define AppVersion GetStringFileInfo(PayloadDir + "\BetterLuaTools.exe", "ProductVersion")

[Setup]
#ifdef UpgradeTestRoot
AppId=BetterLuaToolsUpgradeFixture
Uninstallable=no
#else
AppId={{A2D12E6B-346B-48EB-A130-0A45839BFB65}
#endif
AppName=BetterLuaTools
AppVersion={#AppVersion}
AppPublisher=BetterLuaTools
DefaultDirName={localappdata}\Programs\BetterLuaTools
DefaultGroupName=BetterLuaTools
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
SetupMutex=BetterLuaTools.Setup
CloseApplications=force
RestartApplications=no
DisableProgramGroupPage=yes
LicenseFile={#RepoRoot}\LICENSE
SetupIconFile={#RepoRoot}\src\LuaToolsGui\icon.ico
UninstallDisplayIcon={app}\BetterLuaTools.exe
#ifdef UpgradeTestRoot
OutputDir={#UpgradeTestRoot}
#else
OutputDir={#RepoRoot}\dist
#endif
OutputBaseFilename=BetterLuaTools-Setup-x64
Compression=lzma2/fast
SolidCompression=yes
DiskSpanning=no
WizardStyle=modern
SetupLogging=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "turkish"; MessagesFile: "compiler:Languages\Turkish.isl"

[CustomMessages]
english.UninstallApp=Uninstall BetterLuaTools
turkish.UninstallApp=BetterLuaTools kaldır
english.LaunchApp=Launch BetterLuaTools
turkish.LaunchApp=BetterLuaTools'u başlat
english.RuntimeInstalling=Installing Microsoft Edge WebView2 Runtime...
turkish.RuntimeInstalling=Microsoft Edge WebView2 Runtime kuruluyor...
english.RuntimeFailed=Microsoft Edge WebView2 Runtime could not be installed (code %1). Setup has not installed BetterLuaTools. See the Setup log for details.
turkish.RuntimeFailed=Microsoft Edge WebView2 Runtime kurulamadı (kod %1). BetterLuaTools kurulmadı. Ayrıntılar için kurulum günlüğüne bakın.

english.UpgradeNotice=Installs or updates BetterLuaTools in place. Settings, saved sign-in/API keys, profiles, local vault backups and Steam game files are preserved.
turkish.UpgradeNotice=BetterLuaTools kurulur veya mevcut kurulum güncellenir. Ayarlar, kayıtlı oturum/API anahtarları, profiller, yerel kasa yedekleri ve Steam oyun dosyaları korunur.
english.CloseAppFailed=BetterLuaTools is still running. Close it from the tray and retry Setup. User data has been preserved.
turkish.CloseAppFailed=BetterLuaTools hâlâ çalışıyor. Sistem tepsisinden kapatıp kurulumu tekrar çalıştırın. Kullanıcı verileri korundu.
english.IntegrationsNotice=On first install, Steam integrations are installed automatically if Steam is available. Updates preserve the selected engine and plugin choices. Steam may close and reopen; game files and Lua/manifests are preserved.
turkish.IntegrationsNotice=İlk kurulumda Steam varsa entegrasyonlar otomatik kurulur. Güncellemede seçili motor ve eklenti tercihleri korunur. Steam kapatılıp yeniden açılabilir; oyun dosyaları ve Lua/manifestler korunur.
english.IntegrationsFailed=BetterLuaTools was installed, but Steam integration could not be completed. See %%AppData%%\LuaToolsGui\setup-integration.log. Retry Setup as administrator if permission was denied.
turkish.IntegrationsFailed=BetterLuaTools kuruldu ancak Steam entegrasyonu tamamlanamadı. Ayrıntı: %%AppData%%\LuaToolsGui\setup-integration.log. Yetki reddedildiyse Setup'ı yönetici olarak yeniden çalıştırın.
english.IntegrationsSkipped=Steam was not found. BetterLuaTools is installed; Steam integrations can be installed from the app after Steam is installed.
turkish.IntegrationsSkipped=Steam bulunamadı. BetterLuaTools kuruldu; Steam kurulduktan sonra entegrasyonlar uygulama içinden kurulabilir.
[Files]
Source: "{#PayloadDir}\BetterLuaTools.exe"; DestDir: "{app}"; Flags: ignoreversion
#ifndef UpgradeTestRoot
Source: "{#PayloadDir}\BetterLuaTools-Uninstall.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#RepoRoot}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PayloadDir}\BetterSteamTools-v1.0.4-source.zip"; DestDir: "{app}\ThirdParty\BetterSteamTools"; Flags: ignoreversion
Source: "{#PayloadDir}\BetterSteamTools-v1.0.4-LICENSE.txt"; DestDir: "{app}\ThirdParty\BetterSteamTools"; Flags: ignoreversion
Source: "{#PayloadDir}\OpenSteamTool-1.4.8-source.zip"; DestDir: "{app}\ThirdParty\OpenSteamTool"; Flags: ignoreversion
Source: "{#PayloadDir}\OpenSteamTool-1.4.8-LICENSE.txt"; DestDir: "{app}\ThirdParty\OpenSteamTool"; Flags: ignoreversion
Source: "{#PayloadDir}\LTSP-v2.2-source.zip"; DestDir: "{app}\ThirdParty\LTSP"; Flags: ignoreversion
Source: "{#WebViewInstaller}"; DestName: "MicrosoftEdgeWebView2RuntimeInstallerX64.exe"; Flags: dontcopy
Source: "{#SteamLauncher}"; DestDir: "{localappdata}\LuaTools\current"; DestName: "LuaTools.exe"; Flags: ignoreversion uninsneveruninstall; Check: ShouldInstallSteamLauncher

#endif

[Icons]
#ifndef UpgradeTestRoot
Name: "{group}\{cm:UninstallApp}"; Filename: "{uninstallexe}"; WorkingDir: "{app}"
Name: "{group}\BetterLuaTools"; Filename: "{app}\BetterLuaTools.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\BetterLuaTools"; Filename: "{app}\BetterLuaTools.exe"; WorkingDir: "{app}"

[Registry]
Root: HKCU; Subkey: "Software\Classes\luatools"; ValueType: string; ValueName: ""; ValueData: "URL:BetterLuaTools Protocol"
Root: HKCU; Subkey: "Software\Classes\luatools"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\luatools\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\BetterLuaTools.exe"" ""%1"""
Root: HKCU; Subkey: "Software\BetterLuaTools"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKCU; Subkey: "Software\BetterLuaTools"; ValueType: string; ValueName: "SteamLauncherHash"; ValueData: "{#SteamLauncherHash}"; Flags: uninsdeletevalue; Check: ShouldInstallSteamLauncher

#endif

[Run]
#ifndef UpgradeTestRoot
Filename: "{app}\BetterLuaTools.exe"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent; Check: CanLaunchAfterInstall

#endif

[Code]
var
  InstallSteamLauncher: Boolean;
  ApplicationReady: Boolean;
  UpdatingExisting: Boolean;
  IntegrationsFailed: Boolean;
  IntegrationsSkipped: Boolean;
  ApplicationUpdateOnly: Boolean;

const
  RuntimeKey = 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';

function InitializeSetup: Boolean;
var
  Path, OwnedHash: String;
begin
  ApplicationUpdateOnly := ExpandConstant('{param:APPUPDATE|0}') = '1';
  Path := ExpandConstant('{localappdata}\LuaTools\current\LuaTools.exe');
  InstallSteamLauncher := not FileExists(Path);
  if not InstallSteamLauncher then
    if RegQueryStringValue(HKCU, 'Software\BetterLuaTools', 'SteamLauncherHash', OwnedHash) then
      InstallSteamLauncher := CompareText(GetSHA256OfFile(Path), OwnedHash) = 0;
  if not InstallSteamLauncher then Log('Existing legacy application preserved; use the BetterLuaTools shortcut to start the host.');
  Result := True;
end;

function ShouldInstallSteamLauncher: Boolean;
begin
  Result := InstallSteamLauncher;
end;

function HasRuntimeVersion(Root: Integer): Boolean;
var
  Version: String;
begin
  Result := RegQueryStringValue(Root, RuntimeKey, 'pv', Version);
  if Result then Result := (Version <> '') and (Version <> '0.0.0.0');
end;

function HasWebViewRuntime: Boolean;
begin
  Result := HasRuntimeVersion(HKCU32) or HasRuntimeVersion(HKCU64) or
    HasRuntimeVersion(HKLM32) or HasRuntimeVersion(HKLM64);
end;

function CanLaunchAfterInstall: Boolean;
begin
  Result := ApplicationReady and not IntegrationsFailed;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  IntegrationCode: Integer;
  IntegrationArgs: String;
begin
  if CurStep <> ssPostInstall then Exit;
#ifdef UpgradeTestRoot
  ApplicationReady := True;
#else
  ApplicationReady := not CheckForMutexes('LuaToolsGui.SingleInstance');
#endif
  if not ApplicationReady then
  begin
    Log(CustomMessage('CloseAppFailed'));
    if not WizardSilent then MsgBox(CustomMessage('CloseAppFailed'), mbError, MB_OK);
    Exit;
  end;
  Log('BetterLuaTools installed/updated in place; all user profiles and startup preferences preserved.');
#ifndef UpgradeTestRoot
  if ApplicationUpdateOnly then
    Log('GitHub application update: preserving Steam engine, plugin, Lua/manifests and all profiles.')
  else
  begin
    if UpdatingExisting then IntegrationArgs := '--update-integrations'
    else IntegrationArgs := '--install-integrations';
    if not Exec(ExpandConstant('{app}\BetterLuaTools.exe'), IntegrationArgs,
        ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, IntegrationCode) then IntegrationCode := 2;
    if IntegrationCode = 5 then
      if not ShellExec('runas', ExpandConstant('{app}\BetterLuaTools.exe'), IntegrationArgs,
          ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, IntegrationCode) then IntegrationCode := 5;
    IntegrationsSkipped := IntegrationCode = 20;
    IntegrationsFailed := (IntegrationCode <> 0) and not IntegrationsSkipped;
    Log(Format('Offline Steam integration exit code: %d', [IntegrationCode]));
    if IntegrationsFailed and not WizardSilent then MsgBox(CustomMessage('IntegrationsFailed'), mbError, MB_OK);
  end;
#endif
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and not ApplicationReady then
    WizardForm.FinishedLabel.Caption := CustomMessage('CloseAppFailed');
  if (CurPageID = wpFinished) and IntegrationsFailed then
    WizardForm.FinishedLabel.Caption := CustomMessage('IntegrationsFailed');
  if (CurPageID = wpFinished) and IntegrationsSkipped then
    WizardForm.FinishedLabel.Caption := CustomMessage('IntegrationsSkipped');
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := MemoDirInfo + NewLine + NewLine + CustomMessage('UpgradeNotice') +
    NewLine + NewLine + CustomMessage('IntegrationsNotice');
end;

function GetCustomSetupExitCode: Integer;
begin
  if not ApplicationReady then Result := 10
  else if IntegrationsFailed then Result := 11 else Result := 0;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ExitCode: Integer;
begin
  Result := '';
  UpdatingExisting := FileExists(ExpandConstant('{app}\BetterLuaTools.exe'));
#ifdef UpgradeTestRoot
  Exit;
#endif
  if HasWebViewRuntime then
  begin
    Log('WebView2 Runtime detected; using the existing installation.');
    Exit;
  end;
  WizardForm.PreparingLabel.Caption := CustomMessage('RuntimeInstalling');
  ExtractTemporaryFile('MicrosoftEdgeWebView2RuntimeInstallerX64.exe');
  if not Exec(ExpandConstant('{tmp}\MicrosoftEdgeWebView2RuntimeInstallerX64.exe'),
      '/silent /install', '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
  begin
    Result := FmtMessage(CustomMessage('RuntimeFailed'), [IntToStr(ExitCode)]);
    Exit;
  end;
  Log(Format('WebView2 Runtime installer exit code: %d', [ExitCode]));
  if not HasWebViewRuntime then
    Result := FmtMessage(CustomMessage('RuntimeFailed'), [IntToStr(ExitCode)])
  else if (ExitCode = 3010) or (ExitCode = 1641) then
    NeedsRestart := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Command, AppPath, LauncherPath, OwnedHash: String;
  IntegrationCode: Integer;
begin
  if CurUninstallStep <> usUninstall then Exit;
  AppPath := ExpandConstant('{app}\BetterLuaTools.exe');
#ifndef UpgradeTestRoot
  if FileExists(AppPath) then
    if not Exec(AppPath, '--remove-steam-plugin', ExpandConstant('{app}'), SW_HIDE,
        ewWaitUntilTerminated, IntegrationCode) then Log('Steam plugin removal could not start.');
#endif
  LauncherPath := ExpandConstant('{localappdata}\LuaTools\current\LuaTools.exe');
  if RegQueryStringValue(HKCU, 'Software\BetterLuaTools', 'SteamLauncherHash', OwnedHash) then
    if FileExists(LauncherPath) then
      if CompareText(GetSHA256OfFile(LauncherPath), OwnedHash) = 0 then
      begin
        DeleteFile(LauncherPath);
        RemoveDir(ExtractFileDir(LauncherPath));
        RemoveDir(ExpandConstant('{localappdata}\LuaTools'));
      end;
  { Remove only registrations still owned by this installed copy. Never delete profile/Steam data. }
  if RegQueryStringValue(HKCU, 'Software\Classes\luatools\shell\open\command', '', Command) then
    if CompareText(Command, '"' + AppPath + '" "%1"') = 0 then
      RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\luatools');
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'LuaTools', Command) then
    if (CompareText(Command, '"' + AppPath + '" --minimized') = 0) or
       (CompareText(Command, '"' + AppPath + '"') = 0) then
      RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'LuaTools');
end;
