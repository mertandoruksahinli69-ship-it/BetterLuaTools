## Building from source / Developing

```powershell
dotnet build LuaToolsGui.sln
dotnet run --project src/LuaToolsGui/LuaToolsGui.csproj
```

For iterative development:

```powershell
dotnet watch --project src/LuaToolsGui/LuaToolsGui.csproj
```

### Test

```powershell
dotnet test
```

### Releases

Official builds are packaged and signed by the maintainers, so the release tooling isn't part of
this repo. Released builds are framework-dependent (~10 MB) and the setup auto-installs the .NET 8
Desktop Runtime on a clean machine. This BetterLuaTools build uses Inno Setup and has no LuaTools
self-update bootstrap, release feed or automatic plugin updater. The embedded plugin package is
also used by the plugin page's local verification/reinstall actions.

To produce a local build for testing, `dotnet publish -c Release` is enough.

For a self-contained Windows 10/11 x64 guest-enabled portable executable (no separate .NET
installation required):

```powershell
dotnet publish src/LuaToolsGui/LuaToolsGui.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o dist
```

The output is `dist/BetterLuaTools.exe`. Native/runtime files extract to the user's temporary .NET bundle
cache on first launch. Native engines and BetterPlugin are embedded for offline Setup integration.
Other external tools retain their existing installers. This is a local unsigned portable build, without the official
Velopack installer/update registration.

The embedded Walftech client uses the `Microsoft.Web.WebView2` NuGet package and requires the
Evergreen WebView2 Runtime. The portable EXE embeds `Resources/WebView2Bootstrapper.exe`, an
Authenticode-verified Microsoft bootstrapper pinned by SHA256 in `WebViewRuntimeService`.
Before first Walftech use, a missing runtime is installed silently per user and detected again before
the request continues. The actual runtime download requires internet; the full Setup embeds its
offline installer. No companion EXE is required by the portable app. If updating the bootstrapper,
verify its Microsoft Authenticode signature and deliberately update the pinned hash and tests.
Walftech uses its official web flow in an off-screen, natively hidden WebView. Its explicit advertising opt-in only permits the fixed HTTPS ad-host list inside this session; unrelated popup destinations, popup downloads and external URI launches stay blocked. It reports interactive verification or an ad-block refusal as a
failure; it does not manufacture site tokens or bypass access checks. Automated tests use a local
virtual-host fixture and a temporary Steam directory, so real Steam files and API quotas are untouched.

Run `dist/BetterLuaTools.exe --offline` to prevent external connections through the application's shared HTTP
transport while keeping the local Steam bridge available. This switch takes effect on a new process;
close any running instance first. A normal launch also works without internet.
The embedded Walftech client also refuses to start in this explicit offline mode.

To build the standalone installer, first publish the portable EXE above. Install Inno Setup 7
and download Microsoft's **x64 Evergreen Standalone Installer** from the
[WebView2 download page](https://developer.microsoft.com/en-us/microsoft-edge/webview2/).
Verify its Authenticode signature is valid and signed by Microsoft Corporation, then compile:

```powershell
$launcher = Join-Path $env:TEMP 'BetterLuaTools-SteamLauncher.exe'
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:anycpu /optimize+ "/out:$launcher" (Resolve-Path scripts/SteamLauncher.cs).Path
if ($LASTEXITCODE -ne 0) { throw 'Steam starter compilation failed' }
$launcherHash = (Get-FileHash -LiteralPath $launcher -Algorithm SHA256).Hash
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:anycpu /optimize+ /r:System.Windows.Forms.dll "/win32icon:$((Resolve-Path src/LuaToolsGui/icon.ico).Path)" "/out:$((Resolve-Path dist).Path)\BetterLuaTools-Uninstall.exe" (Resolve-Path scripts/UninstallLauncher.cs).Path
if ($LASTEXITCODE -ne 0) { throw 'Uninstaller launcher compilation failed' }
& 'C:\path\to\Inno Setup 7\ISCC.exe' '/DWebViewInstaller=C:\packages\MicrosoftEdgeWebView2RuntimeInstallerX64.exe' "/DSteamLauncher=$launcher" "/DSteamLauncherHash=$launcherHash" scripts/BetterLuaTools.iss
```

This produces `dist/BetterLuaTools-Setup-x64.exe`. Copy that single file anywhere to install;
the end user does not need `dist`, `build`, source files, a separate .NET installation, or an
internet connection for setup. Both the app and the full offline WebView2 installer are embedded.
Setup runs `BetterLuaTools.exe --install-integrations` to install the embedded native engine
and plugin. It selects the compatible bundle for the known-incompatible Steam build, verifies
Steam's real UI, and falls back or restores previous native files on failure. Exit code 20 means
Steam was not found, 5 requests elevation for directory writes, and other errors prevent app
launch and produce Setup exit code 11. Diagnostics: `%AppData%\LuaToolsGui\setup-integration.log`.
`--remove-steam-plugin` preserves the native engine and game data while removing the store plugin.

The complete workspace build is also available as `powershell -File scripts/Build-Release.ps1`.
The script accepts `-Dotnet`, `-InnoCompiler` and `-WebViewInstaller` paths and checks the
offline WebView2 installer's Microsoft signature before packaging.
Setup checks for an existing WebView2 Runtime before installing it. Walftech downloads still
require internet. The default installation is per user at `%LocalAppData%\Programs\BetterLuaTools`.
Start menu shortcuts, an automatic desktop shortcut, and Windows uninstall registration are included.
Uninstall keeps the local profile, preferences, Steam files, and shared WebView2 Runtime.
The existing Steam loader uses `%LocalAppData%\LuaTools\current\LuaTools.exe`. Setup installs a
small compatibility starter there only when that path is missing or still matches a starter it
previously installed. The starter reads the current installation path from the application's own
registry key. Other LuaTools installations are preserved. Uninstall deletes the starter only if its
SHA256 still matches the recorded owned file. The Walftech addon is embedded in the main EXE. The
original release frontend remains on disk and is combined with it; the official v2.2 frontend from
the SHA256-verified plugin.zip is embedded as a fallback for older Walftech-only caches. Plugin
updates preserve the original frontend and append the Walftech action at injection time.

### Layout

| Path | Contents |
|---|---|
| `src/LuaToolsGui/` | The application: `Views/` (XAML), `ViewModels/`, `Services/`, `Models/`, `Resources/` (localization) |
| `src/LuaToolsGui/AppConfig.cs` | All compiled-in endpoints, mirrors and public client values |
| `tests/LuaToolsGui.Tests/` | xUnit tests |
| `scripts/check-i18n.py` | Translation validator, run by CI on every RESX change |

## Contribution Guidelines

Three rules are non-negotiable.

### 1. Every user-facing string must be localized

The app ships 29 languages. **Never hardcode a visible string**, whether in XAML, a toast, a
`MessageBox`, or an empty-state label. Adding text means:

1. Add the key to the English source, `src/LuaToolsGui/Resources/Strings.resx`.
2. Add the accessor to the hand-maintained `Strings.Designer.cs`
   (`public static string Key => Get(nameof(Key));`).
3. Add the same key, with a real translation, to all `Strings.<tag>.resx` files. A key missing
   from any one of them is a bug.
4. Reference it. XAML: `Text="{x:Static res:Strings.Key}"`; C#: `Resources.Strings.Key` or
   `string.Format(Resources.Strings.Key, arg)`.

`.github/workflows/i18n-check.yml` runs `scripts/check-i18n.py` on every PR touching the RESX files.
Translation contributions are pull requests against those files. See
[`src/LuaToolsGui/Resources/README.md`](src/LuaToolsGui/Resources/README.md) for the translator
guide, including which terms to leave untranslated and why.

### 2. Every GitHub request goes through `GithubProxy`

The app must work in regions where `github.com` and `api.github.com` are blocked. **Never call
GitHub directly.** Route through `Services/GithubProxy.cs` (a DI singleton), which tries the direct
URL first and then falls through capability-matched mirrors:

```csharp
await gh.SendAsync(url, ct);                          // API / metadata
await gh.DownloadAsync(url, dest, progress, ct);      // release-asset binaries
```

The Velopack auto-updater is covered too. `UpdateService` passes a `ProxiedFileDownloader` that
reuses `GithubProxy.Candidates`, so the update feed and `.nupkg` fall back to mirrors as well.

### 3. Store-page plugin calls go through `callServerMethod`

The injected store-page script runs inside an HTTPS page and cannot raw-`fetch` a localhost
backend; mixed-content policy kills it silently. Any new store-page → backend call must go through
`Millennium.callServerMethod("luatools", "<Name>", args)` and needs a matching entry in
`CefInjectorService.CallBackendMethod`'s `methodMap`. An unmapped name silently no-ops instead of
erroring.

`Millennium.callServerMethod` resolves one of two ways depending on the user's setup: under
Millennium it's the framework's own object, and otherwise it's the queue-based polyfill
`CefInjectorService` injects ahead of the plugin script. Either way the actual HTTP request is made
outside the browser, which is what sidesteps the mixed-content block.

The separate BetterLuaTools-Uninstall.exe starts the registered Inno Setup uninstaller; it never deletes application/profile/Steam files itself. Normal launch shows the standard confirmation. Its --silent switch delegates to Inno Setup for automated uninstall tests.

Setup's ssPostInstall step resets only the current user's fixed LuaToolsGui profile/cache roots,
the legacy temporary download folder and default app-specific .NET bundle caches. It also removes
the app's LuaTools startup value. It rejects an install directory inside a reset root, does not
follow junctions, and refuses reparse-point ancestors. Incomplete resets return code 10 and block
post-install launch. The reset notice is shown before installation. Uninstall still preserves the
profile; an ordinary application restart does not reset it.
For isolated installer validation only, /DProfileResetTestRoot=<absolute fixture directory> maps
the reset roots to numbered fixture children and the startup value to a private ResetFixture key
at compile time. Never distribute that test build. Production has no runtime reset-path override.
Plugin fallback uses WalftechService's typed Source/Result outcomes; display text is not used for
control flow. HttpServerService enables useFallbacks only for the plugin bridge. The shared queue
still deduplicates desktop/plugin requests, including a plugin joining an active desktop request.
LocalPackageService reuses AppInfoFile, DonateKeysService.ExtractKeys (parser only), LuaFileParser
and ManifestFile. It never invokes a donation or remote key method, writes Steam metadata, or
fabricates a depot manifest. Source-specific WebView navigation and download gates remain narrow.
OpenLua supports .lua/blob as well as ZIP; both are validated and deleted only after successful
installation. Remlua downloads are accepted only from its provider/short-link pages, not ad pages.
Local add (guest.11): DownloadLocalAsync uses the shared queue but never joins an existing remote
operation. LocalPackageService.CreateEntryAsync may generate a bare AppID registration; strict plugin
fallback CreateAsync still requires genuine depot data. SettingsService.LocalAddMode is independent
of SelectedMode and must participate in the empty-settings check (even a mode-only profile persists).
OpenLuaPack is the default generator; the BetterSteamTools selection requires the installed Bst backend.
UnlockerService.Bundled.cs installs only the three pinned Release DLLs, registers config/stplug-in,
and restores previous payload/config on a failed write. Settings uses ModeViewModel's existing Steam
shutdown confirmation. The native DLLs are never loaded into BetterLuaTools itself.

Resources/BetterSteamTools-v1.0.4.zip contains the user's unchanged DLLs, GPL license and corresponding
upstream source. All three match the official madoiscool/BetterSteamTools v1.0.4 Release SHA256 values.
It is an embedded resource, so portable and installed applications need no Downloads/repository path.
Before compiling Setup, keep BetterSteamTools-v1.0.4-source.zip and BetterSteamTools-v1.0.4-LICENSE.txt
in PayloadDir alongside the app. Setup copies these notices/source under ThirdParty/BetterSteamTools;
they are redistribution material, not runtime dependencies.
OpenLuaPack local add checks HasCompatibleLuaBackend. DownloadViewModel awaits RequestPrepareLocalEngine; App uses ModeViewModel.PrepareBundledInstallAsync to reuse its confirmation, complete false on cancel, and resume only on success. No game package is generated before confirmation. Custom remains explicitly user-managed.
